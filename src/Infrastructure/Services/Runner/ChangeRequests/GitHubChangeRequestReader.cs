using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Runner.ChangeRequests;

/// <summary>Reads a pull request on github.com with one GraphQL call, or one more per 100 checks.</summary>
public sealed class GitHubChangeRequestReader(IHttpClientFactory http, GitHubReadCredential credential) : IChangeRequestReader
{
    private const string Endpoint = "https://api.github.com/graphql";
    private const int MaxPages = 3;

    private const string Query = """
        query($owner: String!, $name: String!, $number: Int!, $after: String) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              state isDraft mergeable mergeStateStatus reviewDecision
              headRefOid headRefName baseRefName mergedAt mergedBy { login }
              changedFiles additions deletions
              commits(last: 1) {
                totalCount
                nodes { commit { statusCheckRollup { contexts(first: 100, after: $after) {
                  pageInfo { hasNextPage endCursor }
                  nodes {
                    __typename
                    ... on CheckRun {
                      name status conclusion startedAt completedAt isRequired(pullRequestNumber: $number)
                      checkSuite { workflowRun { workflow { name } } app { slug } }
                    }
                    ... on StatusContext { context state createdAt isRequired(pullRequestNumber: $number) }
                  }
                } } } }
              }
            }
          }
        }
        """;

    public string Host => "github.com";

    public Task<bool> HasCredentialAsync() => credential.ExistsAsync();

    public async Task<ChangeRequestAnswer> ReadAsync(ChangeRequestAddress address, CancellationToken ct)
    {
        var token = await credential.GetAsync(address.Repository, ct);
        if (!token.HasValue) return ChangeRequestAnswer.Failed(ChangeRequestFailure.NoAccess);

        var checks = new List<Check>();
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var (pullRequest, failure) = await AskAsync(address, token, after, ct);
            if (failure != null) return ChangeRequestAnswer.Failed(failure);

            var contexts = Contexts(pullRequest);
            if (contexts is { } found) checks.AddRange(found.GetProperty("nodes").EnumerateArray().Select(ReadCheck));
            if (contexts?.GetProperty("pageInfo") is not { } pageInfo || !pageInfo.GetProperty("hasNextPage").GetBoolean())
                return new(ReadReport(address.Url, pullRequest, checks));
            after = Text(pageInfo, "endCursor");
        }

        // A report without the rest could say "ready" over a check that failed.
        return ChangeRequestAnswer.Failed(ChangeRequestFailure.Error);
    }

    private async Task<(JsonElement PullRequest, string? Failure)> AskAsync(
        ChangeRequestAddress address, SecretValue token, string? after, CancellationToken ct)
    {
        using var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(20);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new
            {
                query = Query,
                variables = new { owner = address.Repository.Owner, name = address.Repository.Name, number = address.Number, after },
            }),
        };
        request.Headers.UserAgent.ParseAdd("PKS-CLI/1.0.0");
        SecretSink.SetBearerToken(request, token);

        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return (default, Refusal(response));

        var answer = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        // Any error means a part is missing, and a missing part reads as "no checks".
        if (answer.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            return (default, Reason(errors[0]));

        return Child(Child(answer, "data"), "repository") is { } repository && Child(repository, "pullRequest") is { } pullRequest
            ? (pullRequest, null)
            : (default, ChangeRequestFailure.NotFound);
    }

    private static string Refusal(HttpResponseMessage response)
    {
        var limited = response.Headers.RetryAfter != null
            || response.Headers.TryGetValues("x-ratelimit-remaining", out var left) && left.FirstOrDefault() == "0";
        return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && !limited
            ? ChangeRequestFailure.NoAccess
            : ChangeRequestFailure.Error;
    }

    /// <summary>GitHub says "not found" about a repository the credential may not see.</summary>
    private static string Reason(JsonElement error) => Text(error, "type") switch
    {
        "NOT_FOUND" when Child(error, "path") is { ValueKind: JsonValueKind.Array } path && path.GetArrayLength() > 1 => ChangeRequestFailure.NotFound,
        "NOT_FOUND" or "FORBIDDEN" or "INSUFFICIENT_SCOPES" => ChangeRequestFailure.NoAccess,
        _ => ChangeRequestFailure.Error,
    };

    private static JsonElement? Contexts(JsonElement pullRequest)
    {
        var commit = pullRequest.GetProperty("commits").GetProperty("nodes").EnumerateArray().FirstOrDefault();
        return Child(Child(Child(commit, "commit"), "statusCheckRollup"), "contexts");
    }

    private static ChangeRequestReport ReadReport(string url, JsonElement from, List<Check> checks)
    {
        var review = Text(from, "reviewDecision");
        return new(
            url,
            State: Text(from, "state") switch { "MERGED" => "merged", "CLOSED" => "closed", _ => "open" },
            Draft: from.GetProperty("isDraft").GetBoolean(),
            Head: Text(from, "headRefOid") ?? "",
            Branch: Cut(Text(from, "headRefName") ?? "", 255),
            Base: Cut(Text(from, "baseRefName") ?? "", 255),
            MergedBy: Text(Child(from, "mergedBy"), "login"),
            MergedAt: Time(from, "mergedAt"),
            Merge: (Text(from, "mergeable"), Text(from, "mergeStateStatus")) switch
            {
                ("CONFLICTING", _) => "conflicts",
                ("MERGEABLE", "BEHIND") => "behind",
                ("MERGEABLE", "BLOCKED") => "blocked",
                ("MERGEABLE", "CLEAN" or "HAS_HOOKS" or "UNSTABLE" or "DRAFT") => "clean",
                _ => "unknown",
            },
            Review: review switch { "APPROVED" => "approved", "CHANGES_REQUESTED" => "changes_requested", _ => "none" },
            ReviewRequired: review == "REVIEW_REQUIRED",
            Checks: Newest(checks),
            Size: new(Number(from, "changedFiles"), Number(from, "additions"), Number(from, "deletions"),
                Number(from.GetProperty("commits"), "totalCount")));
    }

    /// <param name="Source">The workflow or app a check run belongs to. A commit status has none.</param>
    private sealed record Check(
        string Name, string? Source, string Result, bool Required, DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, DateTimeOffset Age);

    private static Check ReadCheck(JsonElement from)
    {
        var required = from.TryGetProperty("isRequired", out var value) && value.ValueKind == JsonValueKind.True;
        if (Text(from, "__typename") == "StatusContext")
        {
            var state = Text(from, "state");
            var createdAt = Time(from, "createdAt");
            return new(
                Text(from, "context") ?? "?", null,
                state switch { "SUCCESS" => "passed", "PENDING" => "running", "EXPECTED" => "waiting", _ => "failed" },
                required, createdAt, null,
                // "Expected" is only a placeholder until something reports under that name.
                state == "EXPECTED" ? DateTimeOffset.MinValue : createdAt ?? DateTimeOffset.MinValue);
        }

        var suite = Child(from, "checkSuite");
        var status = Text(from, "status");
        var ended = status == "COMPLETED";
        var startedAt = Time(from, "startedAt");
        var endedAt = Time(from, "completedAt");
        return new(
            Text(from, "name") ?? "?",
            Text(Child(Child(suite, "workflowRun"), "workflow"), "name") ?? Text(Child(suite, "app"), "slug") ?? "?",
            ended
                ? Text(from, "conclusion") switch { "SUCCESS" or "NEUTRAL" => "passed", "SKIPPED" => "skipped", _ => "failed" }
                : status == "IN_PROGRESS" ? "running" : "waiting",
            required, startedAt, endedAt,
            // One that has not started yet is a new attempt, so it counts as the newest.
            startedAt ?? endedAt ?? (ended ? DateTimeOffset.MinValue : DateTimeOffset.MaxValue));
    }

    /// <summary>
    /// The newest of each check. Runs of one workflow replace each other, but two workflows can each have
    /// a "build", and then both count. A commit status belongs to the run of that name when there is only one.
    /// </summary>
    private static List<ChangeRequestCheck> Newest(IEnumerable<Check> checks) => checks
        .GroupBy(check => check.Name, StringComparer.Ordinal)
        .SelectMany(named =>
        {
            var several = named.Where(check => check.Source != null).DistinctBy(check => check.Source).Count() > 1;
            return named
                .GroupBy(check => several ? check.Source : null, StringComparer.Ordinal)
                .Select(same => NewestOf(same.Key == null ? named.Key : $"{same.Key} / {named.Key}", same));
        })
        .ToList();

    private static ChangeRequestCheck NewestOf(string name, IEnumerable<Check> same)
    {
        var newest = same.OrderBy(check => check.Age).Last();
        return new(Cut(name, 200), newest.Result, same.Any(check => check.Required), newest.StartedAt, newest.EndedAt);
    }

    private static JsonElement? Child(JsonElement? from, string name) =>
        from is { ValueKind: JsonValueKind.Object } parent && parent.TryGetProperty(name, out var child) && child.ValueKind != JsonValueKind.Null
            ? child
            : null;

    private static string? Text(JsonElement? from, string name) =>
        Child(from, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static DateTimeOffset? Time(JsonElement from, string name) =>
        Child(from, name) is { } time && time.TryGetDateTimeOffset(out var at) ? at : null;

    private static int Number(JsonElement from, string name) => from.GetProperty(name).GetInt32();

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}

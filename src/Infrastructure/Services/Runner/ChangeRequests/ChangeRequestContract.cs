using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Runner.ChangeRequests;

/// <summary>The platform's words for a pull request, the same for every host. See 07 in alp-spec.</summary>
public sealed record ChangeRequestReport(
    string Url, string State, bool Draft, string Head, string Branch, string Base,
    string? MergedBy, DateTimeOffset? MergedAt, string Merge, string Review, bool ReviewRequired,
    IReadOnlyList<ChangeRequestCheck> Checks, ChangeRequestSize Size);

public sealed record ChangeRequestCheck(
    string Name, string Result, bool Required, DateTimeOffset? StartedAt = null, DateTimeOffset? EndedAt = null);

public sealed record ChangeRequestSize(int Files, int Added, int Removed, int Commits);

public sealed record ChangeRequestFailure(string Url, string Reason)
{
    public const string NoAccess = "no-access";
    public const string NotFound = "not-found";
    public const string Error = "error";
}

/// <summary>What a reader found: a report, or why there is none.</summary>
public sealed record ChangeRequestAnswer(ChangeRequestReport? Report, string? Failure = null)
{
    public static ChangeRequestAnswer Failed(string reason) => new(null, reason);
}

/// <summary>Reads pull requests on one host.</summary>
public interface IChangeRequestReader
{
    string Host { get; }

    /// <summary>Whether there is a credential to read with. Must not use the network.</summary>
    Task<bool> HasCredentialAsync();

    Task<ChangeRequestAnswer> ReadAsync(ChangeRequestAddress address, CancellationToken ct);
}

public sealed partial record RepositoryAddress(string Host, string Owner, string Name)
{
    /// <summary>From an https, ssh or scp-like address, or GitHub's <c>owner/repo</c>.</summary>
    public static RepositoryAddress? Parse(string? address)
    {
        var text = address?.Trim() ?? "";
        if (Short().IsMatch(text)) text = $"https://github.com/{text}";
        var match = Full().Match(text);
        return match.Success ? new(match.Groups["host"].Value, match.Groups["owner"].Value, match.Groups["name"].Value) : null;
    }

    public bool IsSameAs(RepositoryAddress other) =>
        Host.Equals(other.Host, StringComparison.OrdinalIgnoreCase)
        && Owner.Equals(other.Owner, StringComparison.OrdinalIgnoreCase)
        && Name.Equals(other.Name, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[\w-]+/[\w.-]+\z")]
    private static partial Regex Short();

    [GeneratedRegex(@"^(?:[a-z+]+://)?(?:[^@/]+@)?(?<host>[^/:@]+)(?::\d+)?[/:](?<owner>[\w.-]+)/(?<name>[\w.-]+?)(?:\.git)?/*\z", RegexOptions.IgnoreCase)]
    private static partial Regex Full();
}

/// <summary>A pull request, named by the address the platform handed out.</summary>
public sealed partial record ChangeRequestAddress(string Url, RepositoryAddress Repository, int Number)
{
    public static ChangeRequestAddress? Parse(string url)
    {
        var match = PullRequest().Match(url);
        return match.Success && int.TryParse(match.Groups["number"].Value, out var number)
            ? new(url, new(match.Groups["host"].Value, match.Groups["owner"].Value, match.Groups["name"].Value), number)
            : null;
    }

    [GeneratedRegex(@"^https://(?<host>[A-Za-z0-9.-]+)/(?<owner>[\w.-]+)/(?<name>[\w.-]+)/pulls?/(?<number>[0-9]+)\z")]
    private static partial Regex PullRequest();
}

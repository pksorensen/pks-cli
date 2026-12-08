using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Oidc;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Ai;

/// <summary><c>pks ai models</c>: spec §8.3 <c>GET /models</c>, revalidated with <c>If-None-Match</c>.</summary>
[Description("List the platform's models and where they run")]
public sealed class AiModelsCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiSettings>(console, oidc, device)
{
    protected override async Task<int> RunAsync(AiSettings settings)
    {
        var session = await OpenSessionAsync(settings);
        var cached = session.Cache.Read(session.PlatformId)?["models"] as JsonObject;
        var etag = Str(cached?["etag"]);
        var headers = etag is not null && cached?["body"] is JsonObject
            ? new Dictionary<string, string> { ["If-None-Match"] = etag }
            : null;

        var resp = await session.CallAsync(HttpMethod.Get, "/models", accept: [304], headers: headers);
        JsonObject body;
        if (resp.Code == 304 && cached?["body"] is JsonObject kept)
        {
            body = (JsonObject)kept.DeepClone();
        }
        else
        {
            body = resp.Body as JsonObject ?? new JsonObject { ["models"] = new JsonArray() };
            var newTag = resp.ETag ?? Str(body["etag"]);
            if (newTag is not null)
                session.Cache.Update(session.PlatformId, doc =>
                    doc["models"] = new JsonObject { ["etag"] = newTag, ["body"] = body.DeepClone() });
        }

        if (settings.Json)
        {
            PrintJson(body);
            return AiExit.Ok;
        }

        foreach (var line in HumanLines(body, session.Discovery.Raw)) Line(line);
        return AiExit.Ok;
    }

    public static IEnumerable<string> HumanLines(JsonObject body, JsonObject discovery)
    {
        static string Join(JsonNode? n) => n is JsonArray a ? string.Join(',', a.Select(x => x?.ToString())) : Str(n) ?? "";
        var rows = (body["models"] as JsonArray ?? []).OfType<JsonObject>().Select(m => new[]
        {
            Str(m["id"]) ?? "", Str(m["family"]) ?? "", Join(m["kinds"]), Join(m["protocols"]),
            Join(m["geography"]), Str(m["attestation"]) ?? "", Str(m["deprecatedAfter"]) ?? "—",
        });
        foreach (var l in TableLines(["id", "family", "kinds", "protocols", "geography", "attestation", "deprecatedAfter"], rows))
            yield return l;

        if (discovery["dataBoundary"] is JsonObject db)
        {
            yield return "";
            yield return $"Boundary max: {Join(db["max"])}   Data plane: {Join(db["dataPlane"])}";
        }
    }
}

/// <summary>
/// <c>pks ai usage</c>: tokens grouped by project, person, department or model. The platform's
/// usage extension when it has one, else spec §14.2 per member project.
/// </summary>
[Description("Show token usage, grouped by project, person, department or model")]
public sealed class AiUsageCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiUsageCommand.Settings>(console, oidc, device)
{
    public sealed class Settings : AiSettings
    {
        [CommandOption("--project <ID>")]
        [Description("Only this project")]
        public string? Project { get; set; }

        [CommandOption("--by <DIM>")]
        [Description("Group by project, person, department or model (also app, stage, day); comma-separate several")]
        public string? By { get; set; }

        [CommandOption("--days <N>")]
        [Description("The last N days, today included (default: 30)")]
        public int? Days { get; set; }

        [CommandOption("--from <DATE>")]
        [Description("Start (date or RFC 3339 time), instead of --days")]
        public string? From { get; set; }

        [CommandOption("--to <DATE>")]
        [Description("End, exclusive (date or RFC 3339 time)")]
        public string? To { get; set; }
    }

    protected override async Task<int> RunAsync(Settings settings)
    {
        var dims = new List<string>();
        foreach (var d in (settings.By ?? "project").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var c = AiUsage.Canonical(d)
                    ?? throw new AiCliException(AiExit.Usage, $"--by takes project, person, department or model (or app, stage, day), not '{d}'.");
            if (!dims.Contains(c)) dims.Add(c);
        }
        if (dims.Count == 0) dims.Add("project");
        if (settings.Days is { } n && (n < 1 || n > 366))
            throw new AiCliException(AiExit.Usage, $"--days takes 1 to 366, not {n}.");
        if (settings.Days is not null && (settings.From is not null || settings.To is not null))
            throw new AiCliException(AiExit.Usage, "Use either --days or --from/--to.");
        if (settings.Project is not null && !AiSlug.IsValidId(settings.Project))
            throw new AiCliException(AiExit.Usage, $"'{settings.Project}' is not a valid project id.");

        var session = await OpenSessionAsync(settings);
        var usage = await AiUsage.FetchAsync(session,
            new AiUsage.Query(settings.Project, dims, settings.Days, settings.From, settings.To));

        if (settings.Json)
        {
            PrintJson(usage);
            return AiExit.Ok;
        }

        // Department keys → names, when the platform has a directory.
        Dictionary<string, string>? departments = null;
        if (dims.Contains("department") && session.Discovery.HasExtension("directory"))
        {
            try
            {
                var d = await session.ExtensionAsync(HttpMethod.Get, "directory", accept: [403, 404]);
                departments = ((d.Body as JsonObject)?["departments"] as JsonArray ?? []).OfType<JsonObject>()
                    .Where(x => Str(x["key"]) is not null && Str(x["name"]) is not null)
                    .ToDictionary(x => Str(x["key"])!, x => Str(x["name"])!, StringComparer.Ordinal);
            }
            catch (AiCliException)
            {
            }
        }

        foreach (var line in HumanLines(usage, dims, settings.Project, departments)) Line(line);
        return AiExit.Ok;
    }

    public static IEnumerable<string> HumanLines(JsonObject usage, IReadOnlyList<string> dims, string? project,
        IReadOnlyDictionary<string, string>? departments = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var na = usage["notAttributed"] as JsonObject;
        var naTokens = AiUsage.Long(na?["totalTokens"]);
        var naRequests = AiUsage.Long(na?["requests"]);
        var totals = usage["totals"] as JsonObject ?? AiUsage.Totals(usage["rows"] as JsonArray);
        var totalTokens = AiUsage.Long(totals["totalTokens"]) + naTokens;
        var totalRequests = AiUsage.Long(totals["requests"]) + naRequests;
        string Share(long t) => totalTokens == 0 ? "—" : ((double)t / totalTokens).ToString("P1", inv);
        string N(long v) => v.ToString("N0", inv);

        string Value(JsonObject r, string d)
        {
            var v = r[d] is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : r[d]?.ToString();
            return d switch
            {
                "developer" => v ?? "(others)",
                "department" => v is null ? "(none)" : departments?.GetValueOrDefault(v) ?? v,
                _ => v ?? "—",
            };
        }

        var rows = new List<string[]>();
        foreach (var r in (usage["rows"] as JsonArray ?? []).OfType<JsonObject>()
                     .OrderByDescending(AiUsage.TotalTokens))
        {
            var t = AiUsage.TotalTokens(r);
            rows.Add([string.Join(" · ", dims.Select(d => Value(r, d))), N(t), Share(t), N(AiUsage.Long(r["requests"]))]);
        }
        if (na is not null) rows.Add(["(not attributed)", N(naTokens), Share(naTokens), N(naRequests)]);

        yield return $"Usage  {Day(usage["from"])} – {Day(usage["to"])}" + (project is null ? "" : $"  ·  project {project}");
        if (rows.Count == 0)
        {
            yield return "No usage in this period.";
            yield break;
        }
        rows.Add(["Total", N(totalTokens), totalTokens == 0 ? "—" : 1.0.ToString("P1", inv), N(totalRequests)]);
        var label = string.Join(" · ", dims.Select(d => d switch
        {
            "developer" => "Person",
            "platformModel" => "Model",
            _ => char.ToUpperInvariant(d[0]) + d[1..],
        }));
        foreach (var l in TableLines([label, "Tokens", "Share", "Requests"], rows, new HashSet<int> { 1, 2, 3 })) yield return l;
        yield return "Tokens only, no amounts" + (usage["fictional"] is JsonValue f && f.TryGetValue<bool>(out var fv) && fv ? "  ·  fictional demo data" : "");
    }

    private static string Day(JsonNode? n)
    {
        var s = n is JsonValue v && v.TryGetValue<string>(out var x) ? x : "";
        return s.Length >= 10 ? s[..10] : s;
    }
}

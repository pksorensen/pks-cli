using System.Globalization;
using System.Text.Json.Nodes;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>
/// Token usage for <c>pks ai usage</c> and <c>project list</c>: the vendor extension
/// <c>/x/agentics/usage</c> when discovery lists it, otherwise spec §14.2 <c>/usage</c> per member
/// project, merged on this side. Either way the answer has <c>rows</c> and <c>totals</c>.
/// </summary>
public static class AiUsage
{
    /// <summary>Dimensions <c>--by</c> accepts, with the aliases of the contract (P§4.9).</summary>
    public static readonly string[] Dimensions = ["project", "app", "stage", "developer", "platformModel", "day", "department"];

    /// <summary><c>person</c> → <c>developer</c>, <c>model</c> → <c>platformModel</c>; null when unknown.</summary>
    public static string? Canonical(string dim) => dim.Trim() switch
    {
        "person" => "developer",
        "model" => "platformModel",
        var d => Dimensions.FirstOrDefault(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase)),
    };

    public sealed record Query(string? Project, IReadOnlyList<string> GroupBy, int? Days, string? From, string? To);

    public static async Task<JsonObject> FetchAsync(AiSession session, Query q, CancellationToken ct = default)
    {
        if (session.Discovery.HasExtension("usage"))
        {
            var qs = new List<string> { "groupBy=" + Uri.EscapeDataString(string.Join(',', q.GroupBy)) };
            if (q.Project is not null) qs.Add("project=" + Uri.EscapeDataString(q.Project));
            if (q.From is not null || q.To is not null)
            {
                if (q.From is not null) qs.Add("from=" + Uri.EscapeDataString(q.From));
                if (q.To is not null) qs.Add("to=" + Uri.EscapeDataString(q.To));
            }
            else
            {
                qs.Add("days=" + (q.Days ?? 30).ToString(CultureInfo.InvariantCulture));
            }
            var resp = await session.ExtensionAsync(HttpMethod.Get, "usage?" + string.Join('&', qs), ct: ct);
            var body = resp.Body as JsonObject ?? new JsonObject();
            body["rows"] ??= new JsonArray();
            body["totals"] ??= Totals(body["rows"] as JsonArray);
            return body;
        }

        return await FallbackAsync(session, q, ct);
    }

    /// <summary>
    /// spec §14.2 per project. <c>department</c> is not a §14.2 dimension, so it is asked as
    /// <c>project</c> and joined through the project's <c>agentics.project.department</c>.
    /// </summary>
    private static async Task<JsonObject> FallbackAsync(AiSession session, Query q, CancellationToken ct)
    {
        var (from, to) = Window(q, DateTimeOffset.UtcNow);
        var wire = q.GroupBy.Select(d => d == "department" ? "project" : d).Distinct().ToList();
        if (!wire.Contains("project")) wire.Insert(0, "project");

        List<string> projects;
        if (q.Project is not null) projects = [q.Project];
        else
        {
            var me = (await session.GetAsync("/me", ct: ct)).Body as JsonObject;
            projects = (me?["projects"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(p => p["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList();
        }

        Dictionary<string, string?> departments = new(StringComparer.Ordinal);
        if (q.GroupBy.Contains("department"))
        {
            var list = (await session.GetAsync("/projects", accept: [403, 404], ct: ct)).Body as JsonObject;
            foreach (var p in (list?["projects"] as JsonArray ?? []).OfType<JsonObject>())
                if (Str(p["id"]) is { } id) departments[id] = Str(AiProjectAttributes.Of(p)?["department"]);
        }

        var raw = new List<JsonObject>();
        foreach (var p in projects)
        {
            var path = $"/usage?project={Uri.EscapeDataString(p)}&groupBy={Uri.EscapeDataString(string.Join(',', wire))}" +
                       $"&from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}";
            var r = await session.GetAsync(path, accept: [400, 403, 404, 422], ct: ct);
            if (!r.Ok) continue;
            foreach (var row in ((r.Body as JsonObject)?["rows"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var copy = row.DeepClone().AsObject();
                copy["project"] ??= p;
                if (q.GroupBy.Contains("department")) copy["department"] = departments.GetValueOrDefault(Str(copy["project"]) ?? p);
                raw.Add(copy);
            }
        }

        var rows = new JsonArray();
        foreach (var g in raw.GroupBy(r => string.Join('\u001f', q.GroupBy.Select(d => Str(r[d]) ?? "\u0000"))))
        {
            var first = g.First();
            var row = new JsonObject();
            foreach (var d in q.GroupBy) row[d] = first[d]?.DeepClone();
            foreach (var m in new[] { "requests", "inputTokens", "outputTokens", "cachedInputTokens" })
                row[m] = g.Sum(r => Long(r[m]));
            rows.Add(row);
        }

        return new JsonObject
        {
            ["from"] = from,
            ["to"] = to,
            ["groupBy"] = new JsonArray(q.GroupBy.Select(d => (JsonNode)d).ToArray()),
            ["rows"] = rows,
            ["totals"] = Totals(rows),
            ["next"] = null,
        };
    }

    /// <summary><c>days=N</c> → from = today − (N−1), to = tomorrow (exclusive), as §14.2 counts.</summary>
    public static (string From, string To) Window(Query q, DateTimeOffset now)
    {
        var today = now.UtcDateTime.Date;
        var from = q.From ?? today.AddDays(-((q.Days ?? 30) - 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = q.To ?? today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return (from, to);
    }

    public static JsonObject Totals(JsonArray? rows)
    {
        var list = (rows ?? []).OfType<JsonObject>().ToList();
        return new JsonObject
        {
            ["requests"] = list.Sum(r => Long(r["requests"])),
            ["inputTokens"] = list.Sum(r => Long(r["inputTokens"])),
            ["outputTokens"] = list.Sum(r => Long(r["outputTokens"])),
            ["cachedInputTokens"] = list.Sum(r => Long(r["cachedInputTokens"])),
            ["totalTokens"] = list.Sum(TotalTokens),
        };
    }

    /// <summary><c>totalTokens</c> when the row has it, else input + output.</summary>
    public static long TotalTokens(JsonObject? row)
        => row?["totalTokens"] is JsonValue ? Long(row["totalTokens"]) : Long(row?["inputTokens"]) + Long(row?["outputTokens"]);

    public static long Long(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (long)d;
        return v.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0;
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>The vendor member <c>extensions["agentics.project"]</c> on a project (P§4.6).</summary>
public static class AiProjectAttributes
{
    public static JsonObject? Of(JsonObject? project)
        => (project?["extensions"] as JsonObject)?["agentics.project"] as JsonObject;

    /// <summary><c>repo.remote</c>, or null when the project has no repository (or the platform no git).</summary>
    public static string? RepoRemote(JsonObject? project)
        => Of(project)?["repo"] is JsonObject r && r["remote"] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}

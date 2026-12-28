using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

/// One audience of an existing Wrapped folder, checked and ready (or not) to upload.
/// `Refused` is why it must not be sent; null means it may.
public sealed record WrappedFolderBundle(
    string Audience,
    string Path,
    string? Json,
    int Year,
    int Sessions,
    IReadOnlyList<string> ThumbIds,
    int ThumbsFound,
    IReadOnlyList<string> ThumbDirsUsed,
    string? Refused);

/// `pks brain wrapped --upload-only <folder>`: uploads what an earlier run (or a
/// hand-built folder) left on disk, without generating anything. Each bundle is
/// checked locally first with the contract's §2 rules, and the public one is
/// scanned with the same fail-closed check the build uses. A bundle that fails is
/// not sent — and nothing on the server is deleted or unpublished because of it.
public static class WrappedFolder
{
    private static readonly Regex PrivateId = new("^[A-Za-z0-9_-]{8,80}$", RegexOptions.CultureInvariant);
    private static readonly Regex PublicId = new("^[0-9a-f]{12}$", RegexOptions.CultureInvariant);
    private static readonly string[] PrivateOnly = ["o", "r", "cwd", "tab"];

    /// Reads `<folder>/private/wrapped.json` and `<folder>/public/wrapped.json`,
    /// whichever exist. `foreign` is null when the names could not be loaded;
    /// `namesProblem` says why, and the public bundle is then refused.
    public static IReadOnlyList<WrappedFolderBundle> Inspect(
        string folder,
        IReadOnlyList<(string Name, Regex Pattern)>? foreign,
        string? namesProblem)
    {
        var found = new List<WrappedFolderBundle>();
        foreach (var audience in new[] { "private", "public" })
        {
            var path = System.IO.Path.Combine(folder, audience, "wrapped.json");
            if (!File.Exists(path)) continue;
            found.Add(InspectOne(folder, audience, path, foreign, namesProblem));
        }

        // Both are one year's Wrapped: two years in one folder is a mix-up.
        var years = found.Where(b => b.Refused is null).Select(b => b.Year).Distinct().ToList();
        if (years.Count > 1)
            found = found.Select(b => b.Refused is null
                ? b with { Refused = $"the private and the public bundle are for different years ({string.Join(" and ", years)})" }
                : b).ToList();
        return found;
    }

    private static WrappedFolderBundle InspectOne(
        string folder, string audience, string path,
        IReadOnlyList<(string Name, Regex Pattern)>? foreign, string? namesProblem)
    {
        var json = File.ReadAllText(path);
        var dirs = WrappedUploader.ThumbDirs(folder, audience).Where(Directory.Exists).ToList();
        WrappedFolderBundle Result(int year, int sessions, IReadOnlyList<string> thumbIds, string? refused) =>
            new(audience, path, refused is null ? json : null, year, sessions, thumbIds,
                thumbIds.Count(id => WrappedUploader.ThumbFile(folder, audience, id) is not null), dirs, refused);

        try
        {
            return Check();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            // A malformed file is a refusal, not a crash.
            return Result(0, 0, [], $"could not be read as a bundle: {ex.Message}");
        }

        WrappedFolderBundle Check()
        {
            var (year, sessions, thumbIds, errors) = Validate(json, audience);
            if (errors.Count > 0)
                return Result(year, sessions, thumbIds, string.Join("; ", errors.Take(5)) + (errors.Count > 5 ? $" (+{errors.Count - 5} more)" : ""));

            if (audience == "public")
            {
                if (foreign is null)
                    return Result(year, sessions, thumbIds, namesProblem ?? "the foreign names could not be loaded");
                try
                {
                    WrappedBundleBuilder.AssertCleanJson(json, foreign);
                }
                catch (WrappedLeakException ex)
                {
                    return Result(year, sessions, thumbIds, ex.Message.Replace(" Nothing public was written.", ""));
                }
            }

            return Result(year, sessions, thumbIds, null);
        }
    }

    /// The contract's §2 rules a bundle must meet before it is sent: v1, the
    /// audience of the folder it sits in, one year (matching `from`), ids of the
    /// right shape and unique, `k` a topic, a topic's `area` an area, and — public —
    /// none of the private-only fields. The server checks the same and more; this
    /// catches a mix-up before anything leaves the machine.
    public static (int Year, int Sessions, IReadOnlyList<string> ThumbIds, IReadOnlyList<string> Errors) Validate(string json, string audience)
    {
        var errors = new List<string>();
        var thumbIds = new List<string>();
        if (Encoding.UTF8.GetByteCount(json) > WrappedJson.MaxBundleBytes) errors.Add("larger than 8 MB");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { return (0, 0, thumbIds, [$"not valid JSON: {ex.Message}"]); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (0, 0, thumbIds, ["not a JSON object"]);

            if (!(root.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var vn) && vn == 1))
                errors.Add("not a v1 bundle (\"v\": 1)");
            var aud = root.TryGetProperty("audience", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            if (aud != audience) errors.Add($"its audience is '{aud ?? "missing"}', but it sits in {audience}/");

            var year = 0;
            if (!(root.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number && y.TryGetInt32(out year) && year is >= 2000 and <= 2100))
                errors.Add("no valid year");
            foreach (var key in new[] { "from", "to" })
            {
                var d = root.TryGetProperty(key, out var dv) && dv.ValueKind == JsonValueKind.String ? dv.GetString() : null;
                if (d is null || !DateOnly.TryParseExact(d, "yyyy-MM-dd", out var date)) errors.Add($"no valid '{key}' date");
                else if (key == "from" && year != 0 && date.Year != year) errors.Add($"year {year} does not match from {d}");
            }

            var areas = Ids(root, "areas");
            var topics = Ids(root, "topics");
            if (root.TryGetProperty("topics", out var ts) && ts.ValueKind == JsonValueKind.Array)
                foreach (var t in ts.EnumerateArray())
                    if (!(t.ValueKind == JsonValueKind.Object && t.TryGetProperty("area", out var ar) && ar.ValueKind == JsonValueKind.Number && ar.TryGetInt32(out var an) && areas.Contains(an)))
                        errors.Add("a topic whose area is not an area");

            var sessions = 0;
            if (!(root.TryGetProperty("sessions", out var ss) && ss.ValueKind == JsonValueKind.Array))
            {
                errors.Add("no sessions list");
            }
            else
            {
                var shape = audience == "public" ? PublicId : PrivateId;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var s in ss.EnumerateArray())
                {
                    sessions++;
                    if (s.ValueKind != JsonValueKind.Object) { errors.Add("a session that is not an object"); continue; }
                    var id = s.TryGetProperty("id", out var idv) && idv.ValueKind == JsonValueKind.String ? idv.GetString()! : "";
                    if (!shape.IsMatch(id)) errors.Add($"session id of the wrong shape for {audience}: '{Short(id)}'");
                    else if (!seen.Add(id)) errors.Add($"duplicate session id '{id}'");
                    if (!(s.TryGetProperty("k", out var k) && k.ValueKind == JsonValueKind.Number && k.TryGetInt32(out var kn) && topics.Contains(kn)))
                        errors.Add($"session '{Short(id)}' has a k that is not a topic");
                    if (audience == "public")
                        foreach (var f in PrivateOnly)
                            if (s.TryGetProperty(f, out _)) errors.Add($"public session '{Short(id)}' carries the private-only field '{f}'");
                    if (s.TryGetProperty("th", out var th) && th.ValueKind == JsonValueKind.True && shape.IsMatch(id)) thumbIds.Add(id);
                }
            }

            if (audience == "public" && root.TryGetProperty("stats", out var st) && st.ValueKind == JsonValueKind.Object && st.TryGetProperty("open", out _))
                errors.Add("public stats carry the private-only 'open'");

            return (year, sessions, thumbIds, errors.Distinct().ToList());
        }
    }

    private static HashSet<int> Ids(JsonElement root, string list)
    {
        var ids = new HashSet<int>();
        if (root.TryGetProperty(list, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var x in arr.EnumerateArray())
                if (x.ValueKind == JsonValueKind.Object && x.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var n)) ids.Add(n);
        return ids;
    }

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;
}

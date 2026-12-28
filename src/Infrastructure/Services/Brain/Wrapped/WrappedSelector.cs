using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PKS.Infrastructure.Services.Brain.Sessions;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

/// Picks the sessions a Wrapped covers: three or more prompts the user actually
/// typed inside the date range. Reads only the brain's firehoses and per-session
/// records — never transcripts, except the tail of one for its last reply.
public sealed class WrappedSelector(string brainRoot, string? home = null)
{
    public const int MinPrompts = SessionLiveState.MinPrompts;

    private readonly string _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static readonly Regex AutoSlug = SessionLiveState.AutoSlug;

    private static readonly HashSet<string> FileOps = new(StringComparer.Ordinal)
    { "write", "edit", "multiedit", "notebookedit", "create", "read" };

    public static bool IsTyped(string? text) => SessionLiveState.IsTyped(text);

    public async Task<List<WrappedCandidate>> SelectAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var lo = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var hi = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        // sessionId → (timestamp, text), deduped on the pair as the prototype did.
        var prompts = new Dictionary<string, SortedSet<(DateTimeOffset, string)>>(StringComparer.Ordinal);
        await foreach (var row in ReadJsonl(Path.Combine(brainRoot, "prompts.jsonl"), ct))
        {
            var sid = Str(row, "sessionId");
            if (sid.Length == 0 || sid.StartsWith("agent-", StringComparison.Ordinal)) continue;
            if (AutoSlug.IsMatch(Str(row, "projectSlug"))) continue;
            var text = Str(row, "text");
            if (!IsTyped(text)) continue;
            if (!DateTimeOffset.TryParse(Str(row, "timestampUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts)) continue;
            if (ts < lo || ts >= hi) continue;
            if (!prompts.TryGetValue(sid, out var set)) prompts[sid] = set = new SortedSet<(DateTimeOffset, string)>();
            set.Add((ts, text));
        }

        var keep = prompts.Where(p => p.Value.Count >= MinPrompts).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

        var edited = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var read = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        await foreach (var row in ReadJsonl(Path.Combine(brainRoot, "files.jsonl"), ct))
        {
            var sid = Str(row, "sessionId");
            if (!keep.ContainsKey(sid)) continue;
            var op = Str(row, "op");
            if (!FileOps.Contains(op)) continue;
            var target = op == "read" ? read : edited;
            if (!target.TryGetValue(sid, out var counts)) target[sid] = counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var fp = Str(row, "filePath");
            counts[fp] = counts.GetValueOrDefault(fp) + 1;
        }

        var meta = ReadSessionMeta(keep.Keys.ToHashSet(StringComparer.Ordinal));
        var live = new SessionLiveState(_home);
        var open = live.OpenSessions();
        var tabs = live.TabNames();

        var result = new List<WrappedCandidate>();
        foreach (var (sid, set) in keep)
        {
            meta.TryGetValue(sid, out var m);
            var src = m.Source is { Length: > 0 } s && File.Exists(s) ? s : "";
            result.Add(new WrappedCandidate
            {
                Id = sid,
                Cwd = m.Cwd ?? "",
                Source = src,
                First = set.Min.Item1,
                Last = set.Max.Item1,
                Prompts = set.Select(p => p.Item2).ToList(),
                Days = set.Select(p => DateOnly.FromDateTime(p.Item1.UtcDateTime)).Distinct().ToList(),
                Edited = Top(edited.GetValueOrDefault(sid)),
                Read = Top(read.GetValueOrDefault(sid)),
                Open = open.Contains(sid),
                Tab = tabs.GetValueOrDefault(sid, ""),
            });
        }

        result.Sort((a, b) => b.Last.CompareTo(a.Last));
        return result;
    }

    private static List<(string, int)> Top(Dictionary<string, int>? counts) =>
        counts is null ? [] : counts.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal)
            .Take(60).Select(c => (c.Key, c.Value)).ToList();

    private Dictionary<string, (string? Cwd, string? Source)> ReadSessionMeta(HashSet<string> wanted)
    {
        var meta = new Dictionary<string, (string?, string?)>(StringComparer.Ordinal);
        var projects = Path.Combine(brainRoot, "projects");
        if (!Directory.Exists(projects)) return meta;
        foreach (var dir in Directory.EnumerateDirectories(projects))
        {
            var sessions = Path.Combine(dir, "sessions");
            if (!Directory.Exists(sessions)) continue;
            foreach (var sid in wanted)
            {
                if (meta.ContainsKey(sid)) continue;
                var file = Path.Combine(sessions, sid + ".json");
                if (!File.Exists(file)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var cwd = Str(doc.RootElement, "realCwd");
                    if (cwd.Length == 0) cwd = Str(doc.RootElement, "cwd");
                    meta[sid] = (cwd, Str(doc.RootElement, "sourcePath"));
                }
                catch (JsonException) { }
                catch (IOException) { }
            }
        }

        return meta;
    }

    /// Claude's last substantial reply, from the transcript's final 3 MB.
    public static string LastReply(string? path) => SessionLiveState.LastReply(path);

    private static async IAsyncEnumerable<JsonElement> ReadJsonl(string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (!File.Exists(path)) yield break;
        using var sr = new StreamReader(path);
        string? line;
        while ((line = await sr.ReadLineAsync(ct)) is not null)
        {
            if (line.Length == 0) continue;
            JsonElement el;
            try
            {
                using var doc = JsonDocument.Parse(line);
                el = doc.RootElement.Clone();
            }
            catch (JsonException) { continue; }
            yield return el;
        }
    }

    private static string Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
}

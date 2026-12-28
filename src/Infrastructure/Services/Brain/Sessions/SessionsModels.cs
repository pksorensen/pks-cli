using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Brain.Sessions;

// Tråde contract: agentic-live-www docs/specs/sessions/README.md.
// The record below IS the allow-list (§2.1). Nothing else about a session is
// ever serialised into what leaves this machine: no prompt, reply, tool output,
// file list, motif, waitingFor, claudeName, status or branch (§2.2).

/// One session on this machine, as uploaded (§2.1). Exactly 16 fields.
public sealed class SessionsRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("tool")] public string Tool { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = [];
    [JsonPropertyName("topic")] public string Topic { get; set; } = "";
    [JsonPropertyName("area")] public string Area { get; set; } = "";
    [JsonPropertyName("project")] public string Project { get; set; } = "";
    [JsonPropertyName("cwd")] public string Cwd { get; set; } = "";
    [JsonPropertyName("tab")] public string? Tab { get; set; }
    [JsonPropertyName("first")] public long First { get; set; }
    [JsonPropertyName("last")] public long Last { get; set; }
    [JsonPropertyName("prompts")] public int Prompts { get; set; }
    [JsonPropertyName("resumable")] public bool Resumable { get; set; }
    [JsonPropertyName("related")] public List<string> Related { get; set; } = [];
    [JsonPropertyName("thh")] public string? Thh { get; set; }
}

/// The upload body of `PUT …/sessions/machines/<machine>` (§2.3).
public sealed class SessionsSlice
{
    [JsonPropertyName("v")] public int V { get; set; } = 1;
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("builtAt")] public long BuiltAt { get; set; }
    [JsonPropertyName("sessions")] public List<SessionsRecord> Sessions { get; set; } = [];
}

/// The body of `PUT …/sessions/machines/<machine>/live` (§5.3).
public sealed class SessionsLive
{
    [JsonPropertyName("v")] public int V { get; set; } = 1;
    [JsonPropertyName("open")] public List<string> Open { get; set; } = [];
    [JsonPropertyName("last")] public Dictionary<string, long> Last { get; set; } = new(StringComparer.Ordinal);
}

/// What the builder knows about one session. Local only: never serialised to
/// the server. Everything uploaded goes through <see cref="SessionsRecords.Build"/>.
public sealed record SessionsFacts
{
    public required string Id { get; init; }
    public required string Tool { get; init; }
    public string Cwd { get; init; } = "";
    public string Project { get; init; } = "";
    public string Tab { get; init; } = "";
    public long First { get; init; }
    public long Last { get; init; }
    public int Prompts { get; init; }
    public bool Resumable { get; init; }
    public string ClaudeTitle { get; init; } = "";
}

public static class SessionsJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };

    public const int MaxSliceBytes = 2 * 1024 * 1024;
    public const int MaxLiveBytes = 64 * 1024;
    public const int MaxSessions = 3000;
    public const int MaxThumbBytes = 300 * 1024;

    /// The field names of §2.1, in order. A test holds <see cref="SessionsRecord"/> to it.
    public static readonly IReadOnlyList<string> RecordFields =
    [
        "id", "tool", "title", "summary", "tags", "topic", "area", "project", "cwd", "tab",
        "first", "last", "prompts", "resumable", "related", "thh",
    ];

    public static readonly Regex IdPattern = new("^[A-Za-z0-9][A-Za-z0-9_-]{7,79}$", RegexOptions.Compiled);
    public static readonly Regex MachinePattern = new("^[a-z0-9][a-z0-9-]{2,39}$", RegexOptions.Compiled);
    public static readonly Regex ThhPattern = new("^[0-9a-f]{16}$", RegexOptions.Compiled);
    public static readonly IReadOnlySet<string> Tools = new HashSet<string>(StringComparer.Ordinal) { "claude", "codex", "opencode" };

    /// sha256 over the slice with `builtAt` zeroed: two builds of the same
    /// sessions compare equal however far apart they were made.
    public static string ContentHash(SessionsSlice slice)
    {
        var copy = new SessionsSlice { V = slice.V, Label = slice.Label, BuiltAt = 0, Sessions = slice.Sessions };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(copy, Options))))
            .ToLowerInvariant();
    }
}

/// The only way a <see cref="SessionsRecord"/> is made: every string cleaned of
/// control characters and capped, every rule of §2.1 applied, so the server's
/// 422 is never earned by a model reply with a newline in it.
public static class SessionsRecords
{
    public static bool IsAbsolute(string cwd) =>
        cwd.StartsWith('/') || Regex.IsMatch(cwd, @"^[A-Za-z]:\\");

    /// Control characters (U+0000–U+001F, U+007F) become spaces; runs of
    /// whitespace collapse; the result is trimmed and capped.
    public static string Clean(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(ch < 0x20 || ch == 0x7F ? ' ' : ch);
        var flat = Regex.Replace(sb.ToString(), @"\s{2,}", " ").Trim();
        if (flat.Length <= max) return flat;
        // Do not cut a surrogate pair in half.
        var cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(flat[cut - 1])) cut--;
        return flat[..cut].TrimEnd() + "…";
    }

    /// Null when the session cannot be uploaded at all (bad id, unknown tool,
    /// relative cwd). `related` is filtered later, against the final slice.
    public static SessionsRecord? Build(SessionsFacts f, string? title, string? summary, IEnumerable<string>? tags,
        string? topic, string? area, IEnumerable<string>? related, string? thh)
    {
        if (!SessionsJson.IdPattern.IsMatch(f.Id)) return null;
        if (!SessionsJson.Tools.Contains(f.Tool)) return null;
        var cwd = Clean(f.Cwd, 300);
        if (cwd.Length == 0 || !IsAbsolute(cwd) || cwd != f.Cwd.Trim()) return null;
        var project = Clean(f.Project, 80);

        var t = Clean(title, 70);
        if (t.Length == 0) t = Clean(f.ClaudeTitle, 70);
        if (t.Length == 0) t = Clean(f.Tab, 70);
        if (t.Length == 0) t = Clean(project.Length > 0 ? project : "Session " + f.Id[..8], 70);

        var first = Math.Max(0, f.First);
        var last = Math.Max(first, f.Last);
        return new SessionsRecord
        {
            Id = f.Id,
            Tool = f.Tool,
            Title = t,
            Summary = Clean(summary, 600),
            Tags = (tags ?? []).Select(x => Clean(x, 32)).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).Take(5).ToList(),
            Topic = Clean(topic, 60),
            Area = Clean(area, 60),
            Project = project,
            Cwd = cwd,
            Tab = Clean(f.Tab, 60) is { Length: > 0 } tab ? tab : null,
            First = first,
            Last = last,
            Prompts = Math.Clamp(f.Prompts, 0, 100_000),
            Resumable = f.Resumable,
            Related = (related ?? []).Where(r => SessionsJson.IdPattern.IsMatch(r) && r != f.Id).Distinct(StringComparer.Ordinal).Take(6).ToList(),
            Thh = thh is { } h && SessionsJson.ThhPattern.IsMatch(h) ? h : null,
        };
    }

    /// Final slice: newest first (ties by id), capped at 3000, `related` limited
    /// to ids of the same slice.
    public static SessionsSlice Slice(string label, long builtAt, IEnumerable<SessionsRecord> records)
    {
        var list = records
            .GroupBy(r => r.Id, StringComparer.Ordinal).Select(g => g.First())
            .OrderByDescending(r => r.Last).ThenBy(r => r.Id, StringComparer.Ordinal)
            .Take(SessionsJson.MaxSessions).ToList();
        var ids = list.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var r in list) r.Related = r.Related.Where(ids.Contains).ToList();
        return new SessionsSlice { Label = Clean(label, 40), BuiltAt = builtAt, Sessions = list };
    }
}

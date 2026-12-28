using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

// The bundle format is docs/specs/wrapped/README.md §2 in the agentic-live-www
// repository. The private and the public bundle are deliberately two sets of
// types: the public one is built field by field from an allow-list, so a field
// added to the private row can never ride along into what visitors see.

/// One session picked from the brain: what the model calls and the clustering need.
public sealed record WrappedCandidate
{
    public required string Id { get; init; }
    public string Cwd { get; init; } = "";
    public string Source { get; init; } = "";
    public required DateTimeOffset First { get; init; }
    public required DateTimeOffset Last { get; init; }
    public required IReadOnlyList<string> Prompts { get; init; }
    /// Distinct UTC days with a typed prompt in range — feeds "active days".
    public IReadOnlyList<DateOnly> Days { get; init; } = [];
    public IReadOnlyList<(string Path, int Count)> Edited { get; init; } = [];
    public IReadOnlyList<(string Path, int Count)> Read { get; init; } = [];
    public bool Open { get; init; }
    public string Tab { get; init; } = "";
}

/// What the summary model returns for one session.
public sealed record WrappedSummary
{
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("summary")] public string Summary { get; init; } = "";
    [JsonPropertyName("tags")] public List<string> Tags { get; init; } = [];
    [JsonPropertyName("topic")] public string Topic { get; init; } = "";
    [JsonPropertyName("motif")] public string Motif { get; init; } = "";
}

/// What the masking model returns for one session.
public sealed record WrappedMask
{
    [JsonPropertyName("action")] public string Action { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("summary")] public string Summary { get; init; } = "";
    [JsonPropertyName("tags")] public List<string> Tags { get; init; } = [];
    [JsonPropertyName("motif")] public string Motif { get; init; } = "";
    [JsonPropertyName("why")] public string Why { get; init; } = "";
}

public sealed class WrappedArea
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public sealed class WrappedTopic
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("about")] public string About { get; set; } = "";
    [JsonPropertyName("area")] public int Area { get; set; }
    [JsonPropertyName("n")] public int N { get; set; }
}

public sealed class WrappedStats
{
    [JsonPropertyName("sessions")] public int Sessions { get; set; }
    [JsonPropertyName("prompts")] public int Prompts { get; set; }
    [JsonPropertyName("activeDays")] public int ActiveDays { get; set; }
    [JsonPropertyName("topics")] public int Topics { get; set; }
    [JsonPropertyName("busiestMonth")] public string? BusiestMonth { get; set; }
    [JsonPropertyName("longestSession")] public string? LongestSession { get; set; }
    /// Private only. Null is omitted on serialisation, which is how the public stats lose it.
    [JsonPropertyName("open")] public int? Open { get; set; }
}

/// A private row: everything the owner sees.
public sealed class WrappedPrivateSession
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("t")] public string T { get; set; } = "";
    [JsonPropertyName("s")] public string S { get; set; } = "";
    [JsonPropertyName("g")] public List<string> G { get; set; } = [];
    [JsonPropertyName("k")] public int K { get; set; }
    [JsonPropertyName("f")] public long F { get; set; }
    [JsonPropertyName("l")] public long L { get; set; }
    [JsonPropertyName("n")] public int N { get; set; }
    [JsonPropertyName("th")] public bool Th { get; set; }
    /// With `th`: the first 16 lowercase hex of sha256 over the .webp bytes, so the
    /// server can tell a changed picture from the one it holds (contract §2).
    [JsonPropertyName("thh")] public string? Thh { get; set; }
    [JsonPropertyName("rel")] public List<string> Rel { get; set; } = [];
    [JsonPropertyName("o")] public bool? O { get; set; }
    [JsonPropertyName("r")] public string? R { get; set; }
    [JsonPropertyName("cwd")] public string? Cwd { get; set; }
    [JsonPropertyName("tab")] public string? Tab { get; set; }

    /// Not serialised: the image motif, kept beside the row for the thumbnail step.
    [JsonIgnore] public string Motif { get; set; } = "";
    /// Not serialised: days with a typed prompt, for the public stats.
    [JsonIgnore] public IReadOnlyList<DateOnly> Days { get; set; } = [];
}

/// A public row. It has no field for `o`, `r`, `cwd` or `tab` — not null, absent.
public sealed class WrappedPublicSession
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("t")] public string T { get; set; } = "";
    [JsonPropertyName("s")] public string S { get; set; } = "";
    [JsonPropertyName("g")] public List<string> G { get; set; } = [];
    [JsonPropertyName("k")] public int K { get; set; }
    [JsonPropertyName("f")] public long F { get; set; }
    [JsonPropertyName("l")] public long L { get; set; }
    [JsonPropertyName("n")] public int N { get; set; }
    [JsonPropertyName("th")] public bool Th { get; set; }
    /// With `th`: the first 16 lowercase hex of sha256 over the .webp bytes, so the
    /// server can tell a changed picture from the one it holds (contract §2).
    [JsonPropertyName("thh")] public string? Thh { get; set; }
    [JsonPropertyName("rel")] public List<string> Rel { get; set; } = [];
}

public class WrappedBundle<TSession>
{
    [JsonPropertyName("v")] public int V { get; set; } = 1;
    [JsonPropertyName("audience")] public string Audience { get; set; } = "";
    [JsonPropertyName("year")] public int Year { get; set; }
    [JsonPropertyName("from")] public string From { get; set; } = "";
    [JsonPropertyName("to")] public string To { get; set; } = "";
    [JsonPropertyName("generatedAt")] public string GeneratedAt { get; set; } = "";
    [JsonPropertyName("generator")] public string Generator { get; set; } = "";
    [JsonPropertyName("stats")] public WrappedStats Stats { get; set; } = new();
    [JsonPropertyName("areas")] public List<WrappedArea> Areas { get; set; } = [];
    [JsonPropertyName("topics")] public List<WrappedTopic> Topics { get; set; } = [];
    [JsonPropertyName("sessions")] public List<TSession> Sessions { get; set; } = [];
}

public sealed class WrappedPrivateBundle : WrappedBundle<WrappedPrivateSession>;

public sealed class WrappedPublicBundle : WrappedBundle<WrappedPublicSession>;

/// One entry in review.html: what a session looked like before and after masking.
public sealed record WrappedReviewEntry(
    string Id,
    string PublicId,
    string Outcome,
    string BeforeTitle,
    string BeforeSummary,
    string AfterTitle,
    string AfterSummary,
    string Why);

public static class WrappedJson
{
    /// The relaxed encoder writes æ, ø, å and & as themselves. That matters beyond
    /// size: the fail-closed scan runs regexes over this exact text, and a name
    /// written as `\u00f8` would slip past a pattern looking for `ø`.
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };

    public const int MaxBundleBytes = 8 * 1024 * 1024;
    public const int MaxThumbBytes = 300 * 1024;
    public const int MaxTitle = 70;
    public const int MaxSummary = 600;
    public const int MaxTags = 5;
    public const int MaxRelated = 4;

    public static string Cap(string? s, int max)
    {
        s = (s ?? "").Trim();
        return s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
    }

    /// `thh`: the first 16 lowercase hex of sha256 over the thumbnail bytes.
    public static string ThumbHash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16].ToLowerInvariant();

    /// `th` and `thh` for the thumbnail at `path`, if there is one.
    public static (bool Th, string? Thh) Thumb(string path) =>
        File.Exists(path) ? (true, ThumbHash(File.ReadAllBytes(path))) : (false, null);

    public static bool IsWebp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 12
        && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
        && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

/// `~/.pks-cli/brain/wrapped.json` — whose names may stay in the public bundle.
///
/// ```json
/// { "own": ["Agentics", "pks-cli"],
///   "foreign": [{ "name": "Tangkraft", "pattern": "tangkraft" }],
///   "unsorted": [],
///   "replace": [{ "pattern": "…", "with": "…" }] }
/// ```
///
/// `own` may keep its name; everything in `foreign` is removed, and its pattern
/// (case-insensitive .NET regex; the name itself when empty) is what the
/// fail-closed check runs over the final public bundle. `unsorted` is what the
/// seeding step found but could not classify — the command refuses to run while
/// it is non-empty, because guessing would mean either leaking a customer or
/// hiding the user's own work. `replace` is optional: phrases that must never
/// appear in either bundle, replaced before and after every model call.
public sealed class WrappedNames
{
    [JsonPropertyName("own")] public List<string> Own { get; set; } = [];
    [JsonPropertyName("foreign")] public List<WrappedForeignName> Foreign { get; set; } = [];
    [JsonPropertyName("unsorted")] public List<string> Unsorted { get; set; } = [];
    [JsonPropertyName("replace")] public List<WrappedReplacement> Replace { get; set; } = [];

    /// Anything else the user keeps in the file survives a rewrite.
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// Compiled foreign patterns. Throws <see cref="WrappedNamesException"/> on a
    /// pattern that does not compile: an unusable pattern cannot protect anything,
    /// and silently skipping it would publish exactly the name it was meant to catch.
    public IReadOnlyList<(string Name, Regex Pattern)> CompileForeign()
    {
        var list = new List<(string, Regex)>();
        foreach (var f in Foreign)
        {
            var name = (f.Name ?? "").Trim();
            var pattern = string.IsNullOrWhiteSpace(f.Pattern) ? DefaultPattern(name) : f.Pattern!;
            if (pattern.Length == 0) continue;
            try
            {
                list.Add((name.Length > 0 ? name : pattern,
                    new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))));
            }
            catch (ArgumentException ex)
            {
                throw new WrappedNamesException($"The foreign pattern for '{name}' is not a valid regex: {ex.Message}");
            }
        }

        return list;
    }

    /// The name with any of `-`, `_` or a space (or nothing) between its parts, so a
    /// folder slug such as `havnen-app` also catches "Havnen App" and "havnenapp".
    public static string DefaultPattern(string name)
    {
        var parts = Regex.Split(name.Trim(), @"[-_\s]+").Where(p => p.Length > 0).Select(Regex.Escape).ToList();
        return string.Join(@"[-_\s]?", parts);
    }

    public IReadOnlyList<(Regex Pattern, string With)> CompileReplace()
    {
        var list = new List<(Regex, string)>();
        foreach (var r in Replace)
        {
            if (string.IsNullOrWhiteSpace(r.Pattern)) continue;
            try
            {
                list.Add((new Regex(r.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)),
                    r.With ?? ""));
            }
            catch (ArgumentException ex)
            {
                throw new WrappedNamesException($"A replace pattern is not a valid regex: {ex.Message}");
            }
        }

        return list;
    }

    /// Changes when anything that decides masking changes, so cached masks are
    /// redone after the user re-sorts a name.
    public string Fingerprint()
    {
        var text = JsonSerializer.Serialize(new
        {
            own = Own.Order(StringComparer.Ordinal),
            foreign = Foreign.Select(f => $"{f.Name}\u0001{f.Pattern}").Order(StringComparer.Ordinal),
            replace = Replace.Select(r => $"{r.Pattern}\u0001{r.With}"),
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }
}

public sealed class WrappedForeignName
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("pattern")] public string? Pattern { get; set; }
}

public sealed class WrappedReplacement
{
    [JsonPropertyName("pattern")] public string Pattern { get; set; } = "";
    [JsonPropertyName("with")] public string? With { get; set; }
}

public sealed class WrappedNamesException(string message) : Exception(message);

/// Loads, seeds and salts. The salt sits next to the names file, never in the
/// output folder: anyone holding it and a session id could undo the public ids.
public sealed class WrappedNamesStore(string path)
{
    public string Path { get; } = path;
    public string SaltPath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "wrapped.salt");

    public static string DefaultPath(string brainRoot) => System.IO.Path.Combine(brainRoot, "wrapped.json");

    public bool Exists => File.Exists(Path);

    public WrappedNames Load()
    {
        try
        {
            return JsonSerializer.Deserialize<WrappedNames>(File.ReadAllText(Path)) ?? new WrappedNames();
        }
        catch (JsonException ex)
        {
            throw new WrappedNamesException($"{Path} is not valid JSON: {ex.Message}");
        }
    }

    /// Writes a first file with every candidate in `unsorted`. Never overwrites.
    public WrappedNames Seed(IEnumerable<string> candidates)
    {
        if (Exists) return Load();
        var names = new WrappedNames
        {
            Unsorted = candidates.Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
        };
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        File.WriteAllText(Path, JsonSerializer.Serialize(names, WrappedJson.Indented));
        return names;
    }

    public string Salt()
    {
        if (File.Exists(SaltPath))
        {
            var existing = File.ReadAllText(SaltPath).Trim();
            if (existing.Length >= 16) return existing;
        }

        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SaltPath)!);
        File.WriteAllText(SaltPath, salt);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(SaltPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return salt;
    }

    /// Folder names worth asking about: every child of a `customers/` directory
    /// above a session's working directory. These are the names most likely to be
    /// someone else's, and the only ones a machine can find without guessing.
    public static IEnumerable<string> DiscoverCandidates(IEnumerable<string> cwds)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cwd in cwds)
        {
            if (string.IsNullOrEmpty(cwd)) continue;
            var parts = cwd.Split('/');
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i] != "customers") continue;
                roots.Add(string.Join('/', parts[..(i + 1)]));
            }
        }

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(root).ToList(); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var d in dirs)
            {
                var name = System.IO.Path.GetFileName(d);
                if (!name.StartsWith('.')) yield return name;
            }
        }
    }
}

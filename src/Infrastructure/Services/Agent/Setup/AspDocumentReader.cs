using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Agent.Setup;

/// <summary>
/// A document that breaks a rule of the protocol. The message names the field and is safe to show:
/// it never repeats a value that could be a credential.
/// </summary>
public sealed class AspDocumentException(string message, bool refusesEverything = false) : Exception(message)
{
    /// <summary>
    /// True for something no honest platform sends, such as a command to run or a credential value.
    /// One of those in one profile is reason enough to use nothing from the platform. Any other
    /// mistake in a profile costs that profile only.
    /// </summary>
    public bool RefusesEverything { get; } = refusesEverything;
}

/// <summary>
/// Reads the four ASP documents, and refuses one that breaks a rule rather than using the rest of it.
/// The profile list is the exception: a profile that breaks a rule is skipped and named in
/// <see cref="AspProfileList.Skipped"/>, because one project's mistake must not take every other
/// project away from the person.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is checked is what is used.</b> The values are taken out here, by exact name, and handed
/// on as DTOs. A separate check in front of a serializer would leave room for the two to disagree
/// about a name in another case or a name given twice, and that difference is all a hostile document
/// needs.
/// </para>
/// <para>
/// <b>Why the names are strict.</b> They become file names and TOML. A quote, a newline or a
/// <c>../</c> in one of them would say something this client did not mean to write. The writer
/// escapes as well (<c>CodexToml</c>); neither is a reason to drop the other.
/// </para>
/// </remarks>
internal static partial class AspDocumentReader
{
    /// <summary>The version this client knows. A higher one is read for what it recognises.</summary>
    private const int KnownVersion = 1;

    // \z and not $, which also accepts a newline at the end.
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:/@-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModelPattern();

    [GeneratedRegex(@"\A[a-z]{1,16}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EffortPattern();

    /// <summary>Members that would carry something to run. The protocol has none, on purpose.</summary>
    private static readonly string[] Executable = ["command", "args"];

    /// <summary>Members that would carry a credential value where only a label belongs.</summary>
    private static readonly string[] SecretBearing =
        ["value", "token", "secret", "password", "api_key", "bearer_token", "http_headers"];

    public static bool IsModelName(string value) => ModelPattern().IsMatch(value);

    // ---- the documents ----

    public static AspServiceDocument ReadService(string json, ICollection<string> warnings)
    {
        using var parsed = Parse(json, "The service document", warnings);
        var root = parsed.RootElement;
        Version(root, "The service document", warnings);

        var platform = Object(root, "platform", "platform");

        return new AspServiceDocument
        {
            V = KnownVersion,
            // `platform.name` is required, and one deployed platform publishes no `platform` at all.
            // It is only ever shown, and the origin is shown beside it, so its absence costs nothing.
            Platform = platform is { } p
                ? new AspPlatform { Name = Text(p, "name", "platform.name"), Documentation = Text(p, "documentation", "platform.documentation") }
                : null,
            Tools = Strings(root, "tools", "tools") ?? [],
            Profiles = Url(root, "profiles", "profiles") ?? throw Missing("profiles"),
            Authorization = Url(root, "authorization", "authorization"),
            LoopbackRedirectUris = Strings(root, "loopback_redirect_uris", "loopback_redirect_uris"),
            PublishesProvider = Bool(root, "publishes_provider"),
        };
    }

    public static AspResourceMetadata ReadMetadata(string json, ICollection<string> warnings)
    {
        using var parsed = Parse(json, "The sign-in metadata", warnings);
        var root = parsed.RootElement;

        return new AspResourceMetadata
        {
            Resource = Raw(root, "resource", "resource"),
            AuthorizationServers = Strings(root, "authorization_servers", "authorization_servers") ?? [],
            ScopesSupported = Strings(root, "scopes_supported", "scopes_supported") ?? [],
            ClientId = Raw(root, "client_id", "client_id"),
        };
    }

    /// <param name="profilesOrigin">Where the document was fetched from. Never taken from the document.</param>
    public static AspProfileList ReadProfiles(string json, string profilesOrigin, ICollection<string> warnings)
    {
        using var parsed = Parse(json, "The profile list", warnings);
        var root = parsed.RootElement;
        Version(root, "The profile list", warnings);

        var source = Object(root, "source", "source") ?? throw Missing("source");
        var statedOrigin = Raw(source, "origin", "source.origin") ?? throw Missing("source.origin");
        if (!string.Equals(AiPlatformUrl.Canonicalize(statedOrigin), profilesOrigin, StringComparison.Ordinal))
            throw new AspDocumentException(
                $"source.origin says {Shown(statedOrigin)}, but the document came from {profilesOrigin}.");

        var list = new AspProfileList
        {
            V = KnownVersion,
            Source = new AspSource
            {
                Id = Name(source, "id", "source.id") ?? throw Missing("source.id"),
                DisplayName = RequiredText(source, "display_name", "source.display_name"),
                Origin = profilesOrigin,
            },
            Default = Raw(root, "default", "default"),
            ExpiresAt = Instant(root, "expires_at"),
        };

        if (Object(root, "subject", "subject") is { } subject)
            list.Subject = new AspSubject
            {
                Handle = Text(subject, "handle", "subject.handle"),
                DisplayName = Text(subject, "display_name", "subject.display_name"),
            };

        var profiles = Array(root, "profiles", "profiles") ?? throw Missing("profiles");
        var index = 0;

        // Two entries with one id leave nothing to say which is meant, so neither is used. Counted
        // before anything else, so that a broken one still gives the other away.
        var twice = profiles.EnumerateArray().Select(StatedId).OfType<string>()
            .GroupBy(id => id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var item in profiles.EnumerateArray())
        {
            var where = $"profiles[{index++}]";
            var id = StatedId(item);
            try
            {
                if (item.ValueKind != JsonValueKind.Object) throw new AspDocumentException($"{where} is not an object.");

                var profile = ReadProfile(item, where, profilesOrigin);
                if (twice.Contains(profile.Id)) throw new AspDocumentException("the platform published two or more with this id.");

                profile.ExpiresAt ??= list.ExpiresAt;
                list.Profiles.Add(profile);
            }
            catch (AspDocumentException ex) when (!ex.RefusesEverything)
            {
                list.Skipped.Add(new AspSkippedProfile(id, id is null ? where : Shown(id), ex.Message));
            }
        }

        return list;
    }

    /// <summary>
    /// The credential answer. Both shapes in use carry <c>value</c>; the older one adds the label
    /// as <c>env</c>, which nothing needs.
    /// </summary>
    public static AspCredential ReadCredential(string json)
    {
        using var parsed = Parse(json, "The credential answer", []);

        var value = Get(parsed.RootElement, "value") is { ValueKind: JsonValueKind.String } v ? String(v, "value") : null;
        if (string.IsNullOrEmpty(value))
            throw new AspDocumentException("The credential answer carries no `value`.");

        // It is going into a header. A control character there is refused by every HTTP stack, and
        // says that this is not the credential.
        if (value.Any(char.IsControl))
            throw new AspDocumentException("The credential answer carries a `value` with control characters in it.");

        return new AspCredential(SecretValue.From(value), Instant(parsed.RootElement, "expires_at"));
    }

    /// <summary>
    /// What an error answer says to the person: the <c>detail</c> of a problem document (RFC 9457),
    /// or its title. Null when the body is something else.
    /// </summary>
    public static string? ProblemDetail(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;

            foreach (var name in new[] { "detail", "title" })
                if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    && Clean(StringOrNull(v)) is { Length: > 0 } text)
                    return text.Length > 500 ? text[..500] : text;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { /* a web page, or nothing useful */ }

        return null;
    }

    /// <summary>
    /// Text for people, without the characters that would move the cursor, recolour the terminal or
    /// reorder what is on the line.
    /// </summary>
    public static string? Clean(string? text)
    {
        if (text is null) return null;

        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
            if (!char.IsControl(c) && c is not ((>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')))
                sb.Append(c);

        return sb.ToString().Trim();
    }

    // ---- one profile ----

    /// <summary>
    /// The id an entry gives itself, whether or not it is one this client may use. An earlier version
    /// may have stored a profile under it. Null when there is none to read.
    /// </summary>
    private static string? StatedId(JsonElement item)
    {
        try
        {
            return item.ValueKind == JsonValueKind.Object ? Raw(item, "id", "id") : null;
        }
        catch (AspDocumentException)
        {
            return null;
        }
    }

    private static AspProfile ReadProfile(JsonElement item, string where, string origin)
    {
        Forbid(item, where, Executable);

        var profile = new AspProfile
        {
            Id = Name(item, "id", $"{where}.id") ?? throw Missing($"{where}.id"),
            DisplayName = RequiredText(item, "display_name", $"{where}.display_name"),
            Description = Text(item, "description", $"{where}.description"),
            Group = Text(item, "group", $"{where}.group"),
            ExpiresAt = Instant(item, "expires_at"),
        };

        var credentials = new List<string>();
        if (CredentialUrl(item, $"{where}.credential", origin) is { } own) credentials.Add(own);

        if (Object(item, "provider", $"{where}.provider") is { } provider)
        {
            var at = $"{where}.provider";
            Forbid(provider, at, Executable, SecretBearing);
            profile.Provider = new AspProvider
            {
                Name = Text(provider, "name", $"{at}.name"),
                BaseUrl = Url(provider, "base_url", $"{at}.base_url") ?? throw Missing($"{at}.base_url"),
                WireApi = Clean(Raw(provider, "wire_api", $"{at}.wire_api")) ?? throw Missing($"{at}.wire_api"),
                Auth = ReadAuth(provider, $"{at}.auth", origin, credentials),
            };
        }

        if (Object(item, "model", $"{where}.model") is { } model)
            profile.Model = new AspModel
            {
                Default = Matching(ModelPattern(), model, "default", $"{where}.model.default"),
                Allow = Strings(model, "allow", $"{where}.model.allow")?
                    .Select(m => ModelPattern().IsMatch(m) ? m : throw BadName($"{where}.model.allow", m)).ToList(),
                ReasoningEffort = Matching(EffortPattern(), model, "reasoning_effort", $"{where}.model.reasoning_effort"),
            };

        profile.McpServers = Entries(item, "mcp_servers", where, (server, at) => new AspMcpServer
        {
            Name = Name(server, "name", $"{at}.name") ?? throw Missing($"{at}.name"),
            Url = Url(server, "url", $"{at}.url") ?? throw Missing($"{at}.url"),
            Auth = ReadAuth(server, $"{at}.auth", origin, credentials),
            McpApps = Bool(server, "mcp_apps"),
        });
        NoDuplicates(profile.McpServers?.Select(s => s.Name), $"{where}.mcp_servers", "name");

        profile.Marketplaces = Entries(item, "marketplaces", where, (marketplace, at) => new AspMarketplace
        {
            Name = Name(marketplace, "name", $"{at}.name") ?? throw Missing($"{at}.name"),
            Url = Url(marketplace, "url", $"{at}.url") ?? throw Missing($"{at}.url"),
        });
        NoDuplicates(profile.Marketplaces?.Select(m => m.Name), $"{where}.marketplaces", "name");

        // The older shape puts the address inside each `auth`. It is still one credential for one
        // profile, so more than one address leaves nothing to go by.
        var distinct = credentials.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count > 1)
            throw new AspDocumentException($"{where} names more than one `credential` address.");
        profile.Credential = distinct.FirstOrDefault();

        return profile;
    }

    private static AspAuth? ReadAuth(JsonElement parent, string where, string origin, List<string> credentials)
    {
        if (Object(parent, "auth", where) is not { } auth) return null;

        Forbid(auth, where, Executable, SecretBearing);

        // `env` is what the label was called before `env_var`. Both are checked, so an unusable one
        // cannot hide behind the other. `kind` is not read: `header` alone says which form it is.
        var label = Name(auth, "env_var", $"{where}.env_var");
        var older = Name(auth, "env", $"{where}.env");
        if (CredentialUrl(auth, $"{where}.credential", origin) is { } url) credentials.Add(url);

        return new AspAuth { EnvVar = label ?? older, Header = Name(auth, "header", $"{where}.header") };
    }

    private static string? CredentialUrl(JsonElement obj, string where, string origin)
    {
        var url = Url(obj, "credential", where);
        if (url is null) return null;
        if (!AiPlatformUrl.IsSameOrigin(url, origin))
            throw new AspDocumentException(
                $"{where} is on another origin than the profiles ({origin}), and your sign-in for that origin goes nowhere else.");

        return url;
    }

    // ---- primitives ----

    private static JsonDocument Parse(string json, string what, ICollection<string> warnings)
    {
        try
        {
            // A name given twice is refused before anything else looks at it.
            using (JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false })) { }

            var normalized = AspJsonNames.Normalize(json);
            if (!ReferenceEquals(normalized, json))
                warnings.Add($"{what} uses camelCase field names. The protocol says snake_case; I read them anyway.");

            var doc = JsonDocument.Parse(normalized);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;

            doc.Dispose();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Not passed on: a parser quotes the text it stopped at, and this may be a credential.
        }

        throw new AspDocumentException($"{what} is not a JSON object I can read.");
    }

    private static void Version(JsonElement root, string what, ICollection<string> warnings)
    {
        if (Get(root, "v") is not { } v) throw Missing("v");
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version < 1)
            throw new AspDocumentException($"{what} has a `v` that is not a version number.");

        if (version > KnownVersion)
            warnings.Add($"{what} is v{version.ToString(CultureInfo.InvariantCulture)} and this pks knows v{KnownVersion}. "
                         + "I read the fields I recognise. Update pks if something is missing.");
    }

    /// <summary>A member's value, or null when it is absent or JSON null. The two mean the same here.</summary>
    private static JsonElement? Get(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    /// <summary>
    /// The text of a string, or null when it is not text: half a surrogate pair, which is what cutting
    /// a string in the middle of an emoji leaves, makes <c>GetString</c> throw.
    /// </summary>
    internal static string? StringOrNull(JsonElement value)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string String(JsonElement value, string where)
        => StringOrNull(value) ?? throw new AspDocumentException($"{where} holds half a character, so it is not text I can read.");

    private static string? Raw(JsonElement obj, string name, string where)
    {
        if (Get(obj, name) is not { } value) return null;

        return value.ValueKind == JsonValueKind.String ? String(value, where) : throw new AspDocumentException($"{where} is not text.");
    }

    private static string? Text(JsonElement obj, string name, string where) => Clean(Raw(obj, name, where));

    private static string RequiredText(JsonElement obj, string name, string where)
        => Text(obj, name, where) is { Length: > 0 } text ? text : throw Missing(where);

    private static string? Name(JsonElement obj, string name, string where) => Matching(NamePattern(), obj, name, where);

    private static string? Matching(Regex pattern, JsonElement obj, string name, string where)
        => Raw(obj, name, where) is not { } value ? null : pattern.IsMatch(value) ? value : throw BadName(where, value);

    /// <summary>
    /// An absolute URL, <c>https</c> unless the host is loopback, and without user info: that would
    /// be a credential in the document.
    /// </summary>
    private static string? Url(JsonElement obj, string name, string where)
    {
        if (Raw(obj, name, where) is not { } value) return null;

        // Uri trims and tolerates more than a config file should ever hold.
        if (value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '"' or '\\' or '<' or '>')
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http"))
            throw new AspDocumentException($"{where} is not an absolute https URL.");

        if (uri.UserInfo.Length > 0)
            throw new AspDocumentException($"{where} has a user name or password in it.");

        return AiPlatformUrl.IsAllowedScheme(value)
            ? value
            : throw new AspDocumentException($"{where} is http. Only https is allowed, except on this machine.");
    }

    private static bool? Bool(JsonElement obj, string name)
        => Get(obj, name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } value ? value.GetBoolean() : null;

    /// <summary>An instant, or null when there is none that can be read. Then nothing expires on its word.</summary>
    private static DateTimeOffset? Instant(JsonElement obj, string name)
        => Get(obj, name) is { ValueKind: JsonValueKind.String } value
           && DateTimeOffset.TryParse(StringOrNull(value), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

    private static JsonElement? Object(JsonElement obj, string name, string where)
        => Get(obj, name) is not { } value ? null
            : value.ValueKind == JsonValueKind.Object ? value
            : throw new AspDocumentException($"{where} is not an object.");

    private static JsonElement? Array(JsonElement obj, string name, string where)
        => Get(obj, name) is not { } value ? null
            : value.ValueKind == JsonValueKind.Array ? value
            : throw new AspDocumentException($"{where} is not a list.");

    private static List<string>? Strings(JsonElement obj, string name, string where)
        => Array(obj, name, where)?.EnumerateArray()
            .Select(e => e.ValueKind == JsonValueKind.String ? String(e, where) : throw new AspDocumentException($"{where} holds something that is not text."))
            .ToList();

    private static List<T>? Entries<T>(JsonElement profile, string name, string where, Func<JsonElement, string, T> read)
    {
        if (Array(profile, name, $"{where}.{name}") is not { } array) return null;

        var result = new List<T>();
        foreach (var entry in array.EnumerateArray())
        {
            var at = $"{where}.{name}[{result.Count}]";
            if (entry.ValueKind != JsonValueKind.Object) throw new AspDocumentException($"{at} is not an object.");

            Forbid(entry, at, Executable, SecretBearing);
            result.Add(read(entry, at));
        }

        return result;
    }

    private static void Forbid(JsonElement obj, string where, params string[][] groups)
    {
        foreach (var member in groups.SelectMany(g => g))
            if (Get(obj, member) is not null)
                throw new AspDocumentException(Executable.Contains(member)
                    ? $"{where}.{member} is something to run, and a profile may never carry that."
                    : $"{where}.{member} is where a credential value would be, and a profile may never carry one.",
                    refusesEverything: true);
    }

    private static void NoDuplicates(IEnumerable<string>? names, string where, string field)
    {
        var twice = names?.GroupBy(n => n, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null) throw new AspDocumentException($"{where} has two entries with {field} '{twice.Key}'.");
    }

    private static AspDocumentException Missing(string where) => new($"{where} is missing.");

    private static AspDocumentException BadName(string where, string value) =>
        new($"{where} is not a name I can use: {Shown(value)}. Only letters, digits and a few signs are allowed, starting with a letter or digit.");

    private static string Shown(string value)
    {
        var text = Clean(value) ?? "";

        return "'" + (text.Length > 40 ? text[..40] + "…" : text) + "'";
    }
}

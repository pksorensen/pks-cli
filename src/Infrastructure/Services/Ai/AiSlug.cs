using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>
/// displayName → project id (contracts C§4.2). The portal carries the same rule in JS, and both
/// sides are tested against the shared <c>slug-vectors.json</c>.
/// </summary>
public static partial class AiSlug
{
    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlnumRun();

    /// <summary>The slug, or null when nothing usable is left ("choose an id with --id").</summary>
    public static string? FromDisplayName(string? displayName)
    {
        if (displayName is null) return null;

        var s = displayName.Trim().ToLowerInvariant();
        s = s.Replace("æ", "ae").Replace("ø", "oe").Replace("å", "aa").Replace("ß", "ss");

        var decomposed = s.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);

        s = NonAlnumRun().Replace(sb.ToString(), "-").Trim('-');
        if (s.Length > 63) s = s[..63].Trim('-');

        return s.Length == 0 || !IsValidId(s) ? null : s;
    }

    /// <summary>spec §5.4 identifier rule for project, app and stage ids.</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);
}

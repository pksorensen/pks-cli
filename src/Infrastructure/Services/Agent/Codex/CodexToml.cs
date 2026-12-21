using System.Globalization;
using System.Text;

namespace PKS.Infrastructure.Services.Agent.Codex;

/// <summary>
/// The only way a value or a name becomes TOML in this folder.
///
/// <para>
/// The names are checked where the document is read (<c>AspDocumentReader</c>), and are escaped here
/// all the same. A display name is free text, and a newline in one that was only escaped for quotes
/// would start a line of somebody else's choosing in <c>config.toml</c>.
/// </para>
/// </summary>
public static class CodexToml
{
    /// <summary>A basic string, quotes included.</summary>
    public static string String(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('"');

        // Rune by rune: half a surrogate pair has no UTF-8 form, and becomes U+FFFD here.
        foreach (var rune in value.EnumerateRunes())
            _ = rune.Value switch
            {
                '"' => sb.Append("\\\""),
                '\\' => sb.Append("\\\\"),
                '\b' => sb.Append("\\b"),
                '\t' => sb.Append("\\t"),
                '\n' => sb.Append("\\n"),
                '\f' => sb.Append("\\f"),
                '\r' => sb.Append("\\r"),
                // U+2028 and U+2029 are legal in TOML, but File writes here normalise line endings,
                // and .NET counts them as such: unescaped, one would become a real newline.
                < 0x20 or (>= 0x7F and < 0xA0) or 0x2028 or 0x2029 =>
                    sb.Append("\\u").Append(rune.Value.ToString("X4", CultureInfo.InvariantCulture)),
                _ => sb.Append(rune.ToString()),
            };

        return sb.Append('"').ToString();
    }

    /// <summary>One key: bare where TOML allows it, quoted otherwise.</summary>
    public static string Key(string name) => name.Length > 0 && name.All(IsBare) ? name : String(name);

    /// <summary>A dotted table name. Each part is one key, whatever it contains.</summary>
    public static string Path(params string[] parts) => string.Join('.', parts.Select(Key));

    internal static bool IsBare(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-';

    /// <summary>
    /// Reads a dotted key from <paramref name="pos"/>, leaving it after the last part.
    /// Null when there is none there.
    /// </summary>
    internal static List<string>? ReadKey(string line, ref int pos)
    {
        var parts = new List<string>();
        while (true)
        {
            Skip(line, ref pos);
            if (pos >= line.Length) return null;

            if (line[pos] is '"' or '\'')
            {
                if (ReadQuoted(line, ref pos) is not { } quoted) return null;
                parts.Add(quoted);
            }
            else
            {
                var start = pos;
                while (pos < line.Length && IsBare(line[pos])) pos++;
                if (pos == start) return null;
                parts.Add(line[start..pos]);
            }

            Skip(line, ref pos);
            if (pos >= line.Length || line[pos] != '.') return parts;
            pos++;
        }
    }

    internal static void Skip(string line, ref int pos)
    {
        while (pos < line.Length && line[pos] is ' ' or '\t') pos++;
    }

    private static string? ReadQuoted(string line, ref int pos)
    {
        var quote = line[pos++];
        var sb = new StringBuilder();
        while (pos < line.Length)
        {
            var c = line[pos++];
            if (c == quote) return sb.ToString();
            if (c != '\\' || quote == '\'')
            {
                sb.Append(c);
                continue;
            }

            if (pos >= line.Length) return null;
            var escape = line[pos++];
            switch (escape)
            {
                case 'b': sb.Append('\b'); break;
                case 't': sb.Append('\t'); break;
                case 'n': sb.Append('\n'); break;
                case 'f': sb.Append('\f'); break;
                case 'r': sb.Append('\r'); break;
                case 'e': sb.Append('\u001b'); break;
                case 'u' or 'U' or 'x':
                    var length = escape switch { 'u' => 4, 'U' => 8, _ => 2 };
                    if (pos + length > line.Length
                        || !int.TryParse(line.AsSpan(pos, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
                        || !Rune.TryCreate(code, out var rune)) return null;
                    sb.Append(rune.ToString());
                    pos += length;
                    break;
                default: sb.Append(escape); break;
            }
        }

        return null;
    }
}

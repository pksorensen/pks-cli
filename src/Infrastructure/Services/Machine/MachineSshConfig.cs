using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Machine;

internal sealed record MachineLayout(bool Windows)
{
    public string Os => Windows ? "windows" : "linux";
    // The local account sshd logs certificate holders in as. Deliberately not
    // "pks": that is a plausible name for the owner's own account, and enroll
    // must never adopt, demote or delete a person's login.
    public const string Account = "sa-agentics";

    // Windows: a folder in the enrolling user's profile, where they will look for
    // it. Linux cannot follow: sshd's ChrootDirectory demands that every path
    // component is root-owned and not group/world-writable, which a home
    // directory never is, so the files there live under /srv.
    public string UserProfile { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string DefaultFolder => Windows ? UserProfile.TrimEnd('\\') + "\\.pks" : "/srv/pks";
    public string Manifest => Windows ? @"C:\ProgramData\pks\machine.json" : "/etc/pks/machine.json";
    private string Ssh => Windows ? "C:/ProgramData/ssh" : "/etc/ssh";
    public string Main => $"{Ssh}/sshd_config";
    public string DropIn => $"{Ssh}/sshd_config.d/50-pks.conf";
    public string Ca => $"{Ssh}/pks_ca.pub";
    public string Principals => $"{Ssh}/pks_principals";

    public bool UseDropIn(string main) => !Windows && Regex.IsMatch(main.TrimStart('\uFEFF'),
        "(?im)^[ \\t]*Include[ \\t]+\"?/etc/ssh/sshd_config\\.d/\\*\\.conf\"?(?:\\s|$)");

    public string Block(string folder, bool filesOnly)
    {
        var lines = new List<string>
        {
            MachineSshConfig.Begin,
            $"TrustedUserCAKeys {Ca}",
            $"Match User {Account}",
            $"    AuthorizedPrincipalsFile {Principals}",
            "    AuthorizedKeysFile none",
            "    AuthenticationMethods publickey",
            "    PasswordAuthentication no",
            "    AllowAgentForwarding no",
            "    AllowTcpForwarding no",
            "    X11Forwarding no",
            "    PermitTTY yes"
        };
        if (filesOnly)
        {
            var path = folder.Replace('\\', '/');
            lines.Add("    ChrootDirectory " + (path.Contains(' ') ? $"\"{path}\"" : path));
            lines.Add("    ForceCommand internal-sftp");
        }
        lines.Add(MachineSshConfig.End);
        return string.Join(Windows ? "\r\n" : "\n", lines);
    }
}

internal static class MachineSshConfig
{
    public const string Begin = "# >>> pks machine >>>";
    public const string End = "# <<< pks machine <<<";
    private const string MatchBegin = "# >>> pks machine match >>>";
    private const string MatchEnd = "# <<< pks machine match <<<";

    public static string Insert(string text, string block, bool atTop)
    {
        var original = Remove(text);
        var prefix = original.StartsWith('\uFEFF') ? "\uFEFF" : "";
        var body = original[prefix.Length..];
        var match = Regex.Match(body, @"(?im)^[ \t]*Match(?:\s|$)");
        var index = match.Success ? match.Index : body.Length;
        var newline = block.Contains("\r\n") ? "\r\n" : "\n";
        if (atTop && !Regex.IsMatch(body[..index], @"(?m)^[ \t]*[^#\s]")) index = 0;
        if (atTop && index > 0)
        {
            var split = block.IndexOf($"Match User {MachineLayout.Account}", StringComparison.Ordinal);
            prefix += block[..split] + End + newline;
            block = MatchBegin + newline + block[split..^End.Length] + MatchEnd;
        }
        var insertion = index > 0 && body[index - 1] != '\n' ? newline + block : block + newline;
        return prefix + body.Insert(index, insertion);
    }

    public static string Remove(string text) => RemoveSection(RemoveSection(text, Begin, End), MatchBegin, MatchEnd);

    private static string RemoveSection(string text, string beginMarker, string endMarker)
    {
        var start = text.IndexOf(beginMarker, StringComparison.Ordinal);
        var end = text.IndexOf(endMarker, StringComparison.Ordinal);
        if (start < 0 && end < 0) return text;
        if (start < 0 || end < start || text.LastIndexOf(beginMarker, StringComparison.Ordinal) != start ||
            text.LastIndexOf(endMarker, StringComparison.Ordinal) != end || start > 0 && text[start - 1] is not ('\n' or '\uFEFF'))
            throw new InvalidDataException("Ambiguous pks machine markers in sshd_config.");
        end += endMarker.Length;
        if (text.AsSpan(end).StartsWith("\r\n")) end += 2;
        else if (text.AsSpan(end).StartsWith("\n")) end++;
        else if (end != text.Length) throw new InvalidDataException("Invalid pks machine end marker.");
        else if (start > 0 && text[start - 1] == '\n') start -= start > 1 && text[start - 2] == '\r' ? 2 : 1;
        return text.Remove(start, end - start);
    }
}

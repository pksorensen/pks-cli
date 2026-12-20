using System.Diagnostics;
using System.Text.RegularExpressions;
using PKS.Infrastructure.Services.Machine;

namespace PKS.Infrastructure.Services;

internal sealed record TailnetDevice(string HostName, string? DNSName, bool Online, string[]? TailscaleIPs)
{
    public string Name => MachineRegistration.Sanitize(HostName);
    public string Host => !string.IsNullOrWhiteSpace(DNSName) ? DNSName.TrimEnd('.')
        : TailscaleIPs?.FirstOrDefault() ?? throw new InvalidDataException($"Missing Tailscale address for {Name}.");

    public bool Matches(string name) => Name == name || string.Equals(DNSName?.Split('.')[0], name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Windows' Environment.MachineName is the NetBIOS name, cut at 15 characters, while Tailscale
    /// reports the full host name; machines enrolled before 7.33.2 were registered under the short one.
    /// </summary>
    public bool Is(string name) => Matches(name) || MatchesNetBiosName(name);

    public bool MatchesNetBiosName(string name) =>
        name.Length == 15 && HostName.Length > 15 && MachineRegistration.Sanitize(HostName[..15]) == name;
}

internal sealed record TailnetStatus(string BackendState, TailnetDevice? Self, Dictionary<string, TailnetDevice>? Peer)
{
    public const string NotInstalled = "NotInstalled";
    public bool Running => BackendState == "Running";
    public bool Installed => BackendState != NotInstalled;
    public IEnumerable<TailnetDevice> Devices => (Peer?.Values.AsEnumerable() ?? []).Concat(Self == null ? [] : [Self]);

    /// <summary>
    /// What the user typed — the enrolled name, the label shown on the phone ("Lab PC" or lab-pc)
    /// or the Tailscale name — to the enrolled name the signer knows.
    /// </summary>
    public string Identify(string typed, IReadOnlyList<MachineRegistration> machines)
    {
        var byName = machines.Where(m => m.Name == typed).ToArray();
        if (byName.Length == 1) return byName[0].Name;
        var byLabel = machines.Where(m => string.Equals(m.Label, typed, StringComparison.OrdinalIgnoreCase)
            || MachineRegistration.Sanitize(m.Label) == MachineRegistration.Sanitize(typed)).ToArray();
        if (byLabel.Length == 1) return byLabel[0].Name;
        if (byLabel.Length > 1)
            throw new InvalidOperationException($"More than one machine is labelled '{typed}': {string.Join(", ", byLabel.Select(m => m.Name))}. Use its name.");
        var byDevice = machines.Where(m => Devices.Any(d => d.Is(m.Name) && d.Matches(typed))).ToArray();
        if (byDevice.Length == 1) return byDevice[0].Name;
        throw new InvalidOperationException($"No enrolled machine is named or labelled '{typed}'. See 'pks machine list'.");
    }

    public string Resolve(string name)
    {
        if (!Installed) throw new InvalidOperationException("Install Tailscale first: https://tailscale.com/download");
        if (!Running) throw new InvalidOperationException("Tailscale is not running. Run 'tailscale up' first.");
        var devices = Devices.Where(device => device.Matches(name)).ToArray();
        if (devices.Length == 0) devices = Devices.Where(device => device.MatchesNetBiosName(name)).ToArray();
        if (devices.Length != 1) throw new InvalidOperationException($"Expected exactly one Tailscale device named '{name}', found {devices.Length}.");
        var host = devices[0].Host;
        if (!Regex.IsMatch(host, @"\A[a-zA-Z0-9][a-zA-Z0-9.-]*\z")) throw new InvalidDataException("Invalid tailnet host.");
        return host;
    }
}

internal sealed record MachineConnection(string Machine, string Profile, IReadOnlyList<string> Command,
    string? Local = null, string? Remote = null, bool Upload = false)
{
    public static MachineConnection Connect(string machine, string profile, IReadOnlyList<string> command)
    {
        if (command.Count > 0 && profile == "files") throw new ArgumentException("Use --profile command or --profile shell for a remote command.");
        if (command.Count == 0 && profile == "command") throw new ArgumentException("Provide a command after --.");
        return new(MachineRegistration.ValidateName(machine), MachineRegistration.ValidateProfile(profile), command);
    }

    public static MachineConnection Copy(string source, string destination)
    {
        static bool IsRemote(string value) => !Regex.IsMatch(value, @"^[a-zA-Z]:[/\\]") && Regex.IsMatch(value, @"^[^/\\:]+:");
        var upload = IsRemote(destination);
        if (upload == IsRemote(source)) throw new ArgumentException("Exactly one path must be <machine>:<path>.");
        var parts = (upload ? destination : source).Split(':', 2);
        var local = upload ? source : destination;
        if (string.IsNullOrWhiteSpace(local)) throw new ArgumentException("A local path is required.");
        return new(MachineRegistration.ValidateName(parts[0]), "files", [], Path.GetFullPath(local), parts[1], upload);
    }

    public ProcessStartInfo Build(string host, string key)
    {
        var program = Local != null ? "scp" : Profile == "files" ? "sftp" : "ssh";
        var certificate = key + "-cert.pub";
        if (OperatingSystem.IsWindows()) certificate = certificate.Replace('\\', '/');
        if (certificate.Any(char.IsWhiteSpace)) certificate = $"\"{certificate}\"";
        var start = new ProcessStartInfo(program)
        {
            ArgumentList =
            {
                "-i", key, "-o", $"CertificateFile={certificate}", "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none",
                "-o", "ControlPath=none", "-o", "PreferredAuthentications=publickey"
            }
        };
        if (Profile == "command") start.ArgumentList.Add("-T");
        var target = $"{MachineLayout.Account}@{host}";
        if (Local == null)
        {
            start.ArgumentList.Add(target);
            foreach (var arg in Command) start.ArgumentList.Add(arg);
        }
        else
        {
            var remote = $"{target}:{Remote}";
            start.ArgumentList.Add(Upload ? Local : remote);
            start.ArgumentList.Add(Upload ? remote : Local);
        }
        return start;
    }
}

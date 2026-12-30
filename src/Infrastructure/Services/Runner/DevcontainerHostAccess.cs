using System.Text.Json;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// Reads what a job's devcontainer.json asks of the machine it runs on. The file comes from the
/// project's repository, so it may not hand the job the host: docker's socket, a privileged
/// container, the host's network or processes, or the host's files.
/// What a feature brings with it is not judged here: docker-in-docker is in ordinary use.
/// </summary>
public static partial class DevcontainerHostAccess
{
    /// <param name="Refused">Reasons not to start the container.</param>
    /// <param name="Noted">Allowed because it is in ordinary use, but worth a line in the log.</param>
    public sealed record Verdict(IReadOnlyList<string> Refused, IReadOnlyList<string> Noted);

    private const string Workspace = "<workspace>";
    private const string Home = "<home>";

    private static readonly string[] HostNamespaces = ["network", "net", "pid", "ipc", "uts", "userns", "cgroupns"];

    private static readonly HashSet<string> OrdinaryCapabilities =
        new(StringComparer.OrdinalIgnoreCase) { "NET_ADMIN", "NET_RAW", "SYS_PTRACE" };

    public static Verdict Check(string devcontainerJson)
    {
        var refused = new List<string>();
        var noted = new List<string>();

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(devcontainerJson.TrimStart('\uFEFF'), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException)
        {
            // The devcontainer CLI forgives more than this parser, so the file may still work.
            if (MentionsTheHost().IsMatch(devcontainerJson))
                refused.Add("the file is not valid JSON and names docker's socket or a privileged container");
            else
                noted.Add("the file is not valid JSON, so it could not be checked");
            return new Verdict(refused, noted);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new Verdict(refused, noted);

            foreach (var property in document.RootElement.EnumerateObject())
            {
                var value = property.Value;
                switch (property.Name)
                {
                    case "privileged" when value.ValueKind == JsonValueKind.True:
                        refused.Add("a privileged container (\"privileged\": true)");
                        break;
                    case "mounts" when value.ValueKind == JsonValueKind.Array:
                        foreach (var mount in value.EnumerateArray()) CheckMount(MountFields(mount), refused, noted);
                        break;
                    case "workspaceMount":
                        CheckMount(MountFields(value), refused, noted);
                        break;
                    case "runArgs":
                        CheckRunArgs(Strings(value), refused, noted);
                        break;
                    case "build" when value.ValueKind == JsonValueKind.Object && value.TryGetProperty("options", out var options):
                        CheckRunArgs(Strings(options), refused, noted);
                        break;
                    case "capAdd":
                        foreach (var capability in Strings(value)) CheckCapability(capability, noted);
                        break;
                    case "securityOpt":
                        foreach (var option in Strings(value)) CheckSecurityOption(option, noted);
                        break;
                    case "features" when value.ValueKind == JsonValueKind.Object:
                        foreach (var feature in value.EnumerateObject().Where(f => HostDockerFeature().IsMatch(f.Name)))
                            refused.Add($"docker's socket on the host (feature {feature.Name}); use docker-in-docker instead");
                        break;
                    case "initializeCommand":
                        noted.Add("initializeCommand runs outside the job's container");
                        break;
                    case "dockerComposeFile":
                        noted.Add("a compose file, which is not checked");
                        break;
                }
            }
        }

        return new Verdict(refused.Distinct().ToList(), noted.Distinct().ToList());
    }

    /// <summary>The message a refused job ends with.</summary>
    public static string Explain(IEnumerable<string> refused) =>
        "This project's devcontainer.json asks for access to the runner's own machine, so the job was not started: "
        + string.Join("; ", refused) + ". Remove it from .devcontainer/devcontainer.json and run the job again.";

    private static void CheckRunArgs(List<string> raw, List<string> refused, List<string> noted)
    {
        var args = raw.Select(Expand).ToList();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i].Trim();

            // -v, alone or behind other one-letter switches, with its value attached or next.
            if (ShortVolume().Match(arg) is { Success: true } shortVolume)
            {
                CheckVolume(shortVolume.Groups[1].Value is { Length: > 0 } attached ? attached : Next(), refused, noted);
                continue;
            }
            if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;

            var equals = arg.IndexOf('=');
            var name = equals < 0 ? arg[2..] : arg[2..equals];
            var inline = equals < 0 ? null : arg[(equals + 1)..];
            switch (name)
            {
                case "privileged":
                    if (inline is null || !FalseWord().IsMatch(inline)) refused.Add("a privileged container (--privileged)");
                    break;
                case "volume":
                    CheckVolume(inline ?? Next(), refused, noted);
                    break;
                case "volumes-from":
                    refused.Add("another container's files (--volumes-from)");
                    break;
                case "mount":
                    CheckMount(MountFields(inline ?? Next()), refused, noted);
                    break;
                case "cap-add":
                    CheckCapability(inline ?? Next(), noted);
                    break;
                case "security-opt":
                    CheckSecurityOption(inline ?? Next(), noted);
                    break;
                case "device":
                    noted.Add($"a device of the host ({inline ?? Next()})");
                    break;
                default:
                    if (HostNamespaces.Contains(name)
                        && (inline ?? Next()).Trim().Equals("host", StringComparison.OrdinalIgnoreCase))
                        refused.Add($"the host's {(name == "net" ? "network" : name)} (--{name}=host)");
                    break;
            }

            string Next() => i + 1 < args.Count ? args[++i] : "";
        }
    }

    /// <summary>The short form, source:target[:options]. A source without a slash is a volume's name.</summary>
    private static void CheckVolume(string volume, List<string> refused, List<string> noted)
    {
        var source = volume.Split(':')[0];
        if (volume.Contains(':') && (source.IndexOfAny(['/', '\\', '$', '<']) >= 0 || source.StartsWith('.') || source.StartsWith('~')))
            CheckHostPath(source, refused, noted);
    }

    private static void CheckMount(Dictionary<string, List<string>> mount, List<string> refused, List<string> noted)
    {
        string? One(params string[] names) => names.SelectMany(n => mount.GetValueOrDefault(n) ?? []).LastOrDefault();

        if (string.Equals(One("type"), "bind", StringComparison.OrdinalIgnoreCase))
        {
            CheckHostPath(One("source", "src") ?? "", refused, noted);
            return;
        }

        // A volume can itself be a window to a folder on the host.
        foreach (var option in mount.GetValueOrDefault("volume-opt") ?? [])
        {
            if (option.StartsWith("device=/", StringComparison.OrdinalIgnoreCase))
                CheckHostPath(option["device=".Length..], refused, noted);
        }
        if (IsDockerSocket(One("source", "src") ?? "")) refused.Add("docker's socket on the host");
    }

    private static void CheckHostPath(string source, List<string> refused, List<string> noted)
    {
        source = source.Trim();
        if (IsDockerSocket(source))
            refused.Add("docker's socket on the host");
        else if (source.Split('/', '\\').Contains(".."))
            refused.Add($"a folder on the host outside the workspace ({source})");
        else if (source == Workspace || source.StartsWith(Workspace + "/", StringComparison.Ordinal))
            return;
        else if (source.TrimEnd('/').Length > Home.Length && source.StartsWith(Home + "/", StringComparison.Ordinal))
            noted.Add($"a file from the runner's home folder ({source})");
        else
            refused.Add($"a folder on the host outside the workspace ({source})");
    }

    private static bool IsDockerSocket(string source) => source.Contains("docker.sock", StringComparison.OrdinalIgnoreCase);

    private static void CheckCapability(string capability, List<string> noted)
    {
        capability = capability.Trim();
        if (capability.StartsWith("CAP_", StringComparison.OrdinalIgnoreCase)) capability = capability[4..];
        if (!OrdinaryCapabilities.Contains(capability)) noted.Add($"the extra capability {capability}");
    }

    private static void CheckSecurityOption(string option, List<string> noted)
    {
        if (option.Contains("unconfined", StringComparison.OrdinalIgnoreCase) || option.Contains("disable", StringComparison.OrdinalIgnoreCase))
            noted.Add($"a switched-off protection ({option})");
    }

    private static Dictionary<string, List<string>> MountFields(JsonElement mount)
    {
        if (mount.ValueKind == JsonValueKind.String) return MountFields(Expand(mount.GetString()!));
        var fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (mount.ValueKind != JsonValueKind.Object) return fields;
        foreach (var field in mount.EnumerateObject().Where(f => f.Value.ValueKind == JsonValueKind.String))
            fields[field.Name] = [Expand(field.Value.GetString()!)];
        return fields;
    }

    /// <summary>The long form, key=value pairs with commas between. A key can be there more than once.</summary>
    private static Dictionary<string, List<string>> MountFields(string mount)
    {
        var fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in mount.Replace("\"", "").Split(','))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0) continue;
            var key = part[..equals].Trim();
            if (!fields.TryGetValue(key, out var values)) fields[key] = values = [];
            values.Add(part[(equals + 1)..].Trim());
        }
        return fields;
    }

    private static List<string> Strings(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList()
        : [];

    /// <summary>
    /// Fills in the variables of the devcontainer format far enough to judge a path. A host variable
    /// other than the home folder counts as unset, so its default is what is judged.
    /// </summary>
    private static string Expand(string text) => Variable().Replace(text, match =>
    {
        var parts = match.Groups[1].Value.Split(':', 3);
        return parts[0] switch
        {
            "localWorkspaceFolder" => Workspace,
            "localEnv" or "env" when parts.ElementAtOrDefault(1) == "HOME" => Home,
            "localEnv" or "env" => parts.ElementAtOrDefault(2) ?? "",
            _ => match.Value,
        };
    });

    [GeneratedRegex(@"\$\{(.*?)\}")]
    private static partial Regex Variable();

    [GeneratedRegex(@"^-[ditP]*v=?(.*)$", RegexOptions.Singleline)]
    private static partial Regex ShortVolume();

    [GeneratedRegex(@"^\s*(false|f|0)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex FalseWord();

    [GeneratedRegex(@"docker-(outside-of|from)-docker", RegexOptions.IgnoreCase)]
    private static partial Regex HostDockerFeature();

    [GeneratedRegex(@"docker\.sock|--privileged|""privileged""\s*:\s*true|docker-(outside-of|from)-docker", RegexOptions.IgnoreCase)]
    private static partial Regex MentionsTheHost();
}

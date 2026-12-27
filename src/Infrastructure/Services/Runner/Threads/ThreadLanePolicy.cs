using System.Text.Json;
using System.Text.Json.Serialization;

namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>A folder threads may work in. Only the key and the label ever leave the machine.</summary>
public sealed class ThreadLaneWorkspace
{
    public string Folder { get; set; } = "";
    public string? Label { get; set; }
}

/// <summary>
/// What this machine allows threads to do. The platform cannot change it: the file is only ever
/// read here, and a file that is missing, unreadable or has an unknown setting refuses everything,
/// so that a misspelt <c>"remote": false</c> cannot leave the machine open.
/// </summary>
public sealed class ThreadLanePolicy
{
    public const int DefaultAwakeLimit = 4;

    /// <summary>false refuses all remote input at once.</summary>
    public bool Remote { get; set; } = true;

    /// <summary>Platform address. <c>--server</c> wins. Never defaulted: guessing production here
    /// would register the machine somewhere nobody asked for.</summary>
    public string? Server { get; set; }

    /// <summary>Name shown for this machine on the platform. Defaults to the host name.</summary>
    public string? Name { get; set; }

    /// <summary>Path to the vibecast binary. <c>--vibecast-binary</c> wins.</summary>
    public string? Vibecast { get; set; }

    /// <summary>Allowed <c>owner/project</c> pairs.</summary>
    public List<string> Projects { get; set; } = new();

    /// <summary>User ids on the platform whose threads may run here. Everybody else is refused, also
    /// when the list is empty: an agent can do what the user who runs the lane can do.</summary>
    public List<string> People { get; set; } = new();

    /// <summary>Workspace key to folder.</summary>
    public Dictionary<string, ThreadLaneWorkspace> Workspaces { get; set; } = new();

    /// <summary>Allowed agent kinds.</summary>
    public List<string> Agents { get; set; } = new();

    /// <summary>Most awake threads at once, across all projects.</summary>
    public int AwakeLimit { get; set; } = DefaultAwakeLimit;

    /// <summary>Reserved for the workers; the lane itself only passes on where the file is.</summary>
    public bool Shell { get; set; }

    /// <summary>Set by an ordinary runner, never by a file: the platform has already decided who may
    /// start a thread in the runner's own project.</summary>
    internal bool AnyPerson { get; init; }

    /// <summary>The folders are inside a container, so they cannot be looked for here.</summary>
    internal bool FoldersElsewhere { get; init; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Reads the policy, or says why nothing is allowed.</summary>
    public static ThreadLanePolicy? Load(string path, out string? refusal)
    {
        try
        {
            var policy = JsonSerializer.Deserialize<ThreadLanePolicy>(File.ReadAllText(path), JsonOptions);
            refusal = policy is null ? "the policy file is empty" : policy.Validate();
            return refusal is null ? policy : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            refusal = $"the policy file cannot be used: {ex.Message}";
            return null;
        }
    }

    private string? Validate()
    {
        if (Projects is null || People is null || Workspaces is null || Agents is null)
            return "projects, people, workspaces and agents must not be null";
        if (People.Any(string.IsNullOrWhiteSpace))
            return "people must not hold an empty id";
        if (AwakeLimit < 0)
            return "awakeLimit must not be negative";
        foreach (var project in Projects)
        {
            var parts = (project ?? "").Split('/');
            if (parts.Length != 2 || parts.Any(p => !ThreadLaneNames.IsSlug(p)))
                return $"'{project}' is not in owner/project format";
        }
        foreach (var (key, workspace) in Workspaces)
        {
            if (!ThreadLaneNames.IsSlug(key))
                return $"workspace key '{key}' may only hold letters, digits, '.', '_' and '-', must start with a letter or digit, and be at most 64 long";
            if (string.IsNullOrWhiteSpace(workspace?.Folder) || !Path.IsPathFullyQualified(workspace.Folder))
                return $"workspace '{key}' needs an absolute folder";
        }
        return Agents.FirstOrDefault(a => !ThreadLaneNames.IsSlug(a)) is { } bad ? $"'{bad}' is not an agent kind" : null;
    }

    public bool AllowsProject(string owner, string project) =>
        Projects.Contains($"{owner}/{project}", StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when this person's threads may run here, otherwise the reason.</summary>
    public string? RefusePerson(string? id)
    {
        if (AnyPerson && ThreadLaneNames.IsSlug(id)) return null;
        if (id is not null && People.Contains(id, StringComparer.Ordinal)) return null;
        return ThreadLaneNames.IsSlug(id)
            ? $"the thread belongs to user '{id}', who is not under \"people\" in the policy file"
            : "the platform did not say whose thread it is";
    }

    public bool AllowsAgent(string kind) => Agents.Contains(kind, StringComparer.Ordinal);

    /// <summary>Null when a thread may run in the workspace now, otherwise the reason.</summary>
    public string? RefuseWorkspace(string? key)
    {
        if (string.IsNullOrEmpty(key) || !Workspaces.TryGetValue(key, out var workspace))
            return $"workspace '{key}' is not allowed on this machine";
        return FoldersElsewhere || Directory.Exists(workspace.Folder) ? null : $"the folder for workspace '{key}' does not exist";
    }
}

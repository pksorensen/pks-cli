namespace PKS.Infrastructure.Services.Models;

public class AgenticsRunnerRegistration
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Token { get; set; } = "";
    public string Owner { get; set; } = "";
    public string Project { get; set; } = "";
    private string _server = "";

    /// <summary>
    /// The platform's base URL. Normally stored with its scheme (registration writes it that way),
    /// but a pre-seeded <c>agentics-runners.json</c> — e.g. one written by an embedded ALP
    /// controller — may hold a bare <c>host[:port]</c>. A bare value gets the same scheme rule
    /// <c>--server</c> has always used (localhost/127.0.0.1 → http, everything else → https), so
    /// every <c>new Uri(Server)</c> and <c>{ApiBase}/api/…</c> keeps working. A value that already
    /// carries a scheme is kept exactly as written.
    /// </summary>
    public string Server
    {
        get => _server;
        set => _server = PKS.Infrastructure.Services.Runner.RunnerRegistrar.EnsureScheme(value);
    }

    /// <summary>
    /// Where this runner reaches the platform's API from the machine it runs on, when that differs
    /// from <see cref="Server"/> — on a self-hosted box, the loopback port of the platform next to
    /// it. The runner's own calls (poll, PATCH, deliveries, Chat Channel, telemetry) go here and
    /// never out over the internet; everything handed to a job or to vibecast keeps
    /// <see cref="Server"/>, the address the rest of the world knows the platform by.
    /// </summary>
    public string? InternalServer
    {
        get => _internalServer;
        set => _internalServer = string.IsNullOrWhiteSpace(value)
            ? value
            : PKS.Infrastructure.Services.Runner.RunnerRegistrar.EnsureScheme(value);
    }
    private string? _internalServer;

    /// <summary>The base URL for the runner's own API calls: <see cref="InternalServer"/> when set.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ApiBase => string.IsNullOrWhiteSpace(InternalServer) ? Server : InternalServer.TrimEnd('/');

    public string? GitUrl { get; set; }
    public DateTime RegisteredAt { get; set; }

    /// <summary>
    /// Set when a sponsor's host runner (<c>runner run --sponsor</c>) created this registration for
    /// one of the owners it serves. Jobs then use the sponsor's Claude credentials volume
    /// (<c>pks-claude-{sponsor}</c>) instead of a per-project one that a new customer's project
    /// would have empty. Null for every other registration.
    /// </summary>
    public string? Sponsor { get; set; }

    /// <summary>
    /// How threads reach a project on GitHub, see <see cref="Runner.ThreadGitHubAccess"/>. Null until
    /// somebody has chosen. Only <c>SetThreadGitHubAccessAsync</c> changes a saved one.
    /// </summary>
    public string? ThreadGitHubAccess { get; set; }

    /// <summary>
    /// Operator-configured capability/chat-model/label overrides for this registration, set by
    /// <c>agentics runner start</c>'s interactive first-run configuration (or <c>--configure</c>).
    /// Null means "never configured" -- every field defaults to auto/probe-decides behavior, and
    /// (thanks to AgenticsRunnerConfigurationService's WhenWritingNull serialization) a null
    /// profile is simply absent from the persisted JSON, so old <c>agentics-runners.json</c> files
    /// round-trip unchanged. See docs/remote-runner-targets-plan.md Phase 3.
    /// </summary>
    public RunnerProfile? Profile { get; set; }
}

/// <summary>
/// Operator overrides persisted alongside an <see cref="AgenticsRunnerRegistration"/>. Every field
/// is independently nullable: null always means "auto" (probe/factory decides at poll time), an
/// explicit (possibly empty) list means the operator has reviewed and narrowed it. Setting a field
/// here can only narrow what would otherwise be advertised/exposed -- it can never force-advertise
/// a capability or model this runner cannot actually serve, since the live probe/resolution is
/// re-checked every poll and intersected with these values.
/// </summary>
public sealed class RunnerProfile
{
    /// <summary>Capability strings to advertise (e.g. "alp_operator", "chat-llm:v1"). Null = auto
    /// (whatever the capability probe finds available). Explicit list = operator override,
    /// intersected against live probe results every poll -- never a way to force-enable something
    /// unavailable.</summary>
    public List<string>? Capabilities { get; set; }

    /// <summary>Chat model ids this runner is allowed to expose/serve for chat-llm:v1 Jobs. Null =
    /// expose everything AgentChatProviderFactory.ListAvailableModelsAsync() (CanResolveAsync-filtered)
    /// currently accepts. Explicit list = allowlist, enforced on both the chat.models.request listing
    /// and the chat.completion.request resolution path (not just a display preference).</summary>
    public List<string>? ChatModels { get; set; }

    /// <summary>Free-form job-targeting labels sent at registration (distinct from ALP capability
    /// strings -- matched by overlap against a job's own `labels`, see agentics-store.ts
    /// findQueuedJobs). Null = use the runner's computed default labels.</summary>
    public List<string>? Labels { get; set; }

    /// <summary>Default chat-llm:v1 model id when a chat.completion.request doesn't specify one and
    /// no --chat-llm-model flag/env override is set.</summary>
    public string? DefaultChatModel { get; set; }

    /// <summary>Set when this project's work was handed off to run on a registered SSH target
    /// instead of locally (Phase 4). Unused by Phase 3.</summary>
    public string? SshTargetLabel { get; set; }

    /// <summary>UTC timestamp of the last time this profile was set via the interactive configure
    /// flow (first run or --configure).</summary>
    public DateTime? ConfiguredAt { get; set; }
}

public class AgenticsRunnerConfiguration
{
    public List<AgenticsRunnerRegistration> Registrations { get; set; } = new();
    public DateTime? LastModified { get; set; }
}

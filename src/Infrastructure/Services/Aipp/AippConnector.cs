using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Aipp;

public interface IAippConnector
{
    Task<IAippUpstream> ConnectAsync(string platform, bool forceLogin, AgentSetupCallbacks callbacks, CancellationToken ct = default);
}

/// <summary>
/// Signs in to a platform and finds the person's projects.
///
/// <para>
/// The Agent Setup Protocol first, for any host. A platform that does not publish it yet is used only
/// when pks carries a description of it, and today that is Home alone. When Home publishes
/// <c>/.well-known/agent-setup</c>, the first branch answers and <see cref="HomeUpstream"/> can go.
/// </para>
/// </summary>
public sealed class AippConnector(IAgentSetupClient setup, PlatformLoginStore logins, HomeUpstreamFactory home) : IAippConnector
{
    public async Task<IAippUpstream> ConnectAsync(
        string platform, bool forceLogin, AgentSetupCallbacks callbacks, CancellationToken ct = default)
    {
        var disco = await setup.DiscoverAsync(platform, ct);
        if (!disco.Ok)
        {
            if (HomeUpstreamFactory.Handles(disco.Origin))
                return await home.ConnectAsync(disco.Origin, forceLogin, callbacks, ct);

            throw new AippException(disco.Error ?? $"{platform} cannot be used.");
        }

        // The protocol names the tool a profile is for, and there is no name for "any OpenAI client" yet.
        // A profile for Codex has what is needed: a model endpoint and the key to it.
        var result = await setup.ProfilesAsync(disco, "codex", forceLogin, callbacks, ct);
        if (!result.Ok) throw new AippException(result.Error ?? "Could not read your projects.");

        return new AspUpstream(setup, logins, result, callbacks);
    }
}

/// <summary>A platform that speaks the Agent Setup Protocol.</summary>
internal sealed class AspUpstream : IAippUpstream
{
    private readonly IAgentSetupClient _setup;
    private readonly PlatformLoginStore _logins;
    private readonly AgentSetupProfilesResult _signedIn;
    private readonly AgentSetupCallbacks _callbacks;
    private readonly Dictionary<string, AspProfile> _profiles;
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);

    public AspUpstream(IAgentSetupClient setup, PlatformLoginStore logins, AgentSetupProfilesResult signedIn, AgentSetupCallbacks callbacks)
    {
        (_setup, _logins, _signedIn, _callbacks) = (setup, logins, signedIn, callbacks);
        _profiles = signedIn.List!.Profiles
            .Where(p => p.Provider?.BaseUrl is not null && p.Credential is not null && AspCredentialPlan.For(p).Problem is null)
            .ToDictionary(p => p.Id, StringComparer.Ordinal);
        Projects = _profiles.Values.Select(p => new AippProject(
            p.Id, p.DisplayName ?? p.Id, p.Group, p.Provider!.BaseUrl!.TrimEnd('/'), p.Provider.Auth?.Header,
            p.Model?.Allow ?? (p.Model?.Default is { } only ? [only] : []),
            p.Model?.Default)).ToList();
    }

    public string Origin => _signedIn.ProfilesOrigin!;
    public IReadOnlyList<AippProject> Projects { get; }

    public async Task<SecretValue> KeyAsync(AippProject project, CancellationToken ct = default)
    {
        // The first time, one from an earlier run will do. Asked again, that one was refused.
        if (_used.Add(project.Id))
        {
            if (_logins.FindCredential(Origin, project.Id, DateTimeOffset.UtcNow) is { } kept) return kept.Value;
        }
        else
        {
            _logins.DeleteCredential(Origin, project.Id);
        }

        var answer = await _setup.CredentialAsync(_signedIn, _profiles[project.Id], _callbacks, ct);

        return answer.Status == AspCredentialStatus.Ready
            ? answer.Value
            : throw new AippException(answer.Error ?? $"{Origin} gave no key for {project.DisplayName}.");
    }
}

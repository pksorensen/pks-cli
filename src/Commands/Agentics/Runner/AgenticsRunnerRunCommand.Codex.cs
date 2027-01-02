using System.Text.Json;
using PKS.Infrastructure.Services.Agent.Codex;
using PKS.Infrastructure.Services.AgenticsProxy;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Providers;
using PKS.Infrastructure.Services.Runner.Threads;

namespace PKS.Commands.Agentics.Runner;

/// <summary>How a job with codex as its agent reaches a model, and what the runner says about that.</summary>
public partial class AgenticsRunnerRunCommand
{
    private const string OpenAiKeyVariable = "OPENAI_API_KEY";
    private const string CodexBaseUrlVariable = "VIBECAST_CODEX_BASE_URL";

    /// <summary>Test seam: a developer's own variables must not decide what a test sees.</summary>
    internal Func<string, string?> ReadCodexVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>A key for OpenAI, or an address, that was given to this runner goes before its Foundry login.</summary>
    private async Task<bool> HasOwnOpenAiKeyAsync() =>
        !string.IsNullOrEmpty(ReadCodexVariable(OpenAiKeyVariable))
        || (_providerKeys is not null && (await _providerKeys.GetKeyAsync(ApiKeyProvider.OpenAI)).HasValue);

    /// <summary>The Foundry host codex's requests go to, or null when it does not use the runner's Foundry login.</summary>
    private async Task<string?> FindCodexFoundryHostAsync(AgenticsProxyOptions options) =>
        string.IsNullOrEmpty(ReadCodexVariable(CodexBaseUrlVariable)) && !await HasOwnOpenAiKeyAsync()
            ? FoundryResponsesHost(options)
            : null;

    private async Task<IReadOnlyList<string>> ListCodexFoundryModelsAsync() =>
        await _foundryAuthService.GetStoredCredentialsAsync() is { } login
            ? CodexCliConfig.FoundryModels(login.DefaultModel, login.EnabledModels)
            : [];

    /// <summary>
    /// Whether a thread can use codex here, by the rules a job with codex is started by. The program is
    /// not looked for: a job that needs it installs it. The models are the ones chosen for the Foundry
    /// login; with a key of its own the runner does not know which there are.
    /// </summary>
    internal async Task<HostAgent> ProbeCodexAsync(CancellationToken ct)
    {
        static HostAgent NotReady(string reason) => new("codex", null, false, reason);
        try
        {
            if (await HasOwnOpenAiKeyAsync()) return new HostAgent("codex", null, true, null);
            if (await FindCodexFoundryHostAsync(await BuildAgenticsProxyOptionsAsync("probe", ct)) is null)
                return NotReady("This runner has no Foundry login for codex");
            var models = await ListCodexFoundryModelsAsync();
            return models.Count == 0
                ? NotReady("No model for codex is chosen for this runner's Foundry login")
                : new HostAgent("codex", null, true, null, JsonSerializer.SerializeToElement(
                    models.Select(id => new { id, label = id, efforts = CodexCliConfig.CommonEfforts })));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The other agents are still worth reporting.
            return NotReady("The runner could not read its Foundry login");
        }
    }
}

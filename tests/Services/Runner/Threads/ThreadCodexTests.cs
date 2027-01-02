using FluentAssertions;
using Moq;
using PKS.CLI.Tests.Infrastructure;
using PKS.CLI.Tests.Security;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Agent;
using PKS.Infrastructure.Services.Agent.Codex;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Providers;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Security;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>What a runner says about codex, and the model a job with codex starts with.</summary>
[Trait("Category", "Core")]
public sealed class ThreadCodexTests : TestBase
{
    private readonly Mock<IAzureFoundryAuthService> _foundry = new();
    private readonly Mock<IProviderApiKeyService> _keys = new();
    private readonly Dictionary<string, string> _variables = [];

    private void SignIn(string defaultModel, params string[] enabled)
    {
        _foundry.Setup(x => x.IsAuthenticatedAsync()).ReturnsAsync(true);
        _foundry.Setup(x => x.GetStoredCredentialsAsync()).ReturnsAsync(new FoundryStoredCredentials
        {
            SelectedResourceName = "example",
            DefaultModel = defaultModel,
            EnabledModels = [.. enabled],
        });
    }

    private Task<PKS.Infrastructure.Services.Runner.Threads.HostAgent> ProbeAsync() => new AgenticsRunnerRunCommand(
        Mock.Of<IAgenticsRunnerConfigurationService>(), Mock.Of<IDevcontainerSpawnerService>(), Mock.Of<IHttpClientFactory>(),
        Mock.Of<IGitHubAuthenticationService>(), _foundry.Object, new AzureFoundryAuthConfig(),
        new AgentChatProviderFactory(Mock.Of<IConfigurationService>(), new HttpClient(), FakeSecretResolver.Empty, _foundry.Object),
        new TestConsole(), Mock.Of<IRunnerExecutionCapabilityProbe>(), providerKeys: _keys.Object)
    {
        ReadCodexVariable = name => _variables.GetValueOrDefault(name),
    }.ProbeCodexAsync(CancellationToken.None);

    [Fact]
    public async Task WithAFoundryLogin_CodexIsReady_WithTheModelsChosenForIt()
    {
        SignIn("gpt-6.3-sol", "claude-opus", "gpt-image-2", "gpt-6.3-sol", "gpt-6.3-astra");

        var codex = await ProbeAsync();

        codex.Ready.Should().BeTrue();
        codex.Models!.Value.EnumerateArray().Select(m => m.GetProperty("id").GetString()).Should().Equal("gpt-6.3-sol", "gpt-6.3-astra");
        codex.Models.Value[0].GetProperty("efforts").EnumerateArray().Select(e => e.GetString()).Should().Equal("low", "medium", "high");
    }

    [Fact]
    public async Task WithoutALogin_CodexIsNotReady_AndSaysWhy()
    {
        var codex = await ProbeAsync();

        codex.Ready.Should().BeFalse();
        codex.Reason.Should().Contain("no Foundry login");
    }

    [Fact]
    public async Task WithoutAModelItCanRunOn_CodexIsNotReady()
    {
        SignIn("claude-opus", "gpt-image-2", "gpt-4o-transcribe");

        var codex = await ProbeAsync();

        codex.Ready.Should().BeFalse();
        codex.Reason.Should().Contain("No model");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithAKeyOfItsOwn_CodexIsReady_AndTheModelsAreNotKnown(bool stored)
    {
        SignIn("gpt-6.3-sol");
        if (stored) _keys.Setup(x => x.GetKeyAsync(ApiKeyProvider.OpenAI)).ReturnsAsync(SecretValue.From("example-key"));
        else _variables["OPENAI_API_KEY"] = "example-key";

        var codex = await ProbeAsync();

        codex.Ready.Should().BeTrue();
        codex.Models.Should().BeNull("a job uses that key and not the Foundry login");
    }

    [Fact]
    public async Task AnAddressWithoutAKey_IsNotEnough()
    {
        SignIn("gpt-6.3-sol");
        _variables["VIBECAST_CODEX_BASE_URL"] = "https://models.example.test/v1";

        (await ProbeAsync()).Ready.Should().BeFalse();
    }

    [Fact]
    public async Task ALoginThatCannotBeRead_IsReportedInPlainWords()
    {
        _foundry.Setup(x => x.IsAuthenticatedAsync()).ThrowsAsync(new IOException("/some/path"));

        var codex = await ProbeAsync();

        codex.Ready.Should().BeFalse();
        codex.Reason.Should().Contain("could not read").And.NotContain("/some/path");
    }

    [Theory]
    [InlineData("gpt-6.3-astra", null, "gpt-6.3-astra")]
    [InlineData("a-name-of-their-own", "opus", "a-name-of-their-own")]
    [InlineData(null, null, "gpt-6.3-sol")]
    [InlineData(" ", "sonnet", "gpt-6.3-sol")]
    [InlineData("claude-opus-5-6", null, "gpt-6.3-sol")]
    [InlineData(null, "gpt-6.3-astra", "gpt-6.3-astra")]
    public void AJobWithoutAModelForCodex_GetsTheFirstOneOfTheLogin(string? model, string? tier, string expected) =>
        CodexCliConfig.ModelFor(model, tier, ["gpt-6.3-sol", "gpt-6.3-astra"]).Should().Be(expected);

    [Fact]
    public void WithNothingToChooseFrom_NoModelIsNamed() => CodexCliConfig.ModelFor("opus", null, []).Should().BeNull();
}

using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Moq;
using PKS.CLI.Tests.Security;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Agent;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>The platform's token for one job: read from the claim, and kept out of sight on the way to the job.</summary>
[Trait("Category", "Core")]
public sealed class PlatformJobTokenTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pks-job-token-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("""{"runId":"r","jobToken":"rnt_job_1_a"}""", "rnt_job_1_a")]
    [InlineData("""{"runId":"r"}""", null)]
    [InlineData("""{"runId":"r","jobToken":null}""", null)]
    [InlineData("""{"runId":"r","jobToken":""}""", null)]
    [InlineData("""{"runId":"r","jobToken":true}""", null)]
    [InlineData("[]", null)]
    public void IsReadFromTheClaim(string claim, string? expected) =>
        PlatformJobToken.Read(JsonDocument.Parse(claim).RootElement).Should().Be(expected);

    [Fact]
    public void ThatThereIsNoneIsSaidOnce()
    {
        var console = new Spectre.Console.Testing.TestConsole();
        var foundry = new Mock<IAzureFoundryAuthService>();
        var command = new AgenticsRunnerRunCommand(
            Mock.Of<PKS.Infrastructure.Services.Runner.IAgenticsRunnerConfigurationService>(), Mock.Of<IDevcontainerSpawnerService>(),
            Mock.Of<IHttpClientFactory>(), Mock.Of<IGitHubAuthenticationService>(), foundry.Object, new(),
            new AgentChatProviderFactory(Mock.Of<PKS.Infrastructure.IConfigurationService>(), new HttpClient(), FakeSecretResolver.Empty, foundry.Object),
            console, Mock.Of<IRunnerExecutionCapabilityProbe>());

        command.ReadPlatformToken(JsonDocument.Parse("""{"jobToken":"rnt_job_1_a"}""").RootElement).Should().Be("rnt_job_1_a");
        console.Output.Should().BeEmpty();

        for (var i = 0; i < 3; i++) command.ReadPlatformToken(JsonDocument.Parse("{}").RootElement).Should().BeNull();
        console.Output.Split("does not issue a token").Should().HaveCount(2);
    }

    [Fact]
    public async Task TheInProcessLaunchFileIsForItsOwnerOnly_LosesTheRunnersCredentials_AndRemovesItself()
    {
        if (OperatingSystem.IsWindows()) return;

        var file = Path.Combine(_folder, "launch.sh");
        await File.WriteAllTextAsync(file, "left over, and readable by all");
        await AgenticsRunnerRunCommand.WriteOwnerOnlyFileAsync(file, AgenticsRunnerRunCommand.BuildInProcessLaunchScript(
            $"cd {_folder} && AGENTICS_TOKEN='rnt_job_1_a' sh -c 'echo \"$AGENTICS_TOKEN|$AGENTICS_REGISTRATION_TOKEN|$KEPT\"' > \"out\" 2>&1"),
            CancellationToken.None);
        File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var start = new ProcessStartInfo("bash") { ArgumentList = { "-c", $"exec bash {AgenticsRunnerRunCommand.ShellSingleQuote(file)}" } };
        start.Environment["AGENTICS_REGISTRATION_TOKEN"] = "the runner's";
        start.Environment["KEPT"] = "kept";
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();

        process.ExitCode.Should().Be(0);
        (await File.ReadAllTextAsync(Path.Combine(_folder, "out"))).Trim().Should().Be("rnt_job_1_a||kept");
        File.Exists(file).Should().BeFalse();
    }
}

using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>
/// The command that puts the git credential helper into a job's devcontainer. Without it the
/// agent's push has nothing to ask once the clone script has reset origin to a clean URL.
/// </summary>
public class GitCredentialHelperInstallTests
{
    private const string JobToken = "eyJhbGciOiJIUzI1NiJ9.eyJqb2IiOiJqMSJ9.c2lnbmF0dXJl";

    private static IEnumerable<string> DecodedScripts(string command) =>
        Regex.Matches(command, @"echo ([A-Za-z0-9+/=]+) \| base64 -d")
            .Select(m => Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value)));

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void WritesBothScriptsWithTheJobTokenBaked()
    {
        var command = GitCredentialHelperScript.InstallCommandFor(JobToken, "node");

        command.Should().Contain($"> {GitCredentialHelperScript.AskpassPath}");
        command.Should().Contain($"> {GitCredentialHelperScript.HelperPath}");
        var scripts = DecodedScripts(command).ToList();
        scripts.Should().HaveCount(2);
        scripts.Should().Contain(GitCredentialHelperScript.AskpassFor(JobToken));
        scripts.Should().Contain(GitCredentialHelperScript.CredentialHelperFor(JobToken));
        // The token travels only inside the encoded scripts, never as plain argv.
        command.Should().NotContain(JobToken);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void RemovesStaleCopiesBeforeWritingAndHandsThemToTheAgent()
    {
        var command = GitCredentialHelperScript.InstallCommandFor(JobToken, "node");

        command.Should().StartWith($"rm -f {GitCredentialHelperScript.AskpassPath} {GitCredentialHelperScript.HelperPath} && ");
        command.Should().EndWith(
            $"chown node {GitCredentialHelperScript.AskpassPath} {GitCredentialHelperScript.HelperPath} && " +
            $"chmod 700 {GitCredentialHelperScript.AskpassPath} {GitCredentialHelperScript.HelperPath}");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    [InlineData(null)]
    [InlineData("")]
    public void WithNoKnownUserTheScriptsStayExecutableForAnyone(string? owner)
    {
        var command = GitCredentialHelperScript.InstallCommandFor(JobToken, owner);

        command.Should().NotContain("chown");
        command.Should().EndWith($"chmod 755 {GitCredentialHelperScript.AskpassPath} {GitCredentialHelperScript.HelperPath}");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    [InlineData("node; rm -rf /")]
    [InlineData("$(id)")]
    [InlineData("no de")]
    public void AUserNameThatIsNotANameIsRefused(string owner)
    {
        var act = () => GitCredentialHelperScript.InstallCommandFor(JobToken, owner);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ConfiguresTheHelperGloballyWithRepositoryScope()
    {
        GitCredentialHelperScript.ConfigureCommand.Should().Be(
            $"git config --global --replace-all credential.helper {GitCredentialHelperScript.HelperPath} && " +
            "git config --global credential.useHttpPath true");
    }
}

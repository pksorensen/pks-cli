using System.Diagnostics;
using System.Runtime.Versioning;
using FluentAssertions;
using Moq;
using PKS.CLI.Tests.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Security;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>The small gh, run for real against a real credential socket. The gh behind it is a stand-in that says what it was given.</summary>
[Trait("Category", "Core")]
[SupportedOSPlatform("linux")]
public sealed class GhScriptTests : TestBase
{
    private const string Login = "ghu_the-runners-login";
    private readonly JobTokenService _tokens = new();
    private readonly Mock<IGitHubAuthenticationService> _github = new();
    private readonly string _folder;
    private readonly string _bin;
    private readonly string _images;
    private readonly string _repository;
    private int _keys;

    public GhScriptTests()
    {
        _folder = CreateTempDirectory();
        (_bin, _images, _repository) = (Path.Combine(_folder, "bin"), Path.Combine(_folder, "image"), Path.Combine(_folder, "code"));
        foreach (var folder in new[] { _bin, _images, _repository }) Directory.CreateDirectory(folder);
        _github.Setup(x => x.GetStoredTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(new GitHubStoredToken { AccessToken = SecretValue.From(Login), IsValid = true });
        Run("git", ["init", "-q"]);
        Origin("https://github.com/acme/line.git");
    }

    private (int Exit, string Output, string Error) Run(string file, string[] arguments, params (string, string)[] environment)
    {
        var start = new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _repository };
        foreach (var name in new[] { "GH_TOKEN", "GITHUB_TOKEN", "GH_HOST", "GH_REPO", "PKS_TOKEN" }) start.Environment.Remove(name);
        start.Environment["PATH"] = $"{_bin}:{_images}:/usr/bin:/bin";
        foreach (var (name, value) in environment) start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error.Result);
    }

    private (int Exit, string Output, string Error) Gh(params string[] arguments) => Run(Path.Combine(_bin, "gh"), arguments);

    private void Origin(string address)
    {
        Run("git", ["remote", "remove", "origin"]);
        Run("git", ["remote", "add", "origin", address]);
    }

    private static void RealGh(string folder, string signedIn = "exit 1")
    {
        var path = Path.Combine(folder, "gh");
        File.WriteAllText(path, $"#!/bin/sh\n# the real one\n[ \"$1 $2\" = 'auth token' ] && {{ {signedIn}; }}\necho \"key=$GH_TOKEN\"\nfor a in \"$@\"; do echo \"<$a>\"; done\nexit 7\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private void Install(GitCredentialServer server, string? jobToken, bool always = true)
    {
        var (exit, _, error) = Run("sh", ["-c", GhScript.InstallCommandFor(jobToken, Environment.UserName, always, server.SocketPath, _bin, Path.Combine(_folder, "aside"))]);
        exit.Should().Be(0, error);
    }

    private GitCredentialServer Server(bool app)
    {
        var tokens = new Mock<IGitHubAppTokenService>();
        // So short that the next command needs a new one.
        tokens.Setup(x => x.MakeTokenAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string owner, string repo, CancellationToken _) => new InstallationToken($"ghs_{owner}-{repo}.{++_keys}", DateTimeOffset.UtcNow.AddMinutes(1)));
        return new(_github.Object, Guid.NewGuid().ToString("n")[..8], tokenService: _tokens, appTokens: app ? tokens.Object : null) { RefuseGitHubWithoutJobToken = true };
    }

    private string Token(params string[] repositories) =>
        _tokens.CreateToken("acme", "line", "main", "", "", "job1", entitledRepos: repositories.Length == 0 ? ["acme/line"] : repositories);

    [Fact]
    public async Task WithAnApp_EveryCommandGetsAKeyForItsRepository_AndIsPassedOnAsItWasWritten()
    {
        await using var server = Server(app: true);
        await server.StartAsync();
        RealGh(_images);
        var token = Token();
        Install(server, token);

        var (exit, output, error) = Gh("pr", "create", "--title", "two  words and $HOME", "--body", "");
        exit.Should().Be(7);
        output.Should().Be("key=ghs_acme-line.1\n<pr>\n<create>\n<--title>\n<two  words and $HOME>\n<--body>\n<>\n");
        error.Should().BeEmpty();

        Gh("pr", "list").Output.Should().StartWith("key=ghs_acme-line.2\n", "the first one is about to run out");

        _tokens.End(token);
        var late = Gh("pr", "list");
        late.Output.Should().StartWith("key=\n");
        late.Error.Should().Contain("valid job token");
    }

    [Theory]
    [InlineData("-R", "acme/other")]
    [InlineData("-Racme/other")]
    [InlineData("--repo=https://github.com/acme/other")]
    [InlineData("--repo", "github.com/acme/other")]
    public async Task TheRepositoryItIsToldToUse_IsTheOneItAsksFor(params string[] option)
    {
        await using var server = Server(app: true);
        await server.StartAsync();
        RealGh(_images);

        Install(server, Token("acme/line", "acme/other"));
        Gh(["pr", "list", .. option]).Output.Should().StartWith("key=ghs_acme-other.1\n");

        Install(server, Token());
        var (_, output, error) = Gh(["pr", "list", .. option]);
        output.Should().StartWith("key=\n");
        error.Should().Contain("acme/other");
    }

    [Theory]
    [InlineData("https://x-access-token:old@github.com/acme/line.git", "key=ghs_acme-line.1\n")]
    [InlineData("git@github.com:acme/line.git", "key=ghs_acme-line.1\n")]
    public async Task TheRepositoryIsReadFromGit(string origin, string says)
    {
        await using var server = Server(app: true);
        await server.StartAsync();
        RealGh(_images);
        Origin(origin);
        Install(server, Token("acme/line", "acme/other"));

        Gh("pr", "list").Output.Should().StartWith(says);
    }

    [Fact]
    public async Task WithTheSharedLogin_GhNeverGetsIt_AndSaysWhyAndWhatToDo()
    {
        await using var server = Server(app: false);
        await server.StartAsync();
        RealGh(_images);
        Install(server, Token(), always: false);

        var (exit, output, error) = Gh("pr", "create");

        exit.Should().Be(7, "gh runs as it did before");
        output.Should().StartWith("key=\n");
        error.Should().Contain("git only").And.Contain("in the browser").And.Contain("--use own-app").And.NotContain(Login);
        _github.Verify(x => x.GetStoredTokenAsync(It.IsAny<string?>()), Times.Never);

        server.RegisterBoundJob("job1");
        Gh("pr", "create").Error.Should().Contain("hosted repository");
    }

    [Fact]
    public async Task AGhThatHasALogin_OrNeedsNone_IsLeftAlone()
    {
        await using var server = Server(app: true);
        await server.StartAsync();
        RealGh(_images);
        Install(server, Token());

        foreach (var arguments in new[] { ["--version"], ["auth", "status"], ["pr", "create", "--help"], Array.Empty<string>() })
            Gh(arguments).Output.Should().StartWith("key=\n");
        Run(Path.Combine(_bin, "gh"), ["pr", "list"], ("GH_TOKEN", "theirs")).Output.Should().StartWith("key=theirs\n");
        Run(Path.Combine(_bin, "gh"), ["pr", "list"], ("GH_HOST", "git.example.test")).Output.Should().StartWith("key=\n");
        RealGh(_images, signedIn: "exit 0");
        Gh("pr", "list").Output.Should().StartWith("key=\n");
        _keys.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGhThatIsInItsPlace_IsMovedAside_AndStaysThereWhenItIsPutInAgain(bool link)
    {
        await using var server = Server(app: true);
        await server.StartAsync();
        if (link)
        {
            var elsewhere = Directory.CreateDirectory(Path.Combine(_folder, "elsewhere")).FullName;
            RealGh(elsewhere);
            File.CreateSymbolicLink(Path.Combine(_bin, "gh"), "../elsewhere/gh");
        }
        else RealGh(_bin);

        for (var i = 1; i <= 3; i++)
        {
            Install(server, Token(), always: i != 2);
            Gh("pr", "list").Should().Be((7, $"key=ghs_acme-line.{i}\n<pr>\n<list>\n", ""));
        }
        File.GetUnixFileMode(Path.Combine(_bin, "gh")).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task WithoutARealGh_ItIsOnlyThereWhenItCanHelp()
    {
        await using var server = Server(app: true);
        await server.StartAsync();

        Install(server, Token(), always: false);
        // /usr/bin may have one on the machine the tests run on.
        if (!File.Exists("/usr/bin/gh")) File.Exists(Path.Combine(_bin, "gh")).Should().BeFalse();

        Install(server, Token(), always: true);
        if (!File.Exists("/usr/bin/gh")) Gh("pr", "list").Should().Be((127, "", "gh is not installed in this container.\n"));
        RealGh(_images);
        Gh("pr", "list").Output.Should().StartWith("key=ghs_acme-line.1\n");
    }
}

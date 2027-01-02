using FluentAssertions;
using Moq;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Security;
using Xunit;

namespace PKS.CLI.Tests.Services.Devcontainer;

/// <summary>What a repository is cloned with when the job's container is made.</summary>
[Trait("Category", "Core")]
public sealed class CloneAddressTests : IAsyncLifetime
{
    private readonly Mock<IGitHubAuthenticationService> _login = new();
    private readonly JobTokenService _tokens = new();
    private GitCredentialServer _server = null!;

    public async Task InitializeAsync()
    {
        _login.Setup(x => x.GetStoredTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(new GitHubStoredToken { AccessToken = SecretValue.From("ghu_login"), IsValid = true });
        _server = new(_login.Object, Guid.NewGuid().ToString("n")[..8], tokenService: _tokens) { RefuseGitHubWithoutJobToken = true };
        await _server.StartAsync();
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private Task<(string Address, bool Missing)> AddressAsync(string url, string? jobToken) =>
        DevcontainerSpawnerService.CloneAddressAsync(url, Path.GetDirectoryName(_server.SocketPath), jobToken);

    [Fact]
    public async Task GitHubWithoutACredential_GetsTheJobs()
    {
        const string Url = "https://github.com/acme/line.git";

        (await AddressAsync(Url, _tokens.CreateToken("acme", "line", "main", "", "", "job1")))
            .Should().Be(("https://x-access-token:ghu_login@github.com/acme/line.git", false));
        (await AddressAsync(Url, null)).Should().Be((Url, true));
    }

    [Theory]
    [InlineData("https://x-access-token:its-own@github.com/acme/line.git")]
    [InlineData("https://x-access-token:its-own@git.example.test/acme/line/repo.git")]
    [InlineData("https://git.example.test/acme/line/repo.git")]
    [InlineData("https://github.com.example.test/acme/line.git")]
    [InlineData("http://github.com/acme/line.git")]
    [InlineData("git@github.com:acme/line.git")]
    public async Task EveryOtherAddress_IsUsedAsItIs_AndNobodyIsAsked(string url)
    {
        (await AddressAsync(url, _tokens.CreateToken("acme", "line", "main", "", "", "job1"))).Should().Be((url, false));

        _login.Invocations.Should().BeEmpty();
    }
}

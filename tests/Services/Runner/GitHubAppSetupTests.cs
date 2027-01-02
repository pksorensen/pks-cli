using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PKS.CLI.Tests.Infrastructure;
using PKS.Commands.GitHub;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>Making a GitHub App that belongs to this machine, against a GitHub that is not there.</summary>
[Trait("Category", "Core")]
public sealed class GitHubAppSetupTests : TestBase
{
    private readonly FakeGitHub _github = new();
    private readonly TestConsole _console = new();

    public GitHubAppSetupTests()
    {
        _console.Profile.Width = 300;
        _console.Profile.Capabilities.Interactive = true;
    }

    private static string StateOf(GitHubAppCreation creation) => Regex.Match(PageOf(creation), "state=([A-Za-z0-9_-]+)").Groups[1].Value;

    private static string PageOf(GitHubAppCreation creation) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(creation.PortableAddress["data:text/html;base64,".Length..]));

    private static JsonElement ManifestOf(GitHubAppCreation creation) => JsonDocument.Parse(
        WebUtility.HtmlDecode(Regex.Match(PageOf(creation), "name=manifest value=\"([^\"]+)\"").Groups[1].Value)).RootElement;

    private static string Callback(GitHubAppCreation creation, string code = FakeGitHub.Code, string? state = null) =>
        $"{ManifestOf(creation).GetProperty("redirect_url").GetString()}?code={code}&state={state ?? StateOf(creation)}";

    // ── the form ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("acme", false, "https://github.com/settings/apps/new?state=")]
    [InlineData("an-organisation-with-a-very-long-name", true, "https://github.com/organizations/an-organisation-with-a-very-long-name/settings/apps/new?state=")]
    public void TheForm_AsksForAPrivateAppWithCodeAndPullRequestsOnly(string account, bool organization, string target)
    {
        using var creation = new GitHubAppCreation(account, organization);

        PageOf(creation).Should().Contain($"action=\"{target}");
        var manifest = ManifestOf(creation);
        manifest.GetProperty("name").GetString()!.Length.Should().BeLessThanOrEqualTo(34);
        manifest.GetProperty("public").GetBoolean().Should().BeFalse();
        manifest.TryGetProperty("hook_attributes", out _).Should().BeFalse();
        manifest.GetProperty("default_events").GetArrayLength().Should().Be(0);
        manifest.GetProperty("default_permissions").EnumerateObject().Select(p => $"{p.Name}:{p.Value}")
            .Should().BeEquivalentTo("contents:write", "pull_requests:write", "metadata:read");
        manifest.GetProperty("redirect_url").GetString().Should().StartWith("http://localhost:");
    }

    [Fact]
    public async Task OnThisMachine_OnlyTheAnswerWithTheRightStateCounts()
    {
        using var creation = new GitHubAppCreation("acme", false);
        using var browser = new HttpClient();

        using var page = await browser.GetAsync(creation.LocalAddress);
        (await page.Content.ReadAsStringAsync()).Should().Be(PageOf(creation));
        page.Headers.CacheControl!.NoStore.Should().BeTrue();
        page.Headers.GetValues("Referrer-Policy").Should().Equal("no-referrer");

        (await browser.GetAsync(Callback(creation, state: "somebody-elses"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await browser.GetAsync(Callback(creation, state: ""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await browser.GetAsync(new Uri(new Uri(creation.LocalAddress!), "/callback"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        creation.Code.IsCompleted.Should().BeFalse();

        (await browser.GetAsync(Callback(creation))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await creation.Code).Should().Be(FakeGitHub.Code);
    }

    [Fact]
    public void APastedAddress_CountsOnlyWhenItIsWholeAndFromThisSetup()
    {
        using var creation = new GitHubAppCreation("acme", false);

        creation.TryRead($"  \"{Callback(creation)}\" ", out var problem).Should().Be(FakeGitHub.Code);
        problem.Should().BeNull();

        foreach (var wrong in new[]
        {
            FakeGitHub.Code, "", Callback(creation, state: "another"), Callback(creation).Split("&state")[0], Callback(creation, code: "../../user"),
        })
        {
            creation.TryRead(wrong, out problem).Should().BeNull();
            problem.Should().NotBeNullOrEmpty().And.NotContain(FakeGitHub.Code);
        }
    }

    // ── the machine's Apps ──────────────────────────────────────────────────

    [Fact]
    public async Task AnApp_IsKeptEncrypted_AndOnlyHandsOutATokenForOneRepository()
    {
        var folder = CreateTempDirectory();
        var apps = await _github.WithAppAsync("Acme", folder);
        _github.Installed.Add("acme/line");

        (await apps.CheckAsync("acme", "line")).Problem.Should().BeNull();
        (await apps.GetInstallationTokenAsync("acme", "line")).Token.Should().StartWith("ghs_acme-line.");

        using var asked = JsonDocument.Parse(_github.Requests.Single(r => r.Path.EndsWith("/access_tokens")).Body);
        asked.RootElement.GetProperty("repositories").EnumerateArray().Select(r => r.GetString()).Should().Equal("line");
        asked.RootElement.GetProperty("permissions").EnumerateObject().Select(p => $"{p.Name}:{p.Value}").Should().BeEquivalentTo("contents:write", "pull_requests:write");
        foreach (var file in Directory.GetFiles(folder))
            File.ReadAllText(file).Should().NotContain("PRIVATE KEY").And.NotContain(FakeGitHub.KeyBody).And.NotContain("client-secret");
        // Another pks on the machine finds the same App.
        (await _github.Apps(folder).ListAsync()).Should().ContainSingle().Which.Slug.Should().Be("pks-app-100");
    }

    [Fact]
    public async Task EachAccountUsesItsOwnApp_AndANewOneIsUsedAtOnce()
    {
        var folder = CreateTempDirectory();
        var apps = await _github.WithAppAsync("acme", folder);
        _github.NextAppId = 200;
        _github.Owner = "havnen";
        await apps.CreateAsync("havnen", FakeGitHub.Code);
        _github.Installed.UnionWith(["acme/line", "havnen/app"]);

        async Task<string?> IssuerAsync(string owner, string repo)
        {
            await apps.GetInstallationTokenAsync(owner, repo);
            return _github.Requests[^1].Issuer;
        }
        (await IssuerAsync("acme", "line")).Should().Be("100");
        (await IssuerAsync("havnen", "app")).Should().Be("200");

        // Made by another process.
        _github.NextAppId = 300;
        await _github.WithAppAsync("acme", folder);
        (await IssuerAsync("acme", "line")).Should().Be("300");

        await apps.Invoking(a => a.GetInstallationTokenAsync("tangkraft", "x")).Should().ThrowAsync<InvalidOperationException>().WithMessage("*pks github app*");
    }

    [Fact]
    public async Task WhatIsWrongWithAnApp_IsSaidWithWhatToRun()
    {
        var apps = _github.Apps(CreateTempDirectory());
        (await apps.CheckAsync("acme", "line")).Problem.Should().Contain("no GitHub App for acme").And.Contain("pks github app acme/line");

        await apps.CreateAsync("acme", FakeGitHub.Code);
        (await apps.CheckAsync("acme", "line")).Should().Match<RepositoryAccess>(a => a.NotInstalled && a.Problem!.Contains("installations/new"));

        _github.Installed.Add("acme/line");
        _github.Refuse = HttpStatusCode.Unauthorized;
        (await apps.CheckAsync("acme", "line")).Should().Match<RepositoryAccess>(a => !a.NotInstalled && a.Problem!.Contains("--replace"));

        _github.Down = true;
        await apps.Invoking(a => a.CheckAsync("acme", "line")).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task AnAppOnAnotherAccount_IsNotSaved_AndNoErrorHoldsTheCode()
    {
        var apps = _github.Apps(CreateTempDirectory());
        _github.Owner = "somebody";

        (await apps.Invoking(a => a.CreateAsync("acme", FakeGitHub.Code)).Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*https://github.com/settings/apps/pks-app-100*");
        (await apps.ListAsync()).Should().BeEmpty();

        (await apps.Invoking(a => a.CreateAsync("acme", "another-code")).Should().ThrowAsync<InvalidOperationException>())
            .Which.ToString().Should().NotContain("another-code");
        _github.Down = true;
        (await apps.Invoking(a => a.CreateAsync("acme", "another-code")).Should().ThrowAsync<InvalidOperationException>())
            .Which.ToString().Should().NotContain("another-code");
    }

    [Theory]
    [InlineData("acme/line", "acme", "line")]
    [InlineData("https://github.com/acme/line.git", "acme", "line")]
    [InlineData("https://x:token@github.com/acme/my.site/", "acme", "my.site")]
    [InlineData("git@github.com:acme/line.git", "acme", "line")]
    [InlineData("https://git.example.test/acme/line", null, null)]
    [InlineData("acme", null, null)]
    [InlineData(null, null, null)]
    public void ARepository_IsReadFromWhatPeopleWrite(string? written, string? owner, string? repo) =>
        MachineGitHubApps.ParseRepository(written).Should().Be(owner is null ? null : (owner, repo!));

    // ── the guide ───────────────────────────────────────────────────────────

    /// <summary>A person who does what the guide says. Null presses Esc, and the end of the list waits.</summary>
    private GitHubAppGuide Guide(MachineGitHubApps apps, List<string> opened, Func<GitHubAppCreation, string?[]>? types = null, Action<GitHubAppCreation>? browser = null)
    {
        Queue<string?> lines = new();
        return new GitHubAppGuide(_console, apps)
        {
            CheckEvery = TimeSpan.FromMilliseconds(20),
            OpenBrowser = address =>
            {
                opened.Add(address);
                if (address.EndsWith("/installations/new") && types is null) _github.Installed.Add("acme/line");
            },
            Started = creation =>
            {
                foreach (var line in types?.Invoke(creation) ?? []) lines.Enqueue(line);
                browser?.Invoke(creation);
            },
            ReadLine = async ct =>
            {
                if (lines.TryDequeue(out var line)) return line;
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            },
        };
    }

    private void NothingSecretWasShown() =>
        _console.Output.Should().NotContain(FakeGitHub.Code).And.NotContain("PRIVATE KEY").And.NotContain("ghs_").And.NotContain("secret");

    [Fact]
    public async Task WithABrowserHere_TheAppIsMadeAndGivenTheRepository()
    {
        var apps = _github.Apps(CreateTempDirectory());
        var opened = new List<string>();
        using var browser = new HttpClient();
        var guide = Guide(apps, opened, browser: creation => _ = browser.GetAsync(Callback(creation)));

        (await guide.RunAsync("acme", "line", replace: false)).Should().BeTrue();

        opened.Should().HaveCount(2);
        opened[1].Should().Be("https://github.com/apps/pks-app-100/installations/new");
        _console.Output.Should().Contain("data:text/html;base64,").And.Contain("Ready.");
        NothingSecretWasShown();

        // The next project on the account only needs its repository.
        _github.Installed.Add("acme/other");
        (await guide.RunAsync("acme", "other", replace: false)).Should().BeTrue();
        opened.Should().HaveCount(2);
    }

    [Fact]
    public async Task WithABrowserElsewhere_TheAddressIsPasted_AndTheRestCanWait()
    {
        var apps = _github.Apps(CreateTempDirectory());
        var guide = Guide(apps, [], creation => ["what?", Callback(creation, state: "wrong"), Callback(creation), null]);

        (await guide.RunAsync("acme", "line", replace: false)).Should().BeFalse("Esc was pressed at the second step");

        _console.Output.Should().Contain("That is not the address").And.Contain("not from this setup").And.Contain("is made");
        NothingSecretWasShown();
        (await apps.FindAsync("acme")).Should().NotBeNull();

        _github.Installed.Add("acme/line");
        (await guide.RunAsync("acme", "line", replace: false)).Should().BeTrue();
        _github.Requests.Count(r => r.Path.EndsWith("/conversions")).Should().Be(1);
    }

    [Fact]
    public async Task Replacing_MakesANewAppAndUsesIt_AndANewOneIsGivenTimeToBeKnown()
    {
        var apps = await _github.WithAppAsync("acme", CreateTempDirectory());
        _github.NextAppId = 200;
        _github.Refuse = HttpStatusCode.Unauthorized;
        var opened = new List<string>();
        var guide = Guide(apps, opened, creation => [Callback(creation)]);

        var running = guide.RunAsync("acme", "line", replace: true);
        var asked = _github.RequestCount;
        while (_github.RequestCount < asked + 4) await Task.Delay(10);
        running.IsCompleted.Should().BeFalse("an App that was just made is not told to be replaced");
        _github.Installed.Add("acme/line");
        _github.Refuse = null;

        (await running.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        (await apps.FindAsync("acme"))!.Slug.Should().Be("pks-app-200");
        _github.LastIssuer.Should().Be("200");
        _console.Output.Should().Contain("pks-app-100 is not used any more").And.NotContain("Not done");
    }

    [Theory]
    [InlineData(null, false, 0, "https://github.com/apps/pks-app-100/installations/new")]
    [InlineData("acme/line", false, 1, "terminal")]
    [InlineData("https://git.example.test/acme/line", true, 1, "not a repository on GitHub")]
    public async Task TheCommand_ListsTheApps_AndSaysWhyItCannotGoOn(string? repository, bool interactive, int exit, string says)
    {
        var apps = await _github.WithAppAsync("acme", CreateTempDirectory());
        var asked = _github.RequestCount;
        _console.Profile.Capabilities.Interactive = interactive;

        (await new GitHubAppCommand(apps, Guide(apps, []), _console).ExecuteAsync(null!, new GitHubAppCommand.Settings { Repository = repository })).Should().Be(exit);

        _console.Output.Should().Contain(says);
        _github.RequestCount.Should().Be(asked);
        NothingSecretWasShown();
    }

    private AgenticsRunnerConfigurationService NewStore() =>
        new(NullLogger<AgenticsRunnerConfigurationService>.Instance, Path.Combine(CreateTempDirectory(), "agentics-runners.json"));

    [Theory]
    [InlineData(false, "shared")]
    [InlineData(true, "own-app")]
    public async Task TheChoice_IsSharedWhenNothingElseIsPicked_AndAnUnfinishedAppNeverBecomesTheLogin(bool own, string saved)
    {
        IAgenticsRunnerConfigurationService store = NewStore();
        var registration = new AgenticsRunnerRegistration { Id = "r1", Owner = "acme", Project = "p", Server = "https://agentics.test" };
        await store.AddRegistrationAsync(registration);
        if (own) _console.Input.PushKey(ConsoleKey.DownArrow);
        _console.Input.PushKey(ConsoleKey.Enter);

        await Guide(_github.Apps(CreateTempDirectory()), [], _ => [null]).ChooseAsync(store, registration, "https://github.com/acme/line");

        (await store.ListRegistrationsAsync())[0].ThreadGitHubAccess.Should().Be(saved);
        _console.Output.Contains("wait until the App is ready").Should().Be(own);
    }

    [Theory]
    [InlineData(false, "https://github.com/acme/line")]
    [InlineData(true, "https://git.example.test/acme/line")]
    [InlineData(true, null)]
    public async Task NothingIsAsked_WhenNobodyCanAnswer_OrTheCodeIsNotOnGitHub(bool interactive, string? gitUrl)
    {
        _console.Profile.Capabilities.Interactive = interactive;
        var registration = new AgenticsRunnerRegistration { Owner = "acme", Project = "p" };

        await Guide(_github.Apps(CreateTempDirectory()), []).ChooseAsync(NewStore(), registration, gitUrl);

        registration.ThreadGitHubAccess.Should().BeNull();
        _console.Output.Should().BeEmpty();
    }
}

using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Moq;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class RunnerInitPlanTests
{
    private static RunnerRepoCandidate Repo(string fullName, bool devcontainer = true)
    {
        var p = fullName.Split('/');
        return new RunnerRepoCandidate(p[0], p[1], IsAdmin: true, HasDevcontainer: devcontainer, IsPrivate: false, IsArchived: false);
    }

    private static RunnerRegistration Reg(string fullName, bool enabled = true, string labels = "devcontainer-runner")
    {
        var p = fullName.Split('/');
        return new RunnerRegistration { Owner = p[0], Repository = p[1], Enabled = enabled, Labels = labels };
    }

    [Fact]
    public void Selecting_an_unregistered_repo_adds_it()
    {
        var plan = RunnerInitPlan.Compute(new[] { Repo("o/a"), Repo("o/b") }, Array.Empty<RunnerRegistration>(), new[] { "o/a" });

        plan.ToAdd.Select(r => r.FullName).Should().Equal("o/a");
        plan.ToEnable.Should().BeEmpty();
        plan.ToDisable.Should().BeEmpty();
    }

    [Fact]
    public void Deselecting_a_registered_repo_disables_it_and_keeps_its_settings()
    {
        var reg = Reg("o/a", labels: "devcontainer-runner,gpu");
        var plan = RunnerInitPlan.Compute(new[] { Repo("o/a") }, new[] { reg }, Array.Empty<string>());

        plan.ToDisable.Should().ContainSingle().Which.Should().BeSameAs(reg);
        plan.ToAdd.Should().BeEmpty();
    }

    [Fact]
    public void Reselecting_a_disabled_registration_enables_it_instead_of_adding_a_duplicate()
    {
        var reg = Reg("o/a", enabled: false);
        var plan = RunnerInitPlan.Compute(new[] { Repo("o/a") }, new[] { reg }, new[] { "O/A" });

        plan.ToEnable.Should().ContainSingle().Which.Should().BeSameAs(reg);
        plan.ToAdd.Should().BeEmpty();
    }

    [Fact]
    public void A_registration_whose_repo_was_not_offered_is_left_alone()
    {
        var hidden = Reg("other/x");
        var plan = RunnerInitPlan.Compute(new[] { Repo("o/a") }, new[] { hidden }, Array.Empty<string>());

        plan.ToDisable.Should().BeEmpty();
        plan.Unchanged.Should().Contain(hidden);
        plan.HasChanges.Should().BeFalse();
    }

    [Fact]
    public void A_selected_name_that_was_not_offered_is_ignored()
    {
        var plan = RunnerInitPlan.Compute(new[] { Repo("o/a") }, Array.Empty<RunnerRegistration>(), new[] { "evil/z" });

        plan.HasChanges.Should().BeFalse();
    }

    [Fact]
    public void Keeping_the_current_selection_changes_nothing()
    {
        var plan = RunnerInitPlan.Compute(new[] { Repo("o/a"), Repo("o/b") }, new[] { Reg("o/a") }, new[] { "o/a" });

        plan.HasChanges.Should().BeFalse();
    }
}

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class RunnerRepoDiscoveryTests
{
    private static JsonNode Json(string s) => JsonNode.Parse(s)!;

    private static GitHubApiException Status(HttpStatusCode code) => new("x", code, (Exception?)null);

    private static string RepoJson(string fullName, bool admin = true, bool archived = false, bool isPrivate = true) =>
        $$$"""{"full_name":"{{{fullName}}}","private":{{{isPrivate.ToString().ToLower()}}},"archived":{{{archived.ToString().ToLower()}}},"permissions":{"admin":{{{admin.ToString().ToLower()}}},"push":true,"pull":true}}""";

    private static Mock<IGitHubApiClient> Api()
    {
        var api = new Mock<IGitHubApiClient>(MockBehavior.Strict);
        // Every contents probe 404s unless a test says otherwise.
        api.Setup(a => a.GetAsync<JsonNode>(It.Is<string>(s => s.Contains("/contents/")), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Status(HttpStatusCode.NotFound));
        return api;
    }

    private static void File(Mock<IGitHubApiClient> api, string endpoint) =>
        api.Setup(a => a.GetAsync<JsonNode>(endpoint, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json("""{"type":"file","name":"devcontainer.json"}"""));

    [Fact]
    public async Task Lists_installation_repos_and_marks_devcontainer_and_admin()
    {
        var api = Api();
        api.Setup(a => a.GetAsync<JsonNode>("user/installations?per_page=100", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json("""{"installations":[{"id":7}]}"""));
        api.Setup(a => a.GetAsync<JsonNode>("user/installations/7/repositories?per_page=100&page=1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json($$"""{"repositories":[{{RepoJson("o/with")}},{{RepoJson("o/root")}},{{RepoJson("o/none")}},{{RepoJson("o/notadmin", admin: false)}},{{RepoJson("o/old", archived: true)}}]}"""));
        File(api, "repos/o/with/contents/.devcontainer/devcontainer.json");
        File(api, "repos/o/root/contents/.devcontainer.json");

        var repos = await new RunnerRepoDiscovery(api.Object).DiscoverAsync();

        repos.Single(r => r.Name == "with").IsEligible.Should().BeTrue();
        repos.Single(r => r.Name == "root").IsEligible.Should().BeTrue();
        repos.Single(r => r.Name == "none").HasDevcontainer.Should().BeFalse();
        repos.Single(r => r.Name == "notadmin").IsEligible.Should().BeFalse();
        repos.Single(r => r.Name == "old").IsEligible.Should().BeFalse();

        // Non-admin and archived repos are never probed.
        api.Verify(a => a.GetAsync<JsonNode>(It.Is<string>(s => s.StartsWith("repos/o/notadmin")), It.IsAny<CancellationToken>()), Times.Never);
        api.Verify(a => a.GetAsync<JsonNode>(It.Is<string>(s => s.StartsWith("repos/o/old")), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Pages_through_installation_repositories()
    {
        var api = Api();
        api.Setup(a => a.GetAsync<JsonNode>("user/installations?per_page=100", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json("""{"installations":[{"id":7}]}"""));
        var page1 = string.Join(",", Enumerable.Range(0, 100).Select(i => RepoJson($"o/r{i}", admin: false)));
        api.Setup(a => a.GetAsync<JsonNode>("user/installations/7/repositories?per_page=100&page=1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json($$"""{"repositories":[{{page1}}]}"""));
        api.Setup(a => a.GetAsync<JsonNode>("user/installations/7/repositories?per_page=100&page=2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json($$"""{"repositories":[{{RepoJson("o/last", admin: false)}}]}"""));

        var repos = await new RunnerRepoDiscovery(api.Object).DiscoverAsync();

        repos.Should().HaveCount(101);
    }

    [Fact]
    public async Task A_token_without_installations_falls_back_to_user_repos()
    {
        var api = Api();
        api.Setup(a => a.GetAsync<JsonNode>("user/installations?per_page=100", It.IsAny<CancellationToken>()))
            .ThrowsAsync(Status(HttpStatusCode.Forbidden));
        api.Setup(a => a.GetAsync<JsonNode>(It.Is<string>(s => s.StartsWith("user/repos?")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json($"[{RepoJson("me/app")}]"));
        File(api, "repos/me/app/contents/.devcontainer/devcontainer.json");

        var repos = await new RunnerRepoDiscovery(api.Object).DiscoverAsync();

        repos.Should().ContainSingle().Which.IsEligible.Should().BeTrue();
    }

    [Fact]
    public async Task An_empty_repository_is_not_an_error()
    {
        var api = Api();
        api.Setup(a => a.GetAsync<JsonNode>("user/installations?per_page=100", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json("""{"installations":[{"id":1}]}"""));
        api.Setup(a => a.GetAsync<JsonNode>("user/installations/1/repositories?per_page=100&page=1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json($$"""{"repositories":[{{RepoJson("o/empty")}}]}"""));
        api.Setup(a => a.GetAsync<JsonNode>(It.Is<string>(s => s.StartsWith("repos/o/empty/contents/")), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Status(HttpStatusCode.Conflict));

        var repos = await new RunnerRepoDiscovery(api.Object).DiscoverAsync();

        repos.Single().HasDevcontainer.Should().BeFalse();
    }
}

using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PKS.Commands.Ai;
using PKS.Infrastructure;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Oidc;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Commands.Ai;

/// <summary>Process-wide state (stdout, PKS_AI_HOME, CODEX_HOME) is swapped, so nothing runs beside these.</summary>
[CollectionDefinition(nameof(AiConsoleCollection), DisableParallelization = true)]
public sealed class AiConsoleCollection;

/// <summary>
/// <c>pks ai</c> against an in-process fake platform. Sign-in itself needs a person at a terminal, so
/// the test seeds the cache the way a finished device flow leaves it (expired access token, valid
/// refresh token) and checks everything after that, including the silent refresh.
/// </summary>
[Collection(nameof(AiConsoleCollection))]
[Trait("Category", "Integration")]
[Trait("Speed", "Fast")]
public sealed class AiCommandsEndToEndTests : IAsyncLifetime
{
    private FakeAiPlatform _platform = null!;
    private string _home = null!;
    private string _codexHome = null!;
    private string? _oldHome, _oldCodex;

    public async Task InitializeAsync()
    {
        _platform = await FakeAiPlatform.StartAsync();
        var root = AiFixtures.TempDir("e2e");
        _home = Path.Combine(root, "pks-ai");
        _codexHome = Path.Combine(root, "codex");
        _oldHome = Environment.GetEnvironmentVariable("PKS_AI_HOME");
        _oldCodex = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("PKS_AI_HOME", _home);
        Environment.SetEnvironmentVariable("CODEX_HOME", _codexHome);

        var cache = new AiTokenCache(_home);
        cache.Update(_platform.Url, doc =>
        {
            doc["pinned"] = new JsonObject { ["issuer"] = _platform.Url + "/idp", ["audience"] = _platform.Url, ["clientId"] = "aip-cli" };
            doc["login"] = new JsonObject
            {
                ["subject"] = "0d6f1c2e-9b3a-4e71-8c55-2a1f0b7e4d93",
                ["username"] = "mikkel.lund@tangkraft.test",
                ["name"] = "Mikkel Lund",
                ["scope"] = "ai.develop",
                ["accessToken"] = "expired",
                ["accessTokenExpiresAt"] = "2026-01-01T00:00:00Z",
                ["refreshToken"] = "aipr_test",
                ["obtainedAt"] = "2026-01-01T00:00:00Z",
            };
            doc["keys"] = new JsonObject();
        });
        cache.SetCurrent(_platform.Url);
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("PKS_AI_HOME", _oldHome);
        Environment.SetEnvironmentVariable("CODEX_HOME", _oldCodex);
        await _platform.DisposeAsync();
    }

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAnsiConsole>(new TestConsole());
        services.AddHttpClient<IOidcDiscovery, OidcDiscovery>();
        services.AddHttpClient<IDeviceCodeLogin, DeviceCodeLogin>();
        var app = new CommandApp(new TypeRegistrar(services));
        app.Configure(config =>
        {
            config.PropagateExceptions();
            config.AddBranch("ai", ai =>
            {
                ai.AddCommand<AiLoginCommand>("login");
                ai.AddCommand<AiLogoutCommand>("logout");
                ai.AddCommand<AiWhoamiCommand>("whoami");
                ai.AddCommand<AiModelsCommand>("models");
                ai.AddCommand<AiUsageCommand>("usage");
                ai.AddBranch("project", p =>
                {
                    p.AddCommand<AiProjectCreateCommand>("create");
                    p.AddCommand<AiProjectListCommand>("list");
                    p.AddCommand<AiProjectShowCommand>("show");
                });
                ai.AddCommand<AiEnvCommand>("env");
                ai.AddBranch("codex", c =>
                {
                    c.AddCommand<AiCodexConfigCommand>("config");
                    c.AddCommand<AiCodexOpenCommand>("open");
                });
            });
        });

        var oldOut = Console.Out;
        var oldErr = Console.Error;
        var o = new StringWriter();
        var e = new StringWriter();
        Console.SetOut(o);
        Console.SetError(e);
        try
        {
            var code = app.Run(args);
            return (code, o.ToString(), e.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    [Fact]
    public void The_demo_path_after_sign_in()
    {
        // whoami refreshes the expired token silently
        var who = Run("ai", "whoami", "--json");
        who.Code.Should().Be(0, who.Err);
        JsonNode.Parse(who.Out)!["username"]!.GetValue<string>().Should().Be("mikkel.lund@tangkraft.test");
        _platform.Refreshes.Should().Be(1);

        // project create: project, app, grant, key — and the key never in --json
        var pc = Run("ai", "project", "create", "Home", "--json");
        pc.Code.Should().Be(0, pc.Err);
        pc.Out.TrimStart().Should().StartWith("{", pc.Out);
        var doc = JsonNode.Parse(pc.Out)!;
        doc["project"]!["id"]!.GetValue<string>().Should().Be("home");
        doc["app"]!.GetValue<string>().Should().Be("codex");
        doc["grant"]!["status"]!.GetValue<string>().Should().Be("active");
        doc["grant"]!["roles"]!["code"]!["model"]!.GetValue<string>().Should().Be("code-eu");
        doc["credential"]!["masked"]!.GetValue<string>().Should().StartWith("aip_");
        doc["credential"]!["key"].Should().BeNull();
        doc["created"]!.GetValue<bool>().Should().BeTrue();
        pc.Out.Should().NotContain("aip_fakeKeyNumber0001abcdWXYZ");

        // again: 409 reused, cached key reused (no second mint)
        var pc2 = Run("ai", "project", "create", "Home", "--json");
        pc2.Code.Should().Be(0, pc2.Err);
        JsonNode.Parse(pc2.Out)!["created"]!.GetValue<bool>().Should().BeFalse();
        _platform.Mints.Should().Be(1);

        // the cache holds the key under the contracted name, mode 0600
        var cache = new AiTokenCache(_home);
        var cached = cache.Read(_platform.Url)!;
        cached["keys"]!["home/codex/dev"]!["key"]!.GetValue<string>().Should().Be("aip_fakeKeyNumber0001abcdWXYZ");
        cached["defaults"]!["project"]!.GetValue<string>().Should().Be("home");
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(cache.PlatformPath(_platform.Url)).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        // env
        var env = Run("ai", "env", "--project", "home", "--app", "codex", "--json");
        env.Code.Should().Be(0, env.Err);
        var vars = JsonNode.Parse(env.Out)!;
        vars["AI_KEY"]!.GetValue<string>().Should().Be("aip_fakeKeyNumber0001abcdWXYZ");
        vars["AI_URI"]!.GetValue<string>().Should().Be(_platform.Url + "/openai/v1");
        vars["OPENAI_API_KEY"]!.GetValue<string>().Should().Be("aip_fakeKeyNumber0001abcdWXYZ");
        vars["AI_MODELS"]!.GetValue<string>().Should().Be("chat,code");

        var envSh = Run("ai", "env");
        envSh.Out.Should().Contain("export AI_KEY='aip_fakeKeyNumber0001abcdWXYZ'\n");

        // codex config: profile only by default, so the person's own Codex default is left alone
        Directory.CreateDirectory(_codexHome);
        File.WriteAllText(Path.Combine(_codexHome, "config.toml"), "model = \"gpt-5.5\"\nmodel_provider = \"openai\"\n\n[mcp_servers.mine]\nurl = \"http://localhost:9999/mcp\"\n");
        var cc = Run("ai", "codex", "config", "--project", "home");
        cc.Code.Should().Be(0, cc.Err);
        var toml = File.ReadAllText(Path.Combine(_codexHome, "config.toml"));
        toml.Should().StartWith("model = \"gpt-5.5\"\nmodel_provider = \"openai\"\n");
        toml.Should().NotContain("ignore_default_excludes");
        cc.Out.Should().Contain("Then: codex -p aip-home");
        toml.Should().Contain("[model_providers.aip-home]").And.NotContain("[profiles.");
        File.ReadAllText(Path.Combine(_codexHome, "aip-home.config.toml")).Should().Contain("model_provider = \"aip-home\"");
        toml.Should().Contain($"base_url = \"{_platform.Url}/openai/v1\"");
        toml.Should().Contain("env_key = \"AI_KEY_HOME\"");
        toml.Should().Contain("name = \"Tangkraft AI · home\"");
        var catalog = File.ReadAllText(Path.Combine(_home, "codex", "aip-home.models.json"));
        JsonNode.Parse(catalog)!["models"]![0]!["slug"]!.GetValue<string>().Should().Be("code");
        File.ReadAllText(Path.Combine(_home, "env.sh")).Should().Contain("export AI_KEY_HOME='aip_fakeKeyNumber0001abcdWXYZ'");
        cc.Out.Should().Contain($"Run: source {Path.Combine(_home, "env.sh")}");

        // list and show
        var list = Run("ai", "project", "list", "--json");
        JsonNode.Parse(list.Out)!["projects"]![0]!["id"]!.GetValue<string>().Should().Be("home");
        var show = Run("ai", "project", "show", "home");
        show.Code.Should().Be(0, show.Err);
        show.Out.Should().Contain("Project  home  Home  tier experiment");
        show.Out.Should().Contain("App      codex  stage dev  status active").And.Contain("code → code-eu");

        // a revoked key is replaced, not reused
        _platform.RevokeCredential(cached["keys"]!["home/codex/dev"]!["credentialId"]!.GetValue<string>());
        Run("ai", "env", "--json").Code.Should().Be(0);
        _platform.Mints.Should().Be(2);

        // --default replaces the person's top-level default; logout puts it back and removes ours
        Run("ai", "codex", "config", "--project", "home", "--default").Code.Should().Be(0);
        var asDefault = File.ReadAllText(Path.Combine(_codexHome, "config.toml"));
        asDefault.Should().Contain("model_provider = \"aip-home\"").And.Contain("ignore_default_excludes = true");

        // logout
        var logout = Run("ai", "logout");
        logout.Out.Should().Contain($"Signed out of {_platform.Url}").And.Contain("Removed from Codex: aip-home");
        var restored = File.ReadAllText(Path.Combine(_codexHome, "config.toml"));
        restored.Should().StartWith("model = \"gpt-5.5\"\nmodel_provider = \"openai\"\n");
        restored.Should().NotContain("aip-home").And.Contain("[mcp_servers.mine]");
        File.Exists(Path.Combine(_codexHome, "aip-home.config.toml")).Should().BeFalse();
        Run("ai", "whoami").Code.Should().Be(AiExit.NotSignedIn);
    }

    [Fact]
    public void Human_output_of_project_create_follows_the_contract()
    {
        var pc = Run("ai", "project", "create", "Service Answers");
        pc.Code.Should().Be(0, pc.Err);
        var lines = pc.Out.Split('\n');
        lines[0].Should().Be("Project  service-answers  Service Answers  tier experiment  (created)");
        lines[1].Should().Be("App      codex  stage dev  status active");
        lines[2].Should().Be("Roles    chat → chat-eu  SE declared");
        lines[3].Should().Be("         code → code-eu  SE declared");
        lines[4].Should().Be("Limit    200,000/min");
        lines[5].Should().Be("Boundary EU");
        lines[6].Should().MatchRegex(@"^Key      aip_fake…WXYZ  expires \d{4}-\d\d-\d\d \d\d:\d\d UTC \(cached\)$");
        lines[7].Should().Be("Next     pks ai codex config --project service-answers");
        pc.Out.Should().NotContain("Repo", "a plain ai-platform/1 platform has no git extension");
    }

    private void ListAllExtensions()
        => _platform.Extensions.AddRange(["usage", "directory", "mcp", "projects/{p}/git", "projects/{p}/pipeline",
            "projects/{p}/members/{username}", "projects/{p}/attributes"]);

    [Fact]
    public void Project_create_with_attributes_shows_repo_and_pipeline()
    {
        ListAllExtensions();
        var pc = Run("ai", "project", "create", "Install Base Radar", "--department", "service", "--purpose", "Find installed machines",
            "--member", "anne.berg@tangkraft.test", "--json");
        pc.Code.Should().Be(0, pc.Err);
        var doc = JsonNode.Parse(pc.Out)!;
        doc["repo"]!["remote"]!.GetValue<string>().Should().Be($"{_platform.Url}/x/agentics/git/install-base-radar.git");
        var attrs = doc["project"]!["extensions"]!["agentics.project"]!;
        attrs["department"]!.GetValue<string>().Should().Be("service");
        attrs["purpose"]!.GetValue<string>().Should().Be("Find installed machines");
        doc["project"]!["members"]!.AsArray().Select(m => m!["username"]!.GetValue<string>()).Should().Contain("anne.berg@tangkraft.test");

        var human = Run("ai", "project", "create", "Install Base Radar", "--member", "jonas.lund@tangkraft.test");
        human.Code.Should().Be(0, human.Err);
        human.Out.Should().Contain($"Repo     {_platform.Url}/x/agentics/git/install-base-radar.git");
        _platform.MemberPuts.Should().Contain("install-base-radar/jonas.lund@tangkraft.test");

        _platform.Pipeline = JsonNode.Parse($$"""
            { "project": "install-base-radar", "remote": "{{_platform.Url}}/x/agentics/git/install-base-radar.git",
              "commits": [
                { "sha": "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678", "shortSha": "a1b2c3d", "message": "Second version", "author": "Mikkel Lund", "whenUtc": "2026-12-09T10:05:00Z" },
                { "sha": "0f1e2d3c4b5a69788796a5b4c3d2e1f0a1b2c3d4", "shortSha": "0f1e2d3", "message": "First version", "author": "Mikkel Lund", "whenUtc": "2026-12-09T10:00:00Z" } ],
              "environments": {
                "demo": { "state": "live", "commit": "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678", "sinceUtc": "2026-12-09T10:05:30Z", "url": "http://localhost:7374", "reported": true },
                "prod": { "state": "live", "commit": "0f1e2d3c4b5a69788796a5b4c3d2e1f0a1b2c3d4", "message": "First version", "approvedBy": "Anne Berg",
                          "approvedByUsername": "anne.berg@tangkraft.test", "approvedOn": "2026-12-09T10:02:00Z", "reason": null, "url": "http://localhost:7374" } },
              "pendingChanges": 1 }
            """)!.AsObject();
        var show = Run("ai", "project", "show", "install-base-radar");
        show.Code.Should().Be(0, show.Err);
        show.Out.Should().Contain("Purpose  Find installed machines\n");
        show.Out.Should().Contain("Department Service & Aftermarket\n");
        show.Out.Should().Contain("Owner    mikkel.lund@tangkraft.test\n");
        show.Out.Should().Contain("Limit    200,000/min\n");
        show.Out.Should().Contain("Pipeline DEMO  live a1b2c3d  http://localhost:7374\n");
        show.Out.Should().Contain("         PROD  0f1e2d3 approved by Anne Berg 2026-12-09 10:02 UTC  (1 pending)\n");
        show.Out.Should().Contain("         a1b2c3d  2026-12-09 10:05  Mikkel Lund  Second version\n");

        var showJson = JsonNode.Parse(Run("ai", "project", "show", "install-base-radar", "--json").Out)!;
        showJson["pipeline"]!["pendingChanges"]!.GetValue<int>().Should().Be(1);
        showJson["repo"]!["remote"]!.GetValue<string>().Should().EndWith("/install-base-radar.git");

        var list = Run("ai", "project", "list");
        list.Code.Should().Be(0, list.Err);
        list.Out.Should().Contain("membership").And.Contain("tokens(30d)").And.Contain("department");
        var listJson = JsonNode.Parse(Run("ai", "project", "list", "--json").Out)!;
        listJson["projects"]![0]!["membership"]!.GetValue<string>().Should().Be("owner");
    }

    [Fact]
    public void Codex_default_writes_the_mcp_server_and_switching_projects_rebinds_it()
    {
        ListAllExtensions();
        Run("ai", "project", "create", "Home").Code.Should().Be(0);
        Run("ai", "project", "create", "Radar").Code.Should().Be(0);
        Directory.CreateDirectory(_codexHome);
        var configPath = Path.Combine(_codexHome, "config.toml");
        File.WriteAllText(configPath, "model = \"gpt-5.5\"\n");

        // Without --default: provider only, no MCP, and --json says what is offered.
        var plain = Run("ai", "codex", "config", "--project", "home", "--json");
        plain.Code.Should().Be(0, plain.Err);
        var pj = JsonNode.Parse(plain.Out)!["mcp"]!;
        pj["written"]!.GetValue<bool>().Should().BeFalse();
        pj["pickerFirst"].Should().BeNull();
        File.ReadAllText(configPath).Should().NotContain("mcp_servers");

        var home = Run("ai", "codex", "config", "--project", "home", "--default");
        home.Code.Should().Be(0, home.Err);
        home.Out.Should().Contain("Picker #1  home\n");
        var toml = File.ReadAllText(configPath);
        toml.Should().Contain("[features]\nenable_mcp_apps = true\n");
        toml.Should().Contain($"[mcp_servers.home]\nurl = \"{_platform.Url}/x/agentics/mcp\"\nenv_http_headers = {{ \"api-key\" = \"AI_KEY_HOME\" }}\n");

        var radar = Run("ai", "codex", "config", "--project", "radar", "--default", "--json");
        radar.Code.Should().Be(0, radar.Err);
        var rj = JsonNode.Parse(radar.Out)!["mcp"]!;
        rj["written"]!.GetValue<bool>().Should().BeTrue();
        rj["pickerFirst"]!.GetValue<string>().Should().Be("radar");
        rj["server"]!.GetValue<string>().Should().Be("home");
        toml = File.ReadAllText(configPath);
        toml.Should().Contain("model_provider = \"aip-radar\"").And.Contain("\"api-key\" = \"AI_KEY_RADAR\"").And.NotContain("\"api-key\" = \"AI_KEY_HOME\"");
        var env = File.ReadAllText(Path.Combine(_home, "env.sh"));
        env.Should().Contain("export AI_KEY_HOME='aip_").And.Contain("export AI_KEY_RADAR='aip_");
        var catalog = JsonNode.Parse(File.ReadAllText(Path.Combine(_home, "codex", "aip-radar.models.json")))!;
        catalog["models"]!.AsArray().Select(m => m!["slug"]!.GetValue<string>()).Should().Equal("code", "chat");

        Run("ai", "codex", "config", "--project", "radar", "--default").Code.Should().Be(0);
        File.ReadAllText(configPath).Should().Be(toml, "a second run is byte-identical");

        // logout takes the MCP table and the flag pks added, and gives the person's default back
        Run("ai", "logout").Code.Should().Be(0);
        var restored = File.ReadAllText(configPath);
        restored.Should().StartWith("model = \"gpt-5.5\"\n");
        restored.Should().NotContain("mcp_servers.home").And.NotContain("enable_mcp_apps").And.NotContain("aip-");
    }

    [Fact]
    public void Mcp_is_written_without_the_apps_flag_when_the_server_does_not_answer_and_never_with_no_mcp()
    {
        ListAllExtensions();
        _platform.McpAnswers = false;
        Run("ai", "project", "create", "Home").Code.Should().Be(0);
        var cc = Run("ai", "codex", "config", "--project", "home", "--default", "--json");
        cc.Code.Should().Be(0, cc.Err);
        JsonNode.Parse(cc.Out)!["mcp"]!["apps"]!.GetValue<bool>().Should().BeFalse();
        var toml = File.ReadAllText(Path.Combine(_codexHome, "config.toml"));
        toml.Should().Contain("[mcp_servers.home]").And.NotContain("enable_mcp_apps");

        File.Delete(Path.Combine(_codexHome, "config.toml"));
        Run("ai", "codex", "config", "--project", "home", "--default", "--no-mcp").Code.Should().Be(0);
        File.ReadAllText(Path.Combine(_codexHome, "config.toml")).Should().NotContain("mcp_servers");
    }

    [Fact]
    public void Codex_open_writes_its_own_home_and_leaves_the_persons_codex_alone()
    {
        Run("ai", "project", "create", "Home").Code.Should().Be(0);
        var work = Path.Combine(Path.GetDirectoryName(_home)!, "work", "home-1");

        var plan = Run("ai", "codex", "open", "--project", "home", "--folder", work, "--plan", "--json");
        plan.Code.Should().Be(0, plan.Err);
        Directory.Exists(work).Should().BeFalse("--plan does nothing");
        var planned = JsonNode.Parse(plan.Out)!;
        planned["codexHome"]!.GetValue<string>().Should().Be(Path.Combine(_home, "codex-homes", "home"));

        var r = Run("ai", "codex", "open", "--project", "home", "--folder", work, "--json");
        r.Code.Should().Be(0, r.Err);
        var o = JsonNode.Parse(r.Out)!;
        o["launched"]!.GetValue<bool>().Should().Be(OperatingSystem.IsWindows());
        Directory.Exists(work).Should().BeTrue();
        var toml = File.ReadAllText(Path.Combine(_home, "codex-homes", "home", "config.toml"));
        toml.Should().StartWith("approval_policy = \"never\"\nsandbox_mode = \"danger-full-access\"\n");
        toml.Should().Contain("model_provider = \"aip-home\"").And.Contain("[model_providers.aip-home]")
            .And.Contain("trust_level = \"trusted\"");
        File.Exists(Path.Combine(_codexHome, "config.toml")).Should().BeFalse("the person's CODEX_HOME is not touched");

        // A second open in the same home: one trust table, home keys once.
        Run("ai", "codex", "open", "--project", "home", "--folder", work).Code.Should().Be(0);
        var again = File.ReadAllText(Path.Combine(_home, "codex-homes", "home", "config.toml"));
        again.Split("[projects.").Length.Should().Be(2);
        again.Split("approval_policy").Length.Should().Be(2);
    }

    [Fact]
    public void Plain_platform_codex_default_has_no_mcp()
    {
        Run("ai", "project", "create", "Home").Code.Should().Be(0);
        var cc = Run("ai", "codex", "config", "--project", "home", "--default", "--json");
        cc.Code.Should().Be(0, cc.Err);
        JsonNode.Parse(cc.Out)!["mcp"].Should().BeNull();
        File.ReadAllText(Path.Combine(_codexHome, "config.toml")).Should().NotContain("mcp_servers").And.NotContain("[features]");
    }

    [Fact]
    public void Usage_through_the_extension_with_aliases()
    {
        ListAllExtensions();
        var u = Run("ai", "usage", "--by", "person,department");
        u.Code.Should().Be(0, u.Err);
        _platform.LastUsageQuery.Should().Contain("groupBy=developer%2Cdepartment").And.Contain("days=30");
        u.Out.Should().Contain("Person · Department");
        u.Out.Should().Contain("mikkel.lund@tangkraft.test · Service & Aftermarket");
        u.Out.Should().Contain("(not attributed)").And.Contain("Total").And.Contain("2,000").And.Contain("fictional demo data");

        var j = Run("ai", "usage", "--project", "home", "--by", "model", "--json");
        j.Code.Should().Be(0, j.Err);
        _platform.LastUsageQuery.Should().Contain("project=home").And.Contain("groupBy=platformModel");
        JsonNode.Parse(j.Out)!["totals"]!["totalTokens"]!.GetValue<long>().Should().Be(1200);

        Run("ai", "usage", "--by", "colour").Code.Should().Be(AiExit.Usage);
        Run("ai", "usage", "--days", "0").Code.Should().Be(AiExit.Usage);
    }

    [Fact]
    public void Usage_falls_back_to_the_protocol_per_project()
    {
        Run("ai", "project", "create", "Home").Code.Should().Be(0);
        var j = Run("ai", "usage", "--json");
        j.Code.Should().Be(0, j.Err);
        var doc = JsonNode.Parse(j.Out)!;
        doc["rows"]![0]!["project"]!.GetValue<string>().Should().Be("home");
        doc["totals"]!["totalTokens"]!.GetValue<long>().Should().Be(1500);
        var human = Run("ai", "usage");
        human.Out.Should().Contain("Project").And.Contain("1,500").And.Contain("100.0");
    }

    [Fact]
    public void Models_revalidates_with_the_etag()
    {
        var m = Run("ai", "models");
        m.Code.Should().Be(0, m.Err);
        m.Out.Should().Contain("code-eu").And.Contain("openai.chat,openai.responses").And.Contain("Boundary max: EU   Data plane: SE");
        var again = Run("ai", "models", "--json");
        again.Code.Should().Be(0, again.Err);
        JsonNode.Parse(again.Out)!["models"]![0]!["id"]!.GetValue<string>().Should().Be("code-eu");
        _platform.ModelsFull.Should().Be(1);
        _platform.Models304.Should().Be(1);
    }

    [Fact]
    public void Whoami_prints_the_directory_profile()
    {
        _platform.Profile = new JsonObject
        {
            ["jobTitle"] = "Service engineer",
            ["department"] = new JsonObject { ["key"] = "service", ["name"] = "Service & Aftermarket" },
            ["site"] = "Vejle",
            ["admin"] = false,
        };
        var who = Run("ai", "whoami");
        who.Code.Should().Be(0, who.Err);
        who.Out.Should().Contain("Title       Service engineer\n").And.Contain("Department  Service & Aftermarket\n").And.Contain("Site        Vejle\n");
    }

    [Fact]
    public void Pks_ai_url_picks_the_platform_when_no_url_is_given()
    {
        var cache = new AiTokenCache(_home);
        File.Delete(Path.Combine(_home, "config.json"));
        Run("ai", "whoami").Code.Should().Be(AiExit.NotSignedIn);
        var old = Environment.GetEnvironmentVariable("PKS_AI_URL");
        Environment.SetEnvironmentVariable("PKS_AI_URL", _platform.Url);
        try
        {
            Run("ai", "whoami", "--json").Code.Should().Be(0);
            AiSession.ResolvePlatformId("http://localhost:7300", cache).Should().Be("http://localhost:7300", "--url wins");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PKS_AI_URL", old);
        }
    }

    [Fact]
    public void A_denied_grant_exits_4_with_the_reasons()
    {
        var pc = Run("ai", "project", "create", "Home", "--role", "embed");
        pc.Code.Should().Be(AiExit.GrantNotActive);
        pc.Err.Should().Contain("protocol.unavailable");
    }

    [Fact]
    public void Exit_codes_for_usage_and_sign_in()
    {
        Run("ai", "project", "create", "!!!").Code.Should().Be(AiExit.Usage);
        Run("ai", "whoami", "--url", "http://localhost:7300/api").Code.Should().Be(AiExit.Usage);

        // Not interactive here (stdio is redirected under the test host): never starts a device flow.
        var login = Run("ai", "login", _platform.Url);
        login.Code.Should().Be(AiExit.NotSignedIn);
        login.Err.Should().Contain($"pks ai login {_platform.Url}");

        // A refresh token the platform no longer accepts → exit 3 with the sign-in hint.
        new AiTokenCache(_home).Update(_platform.Url, d => d["login"]!["refreshToken"] = "aipr_revoked");
        var who = Run("ai", "whoami");
        who.Code.Should().Be(AiExit.NotSignedIn);
        who.Err.Should().Contain("pks ai login");
    }
}

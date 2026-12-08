using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using PKS.Infrastructure.Services.Ai;
using Xunit;

namespace PKS.CLI.Tests.Commands.Ai;

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AiPlatformUrlTests
{
    public static IEnumerable<object[]> CacheKeyVectors()
    {
        foreach (var v in JsonNode.Parse(AiFixtures.Read("cache-keys.json"))!.AsArray())
            yield return [v!["fetched"]!.GetValue<string>(), v["canonical"]!.GetValue<string>(), v["key"]!.GetValue<string>()];
    }

    [Theory]
    [MemberData(nameof(CacheKeyVectors))]
    public void Canonical_origin_and_cache_key_match_the_shared_vectors(string fetched, string canonical, string key)
    {
        AiPlatformUrl.Canonicalize(fetched).Should().Be(canonical);
        AiPlatformUrl.CacheKey(canonical).Should().Be(key);
    }

    [Theory]
    [InlineData("http://localhost:7300/api")]
    [InlineData("http://localhost:7300?x=1")]
    [InlineData("localhost:7300")]
    [InlineData("ftp://localhost")]
    [InlineData("")]
    public void Anything_but_an_origin_is_refused(string input)
        => AiPlatformUrl.Canonicalize(input).Should().BeNull();

    [Fact]
    public void Same_origin_compares_canonical_forms()
    {
        AiPlatformUrl.IsSameOrigin("HTTP://LOCALHOST:7300/openai/v1", "http://localhost:7300").Should().BeTrue();
        AiPlatformUrl.IsSameOrigin("http://localhost:7301/openai/v1", "http://localhost:7300").Should().BeFalse();
        AiPlatformUrl.IsSameOrigin("https://ai.tangkraft.test:443/api/v1", "https://ai.tangkraft.test").Should().BeTrue();
    }
}

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AiSlugTests
{
    public static IEnumerable<object?[]> Vectors()
    {
        foreach (var v in JsonNode.Parse(AiFixtures.Read("slug-vectors.json"))!.AsArray())
            yield return [v![0]!.GetValue<string>(), v[1]?.GetValue<string>()];
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Slug_matches_the_shared_vectors(string displayName, string? expected)
        => AiSlug.FromDisplayName(displayName).Should().Be(expected);

    [Fact]
    public void Long_names_are_cut_to_63_and_stay_valid()
    {
        var slug = AiSlug.FromDisplayName(new string('a', 62) + " b");
        slug.Should().Be(new string('a', 62));
        AiSlug.IsValidId(slug).Should().BeTrue();
    }
}

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AiTokenCacheTests
{
    private const string Platform = "http://localhost:7300";

    private static AiTokenCache SeededCache()
    {
        var cache = new AiTokenCache(AiFixtures.TempDir("cache"));
        AiTokenCache.EnsureDir(cache.Home);
        AiTokenCache.EnsureDir(cache.PlatformsDir);
        File.WriteAllText(cache.PlatformPath(Platform), AiFixtures.Read("token-cache.sample.json"));
        return cache;
    }

    [Fact]
    public void Sample_cache_parses_and_lives_at_the_contracted_path()
    {
        var cache = SeededCache();
        cache.PlatformPath(Platform).Should().EndWith(Path.Combine("platforms", "323a5a8f4ecbffc2.json"));

        var doc = cache.Read(Platform)!;
        doc["login"]!["username"]!.GetValue<string>().Should().Be("mikkel.lund@tangkraft.test");
        doc["keys"]!["home/codex/dev"]!["credentialId"]!.GetValue<string>().Should().StartWith("cred_");
        doc["pinned"]!["issuer"]!.GetValue<string>().Should().Be("http://localhost:7300/idp");
    }

    [Fact]
    public void Rewrite_keeps_unknown_members_and_foreign_keys()
    {
        var cache = SeededCache();
        cache.Update(Platform, doc => doc["defaults"]!["project"] = "service-answers");

        var doc = cache.Read(Platform)!;
        doc["x-unknown-member-must-survive-rewrite"]!["keep"]!.GetValue<bool>().Should().BeTrue();
        doc["keys"]!.AsObject().Select(kv => kv.Key).Should().BeEquivalentTo("home/codex/dev", "home/home/dev");
        doc["defaults"]!["project"]!.GetValue<string>().Should().Be("service-answers");
        File.Exists(cache.PlatformPath(Platform) + ".tmp").Should().BeFalse();
    }

    [Fact]
    public void Files_are_0600_and_directories_0700()
    {
        if (OperatingSystem.IsWindows()) return;
        var cache = new AiTokenCache(Path.Combine(AiFixtures.TempDir("modes"), "ai"));
        cache.Update(Platform, doc => doc["login"] = new JsonObject { ["username"] = "mikkel.lund@tangkraft.test" });
        cache.SetCurrent(Platform);

        File.GetUnixFileMode(cache.PlatformPath(Platform)).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.GetUnixFileMode(cache.ConfigPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.GetUnixFileMode(cache.Home).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.GetUnixFileMode(cache.PlatformsDir).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        JsonNode.Parse(File.ReadAllText(cache.ConfigPath))!["current"]!.GetValue<string>().Should().Be(Platform);
        cache.ReadCurrent().Should().Be(Platform);
    }

    [Fact]
    public void Concurrent_writers_do_not_lose_each_others_entries()
    {
        var cache = new AiTokenCache(AiFixtures.TempDir("race"));
        Parallel.For(0, 20, i => cache.Update(Platform, doc =>
        {
            var keys = doc["keys"] as JsonObject ?? new JsonObject();
            doc["keys"] = keys;
            keys[$"p{i}/app/dev"] = new JsonObject { ["key"] = $"aip_{i}" };
        }));

        cache.Read(Platform)!["keys"]!.AsObject().Count.Should().Be(20);
    }

    [Fact]
    public void Delete_removes_only_that_platform()
    {
        var cache = SeededCache();
        cache.Update("http://localhost:5810", doc => doc["login"] = new JsonObject());
        cache.Delete(Platform).Should().BeTrue();
        cache.Read(Platform).Should().BeNull();
        cache.Read("http://localhost:5810").Should().NotBeNull();
    }

    [Fact]
    public void Key_is_reused_only_while_more_than_a_third_of_its_life_is_left()
    {
        var key = new JsonObject
        {
            ["key"] = "aip_x",
            ["createdAt"] = "2026-12-08T10:00:00Z",
            ["expiresAt"] = "2026-12-08T22:00:00Z",
        };
        AiSession.IsReusable(key, DateTimeOffset.Parse("2026-12-08T17:59:00Z")).Should().BeTrue();
        AiSession.IsReusable(key, DateTimeOffset.Parse("2026-12-08T18:01:00Z")).Should().BeFalse();
    }

    [Fact]
    public void Mask_shows_prefix_and_last_four()
        => AiSession.Mask("aip_k7Lw2abcdefghijw2fQ").Should().Be("aip_k7Lw…w2fQ");
}

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AiDiscoveryTests
{
    private const string Platform = "http://localhost:7300";

    public static JsonObject Doc(string id = Platform) => JsonNode.Parse($$"""
        {
          "contract": "ai-platform/1",
          "conformance": "platform",
          "platform": { "id": "{{id}}", "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin", "portal": "http://localhost:7373" },
          "auth": {
            "issuer": "{{id}}/idp", "brokered": false, "clientId": "aip-cli", "audience": "{{id}}", "resource": "{{id}}",
            "scopes": { "develop": "ai.develop", "deploy": "ai.deploy", "admin": "ai.admin" },
            "cli": { "name": "pks ai", "login": "pks ai login {{id}}" }
          },
          "controlPlane": { "url": "{{id}}/api/v1", "auth": "bearer", "selfServiceProjects": true },
          "inference": { "openai": { "baseUrl": "{{id}}/openai/v1" }, "anthropic": { "baseUrl": "{{id}}/anthropic" }, "mcp": null },
          "extensions": { "agentics": { "prefix": "/x/agentics" } }
        }
        """)!.AsObject();

    [Fact]
    public void Valid_document_is_read()
    {
        var d = AiDiscovery.Parse(Platform, Doc());
        d.Issuer.Should().Be("http://localhost:7300/idp");
        d.ControlPlaneUrl.Should().Be("http://localhost:7300/api/v1");
        d.DevelopScope.Should().Be("ai.develop");
        d.ScopeName("ai.develop").Should().Be("develop");
        d.LoginHint.Should().Be("pks ai login http://localhost:7300");
        d.OpenAiBaseUrl.Should().Be("http://localhost:7300/openai/v1");
    }

    [Fact]
    public void A_platform_id_other_than_the_fetched_origin_is_refused()
    {
        var act = () => AiDiscovery.Parse("http://localhost:5810", Doc());
        act.Should().Throw<AiCliException>().Which.Message.Should().Contain("platform.id");
    }

    [Fact]
    public void Another_major_contract_is_refused()
    {
        var doc = Doc();
        doc["contract"] = "ai-platform/2";
        var act = () => AiDiscovery.Parse(Platform, doc);
        act.Should().Throw<AiCliException>().Which.ExitCode.Should().Be(AiExit.Error);
    }

    [Theory]
    [InlineData("controlPlane", "url")]
    [InlineData("inference.openai", "baseUrl")]
    public void A_cross_origin_url_is_refused(string path, string member)
    {
        var doc = Doc();
        JsonNode target = doc;
        foreach (var p in path.Split('.')) target = target[p]!;
        target[member] = "http://evil.test/api/v1";

        var act = () => AiDiscovery.Parse(Platform, doc);
        act.Should().Throw<AiCliException>().Which.Message.Should().Contain("not on http://localhost:7300");
    }

    [Fact]
    public void Cleartext_is_refused_off_loopback_per_the_shared_vectors()
    {
        foreach (var v in JsonNode.Parse(AiFixtures.Read("client-origins.json"))!.AsArray())
        {
            var url = v!["url"]!.GetValue<string>();
            var allowed = v["allowed"]!.GetValue<bool>();
            var act = () => AiPlatformUrl.RequirePlatformId(url);
            if (allowed) act.Should().NotThrow(url);
            else act.Should().Throw<AiCliException>(url).Which.Message.Should().Contain("http is only allowed for loopback");
        }
    }

    [Fact]
    public void Ten_is_not_one_and_auth_resource_must_be_the_platform()
    {
        var doc = Doc();
        doc["contract"] = "ai-platform/10";
        ((Action)(() => AiDiscovery.Parse(Platform, doc))).Should().Throw<AiCliException>();

        doc = Doc();
        doc["auth"]!["resource"] = "http://evil.test";
        ((Action)(() => AiDiscovery.Parse(Platform, doc))).Should().Throw<AiCliException>().Which.Message.Should().Contain("auth.resource");

        doc = Doc();
        doc["conformance"] = "platform-lite";
        doc.Remove("auth");
        ((Action)(() => AiDiscovery.Parse(Platform, doc))).Should().Throw<AiCliException>().Which.Message.Should().Contain("platform-lite");
    }

    [Fact]
    public void A_changed_issuer_after_sign_in_is_an_error_not_a_relogin()
    {
        var cached = JsonNode.Parse(AiFixtures.Read("token-cache.sample.json"))!.AsObject();
        var doc = Doc();
        doc["auth"]!["issuer"] = "http://localhost:7300/other-idp";

        var act = () => AiSession.CheckPins(cached, AiDiscovery.Parse(Platform, doc));
        act.Should().Throw<AiCliException>().Which.ExitCode.Should().Be(AiExit.Error);

        AiSession.CheckPins(cached, AiDiscovery.Parse(Platform, Doc())); // unchanged pins pass
    }
}

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AiEnvironmentTests
{
    [Fact]
    public void Spec_15_variables_for_a_twin_registration()
    {
        var vars = AiEnvironment.Build("http://localhost:7300", "http://localhost:7300/openai/v1", "aip_x",
            "home", "codex", "dev", ["chat", "code", "chat-small"]).ToDictionary(kv => kv.Key, kv => kv.Value);

        vars["AI_URI"].Should().Be("http://localhost:7300/openai/v1");
        vars["AI_ENDPOINT"].Should().Be("http://localhost:7300/openai/v1");
        vars["AI_KEY"].Should().Be("aip_x");
        vars["AI_MODELNAME"].Should().Be("chat");
        vars["AI_MODELS"].Should().Be("chat,code,chat-small");
        vars["AI_MODELNAME_CHAT_SMALL"].Should().Be("chat-small");
        vars["AI_PLATFORMURL"].Should().Be("http://localhost:7300");
        vars["AI_PROJECT"].Should().Be("home");
        vars["AI_APP"].Should().Be("codex");
        vars["AI_STAGE"].Should().Be("dev");
        vars["OPENAI_BASE_URL"].Should().Be("http://localhost:7300/openai/v1");
        vars["OPENAI_API_KEY"].Should().Be("aip_x");
        vars.Keys.Should().NotContain(k => k.StartsWith("ANTHROPIC_"));
    }

    [Fact]
    public void Two_roles_that_encode_alike_are_an_error()
    {
        var act = () => AiEnvironment.Build("http://p", "http://p/openai/v1", "k", "p", "a", "dev", ["chat-small", "chat.small"]);
        act.Should().Throw<AiCliException>();
    }

    [Fact]
    public void Codex_key_variable_name()
        => AiEnvironment.CodexKeyVar("service-answers").Should().Be("AI_KEY_SERVICE_ANSWERS");
}

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AiCodexConfigTests
{
    private static AiCodexConfig.Edit HomeEdit(bool makeDefault = true) => new(
        "aip-home", "Tangkraft AI · home", "http://localhost:7300/openai/v1", "AI_KEY_HOME", "code", "medium",
        "/home/<user>/.pks-cli/ai/codex/aip-home.models.json", makeDefault);

    /// <summary>--default on a platform whose discovery lists <c>mcp</c> and whose server answered.</summary>
    private static AiCodexConfig.Edit McpEdit(string project = "home", bool makeDefault = true, bool apps = true) => new(
        $"aip-{project}", $"Tangkraft AI · {project}", "http://localhost:7300/openai/v1", AiEnvironment.CodexKeyVar(project), "code", "medium",
        $"/home/<user>/.pks-cli/ai/codex/aip-{project}.models.json", makeDefault, "home", "http://localhost:7300/x/agentics/mcp", apps);

    private const string Existing = """
        model = "gpt-5-codex"
        approval_policy = "never"

        [projects."/workspaces/tangkraft"]
        trust_level = "trusted"

        [shell_environment_policy]
        inherit = "all"
        ignore_default_excludes = false

        [model_providers.aip-home]
        name = "stale"
        base_url = "http://old/openai/v1"

        [model_providers.aip-home.extra]
        x = 1

        [mcp_servers.someone-else]
        url = "http://localhost:9999/mcp"

        """;

    [Fact]
    public void Matches_the_golden_file()
    {
        var golden = File.ReadAllText(Path.Combine(AiFixtures.SourceDir(), "codex-config.golden.toml"));
        AiCodexConfig.Apply(Existing, McpEdit()).Should().Be(golden);
    }

    [Fact]
    public void Mcp_table_and_apps_flag_are_written_with_default_and_run_twice_identically()
    {
        var once = AiCodexConfig.Apply(Existing, McpEdit());
        once.Should().Contain("[features]\nenable_mcp_apps = true\n");
        once.Should().EndWith("[mcp_servers.home]\nurl = \"http://localhost:7300/x/agentics/mcp\"\nenv_http_headers = { \"api-key\" = \"AI_KEY_HOME\" }\n");
        AiCodexConfig.Apply(once, McpEdit()).Should().Be(once);
    }

    [Fact]
    public void Switching_the_default_project_rebinds_the_mcp_key()
    {
        var home = AiCodexConfig.Apply(Existing, McpEdit("home"));
        var radar = AiCodexConfig.Apply(home, McpEdit("radar"));
        radar.Should().Contain("model_provider = \"aip-radar\"");
        radar.Should().Contain("env_http_headers = { \"api-key\" = \"AI_KEY_RADAR\" }");
        radar.Should().NotContain("\"api-key\" = \"AI_KEY_HOME\"");
        radar.Split("[mcp_servers.home]").Length.Should().Be(2);
        radar.Should().Contain("[model_providers.aip-home]").And.Contain("[model_providers.aip-radar]");
        AiCodexConfig.Apply(radar, McpEdit("radar")).Should().Be(radar);
    }

    [Fact]
    public void Without_default_an_existing_mcp_table_is_left_byte_identical()
    {
        var withMine = Existing + "\n[mcp_servers.home]\nurl = \"http://elsewhere/mcp\"\n";
        var toml = AiCodexConfig.Apply(withMine, McpEdit(makeDefault: false));
        toml.Should().Contain("[mcp_servers.home]\nurl = \"http://elsewhere/mcp\"\n");
        toml.Should().NotContain("enable_mcp_apps");
    }

    [Fact]
    public void Apps_flag_only_when_the_server_answered_and_person_features_survive()
    {
        var mine = "[features]\nsomething_else = true\n";
        var noAnswer = AiCodexConfig.Apply(mine, McpEdit(apps: false));
        noAnswer.Should().Contain("[mcp_servers.home]").And.NotContain("enable_mcp_apps");
        var answered = AiCodexConfig.Apply(mine, McpEdit());
        answered.Should().Contain("[features]\nsomething_else = true\nenable_mcp_apps = true\n");
    }

    [Fact]
    public void Remove_takes_the_mcp_table_and_only_a_flag_pks_added()
    {
        var applied = AiCodexConfig.Apply("[features]\nsomething_else = true\n", McpEdit());
        var undone = AiCodexConfig.Remove(applied, "http://localhost:7300", null, out _, "home", removeMcpApps: true);
        undone.Should().NotContain("mcp_servers.home").And.NotContain("enable_mcp_apps").And.Contain("something_else = true");
        var kept = AiCodexConfig.Remove(applied, "http://localhost:7300", null, out _, "home", removeMcpApps: false);
        kept.Should().Contain("enable_mcp_apps = true").And.NotContain("mcp_servers.home");
        // An MCP server named home on another origin is the person's, not ours.
        var other = "[mcp_servers.home]\nurl = \"http://elsewhere/mcp\"\n";
        AiCodexConfig.Remove(other, "http://localhost:7300", null, out _, "home", true).Should().Be(other);
    }

    [Fact]
    public void Catalogue_lists_every_granted_role_default_first()
    {
        var cat = AiCodexConfig.Catalogue(["code", "chat"], "http://localhost:7300/openai/v1");
        cat["models"]!.AsArray().Select(m => m!["slug"]!.GetValue<string>()).Should().Equal("code", "chat");
        cat["models"]![1]!["priority"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public void A_second_run_is_byte_identical()
    {
        var once = AiCodexConfig.Apply(Existing, HomeEdit());
        AiCodexConfig.Apply(once, HomeEdit()).Should().Be(once);
    }

    [Fact]
    public void Empty_config_gets_the_contracted_tables()
    {
        var toml = AiCodexConfig.Apply("", HomeEdit());
        toml.Should().StartWith("model_catalog_json = \"/home/<user>/.pks-cli/ai/codex/aip-home.models.json\"\n");
        toml.Should().Contain("[shell_environment_policy]\nignore_default_excludes = true\n");
        toml.Should().Contain("[model_providers.aip-home]\nname = \"Tangkraft AI · home\"\nbase_url = \"http://localhost:7300/openai/v1\"\nenv_key = \"AI_KEY_HOME\"\nwire_api = \"responses\"\n");
        toml.Should().NotContain("[profiles.");
        toml.Should().NotContain("env_http_headers");
        toml.Should().NotContain("mcp_servers");
        AiCodexConfig.Apply(toml, HomeEdit()).Should().Be(toml);
    }

    [Fact]
    public void No_default_leaves_the_top_level_alone()
    {
        var toml = AiCodexConfig.Apply(Existing, HomeEdit(makeDefault: false));
        toml.Should().StartWith("model = \"gpt-5-codex\"\napproval_policy = \"never\"\n");
        toml.Should().NotContain("model_provider = \"aip-home\"\nmodel = \"code\"\nsuppress");
        toml.Should().Contain("[model_providers.aip-home]");
    }

    [Fact]
    public void The_profile_is_its_own_file_and_a_legacy_profile_table_is_removed()
    {
        // Codex 0.170 refuses `codex -p aip-home` while config.toml still has [profiles.aip-home].
        var legacy = "model = \"gpt-5-codex\"\n\n[profiles.aip-home]\nmodel = \"code\"\nmodel_provider = \"aip-home\"\n";
        var toml = AiCodexConfig.Apply(legacy, HomeEdit(makeDefault: false));
        toml.Should().NotContain("[profiles.");
        var profile = AiCodexConfig.ProfileFile(HomeEdit(makeDefault: false));
        profile.Should().Contain("model = \"code\"\nmodel_provider = \"aip-home\"\n");
        profile.Should().Contain("model_catalog_json = \"/home/<user>/.pks-cli/ai/codex/aip-home.models.json\"\n");
        profile.Should().NotContain("[");
    }

    [Fact]
    public void Profile_only_does_not_touch_the_global_shell_policy()
    {
        var toml = AiCodexConfig.Apply(Existing, HomeEdit(makeDefault: false));
        toml.Should().Contain("ignore_default_excludes = false");
        toml.Should().NotContain("ignore_default_excludes = true");
    }

    [Fact]
    public void Remove_undoes_apply_and_restores_the_saved_default()
    {
        var saved = AiCodexConfig.DefaultLines(Existing);
        saved.Should().Equal("model = \"gpt-5-codex\"");
        var applied = AiCodexConfig.Apply(Existing, HomeEdit());
        var undone = AiCodexConfig.Remove(applied, "http://localhost:7300", saved, out var removed);
        removed.Should().Equal("aip-home");
        undone.Should().StartWith("model = \"gpt-5-codex\"\napproval_policy = \"never\"\n");
        undone.Should().NotContain("aip-home");
        undone.Should().Contain("[mcp_servers.someone-else]");
        AiCodexConfig.Remove(undone, "http://localhost:7300", saved, out var none).Should().Be(undone);
        none.Should().BeEmpty();
        // Another platform's provider is left alone.
        AiCodexConfig.Remove(applied, "http://localhost:5810", saved, out _).Should().Be(applied);
    }

    [Fact]
    public void Catalogue_slug_is_the_role_codex_sends()
    {
        var cat = AiCodexConfig.Catalogue("code", "http://localhost:7300/openai/v1");
        var m = cat["models"]![0]!;
        m["slug"]!.GetValue<string>().Should().Be("code");
        m["name"]!.GetValue<string>().Should().Be("code");
        m["endpoint"]!.GetValue<string>().Should().Be("http://localhost:7300/openai/v1");
        m["supported_reasoning_levels"]!.AsArray().Count.Should().Be(5);
    }

    [Fact]
    public void Env_sh_line_is_replaced_in_place()
    {
        var once = AiCodexConfig.UpsertExport(null, "AI_KEY_HOME", "aip_one");
        var twice = AiCodexConfig.UpsertExport(once + "export OTHER='x'\n", "AI_KEY_HOME", "aip_two");
        twice.Should().Contain("export AI_KEY_HOME='aip_two'\n").And.Contain("export OTHER='x'\n");
        twice.Should().NotContain("aip_one");
        AiCodexConfig.UpsertExport(null, "K", "it's").Should().Contain("export K='it'\\''s'");
    }
}

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AiRegistrationRequestTests
{
    [Fact]
    public void Default_registration_matches_the_worked_example()
    {
        var body = PKS.Commands.Ai.AiProjectCreateCommand.RegistrationRequest(["chat", "code"], "Home", "codex", ["EU"]);
        var expected = JsonNode.Parse("""
            {
              "roles": [ { "name": "chat", "kind": "chat" }, { "name": "code", "kind": "chat", "protocols": ["openai.responses"] } ],
              "dataBoundary": ["EU"],
              "recording": false,
              "context": { "projectName": "Home" },
              "source": { "component": "codex" },
              "extensions": {}
            }
            """);
        JsonNode.DeepEquals(body, expected).Should().BeTrue(body.ToJsonString());
    }

    [Fact]
    public void Without_a_boundary_the_project_policy_applies()
    {
        var body = PKS.Commands.Ai.AiProjectCreateCommand.RegistrationRequest(["chat"], "Home", "codex");
        body.ContainsKey("dataBoundary").Should().BeFalse();
    }
}

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AiPortFormattingTests
{
    [Fact]
    public void Login_line_carries_the_profile_when_me_has_one()
    {
        var me = JsonNode.Parse("""
            { "extensions": { "agentics.profile": { "jobTitle": "Platform owner",
              "department": { "key": "it", "name": "IT" }, "site": "Vejle", "admin": true } } }
            """)!.AsObject();
        PKS.Commands.Ai.AiLoginCommand.SignedInLine("Anne Berg", "anne.berg@tangkraft.test", "develop", me)
            .Should().Be("Signed in as Anne Berg <anne.berg@tangkraft.test> (develop) · Platform owner · IT");
        PKS.Commands.Ai.AiLoginCommand.SignedInLine("Anne Berg", "anne.berg@tangkraft.test", "develop", null)
            .Should().Be("Signed in as Anne Berg <anne.berg@tangkraft.test> (develop)");
    }

    [Fact]
    public void Pipeline_block_awaiting_first_approval()
    {
        var p = JsonNode.Parse("""
            { "commits": [ { "sha": "a1b2c3d4e5", "shortSha": "a1b2c3d", "message": "First\nbody", "author": "Mikkel Lund", "whenUtc": "2026-12-09T10:00:00Z" } ],
              "environments": { "demo": { "state": "deploying", "commit": "a1b2c3d4e5", "url": null },
                                "prod": { "state": "none", "commit": null } },
              "pendingChanges": 1 }
            """)!.AsObject();
        PKS.Commands.Ai.AiProjectShowCommand.PipelineLines(p).Should().Equal(
            "Pipeline DEMO  deploying a1b2c3d",
            "         PROD  awaiting approval (1 pending)",
            "         a1b2c3d  2026-12-09 10:00  Mikkel Lund  First");
    }

    [Fact]
    public void Pipeline_block_without_a_repo()
    {
        var p = JsonNode.Parse("""{ "commits": [], "environments": { "demo": { "state": "none" }, "prod": { "state": "none" } }, "pendingChanges": 0 }""")!.AsObject();
        PKS.Commands.Ai.AiProjectShowCommand.PipelineLines(p).Should().Equal("Pipeline DEMO  none", "         PROD  none");
    }

    [Fact]
    public void Usage_aliases_and_window()
    {
        AiUsage.Canonical("person").Should().Be("developer");
        AiUsage.Canonical("model").Should().Be("platformModel");
        AiUsage.Canonical("department").Should().Be("department");
        AiUsage.Canonical("colour").Should().BeNull();
        var (from, to) = AiUsage.Window(new AiUsage.Query(null, ["project"], 30, null, null), new DateTimeOffset(2026, 12, 9, 15, 0, 0, TimeSpan.Zero));
        from.Should().Be("2026-11-10");
        to.Should().Be("2026-12-10");
    }

    [Fact]
    public void Discovery_extension_gating_and_mcp_origin()
    {
        var doc = JsonNode.Parse("""
            { "extensions": { "agentics": { "prefix": "/x/agentics", "endpoints": ["usage", "mcp"],
              "mcp": { "url": "http://evil.test/mcp", "serverName": "home" } } } }
            """)!.AsObject();
        var d = new AiDiscoveryDocument("http://localhost:7300", "Tangkraft AI", null, "i", false, "c", "a", "r", "d",
            new Dictionary<string, string>(), "l", "http://localhost:7300/api/v1", null, null, null, null, doc);
        d.HasExtension("usage").Should().BeTrue();
        d.HasExtension("projects/{p}/pipeline").Should().BeFalse();
        d.ExtensionUrl("usage").Should().Be("http://localhost:7300/x/agentics/usage");
        d.Mcp.Should().BeNull("a project key is never sent to another origin");
    }
}

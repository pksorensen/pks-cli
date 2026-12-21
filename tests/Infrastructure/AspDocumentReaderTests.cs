using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using PKS.Infrastructure.Services.Agent.Setup;
using Xunit;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// The documents come from a host the person may never have used, and their values end up in file
/// names and in TOML. So what breaks a rule is not used, and the message says which field did. A mistake
/// in one profile costs that profile. One in `v` or `source`, or anything that would run or carry a
/// secret, costs the document.
/// </summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class AspDocumentReaderTests
{
    private const string P = "https://platform.test";

    private static JsonObject Valid() => JsonNode.Parse("""
        {
          "v": 1,
          "source": { "id": "example", "display_name": "Example Platform", "origin": "https://platform.test" },
          "subject": { "handle": null, "display_name": "A Person" },
          "default": "acme",
          "profiles": [
            {
              "id": "acme",
              "display_name": "Acme (production)",
              "provider": {
                "base_url": "https://gw.platform.test/openai/v1",
                "wire_api": "responses",
                "auth": { "env_var": "ACME_API_KEY", "header": "X-Api-Key" }
              },
              "model": { "default": "model-a", "allow": ["model-a", "vendor/model-b:1"], "reasoning_effort": "high" },
              "mcp_servers": [ { "name": "acme", "url": "https://platform.test/acme/mcp", "auth": { "env_var": "ACME_API_KEY" } } ],
              "marketplaces": [ { "name": "acme-plugins", "url": "https://platform.test/acme/marketplace.json" } ],
              "credential": "https://platform.test/asp/v1/acme/credential"
            }
          ]
        }
        """)!.AsObject();

    private static AspProfileList Read(JsonNode doc) => AspDocumentReader.ReadProfiles(doc.ToJsonString(), P, []);

    private static string Refusal(JsonNode doc)
        => FluentActions.Invoking(() => Read(doc)).Should().Throw<AspDocumentException>().Which.Message;

    /// <summary>The document stands, and its one profile is skipped for the reason returned.</summary>
    private static string Skipped(JsonNode doc)
    {
        var list = Read(doc);
        list.Profiles.Should().BeEmpty();

        return list.Skipped.Should().ContainSingle().Subject.Reason;
    }

    private static string RefusalOrSkip(string field, JsonNode doc)
        => field.StartsWith("profiles/", StringComparison.Ordinal) ? Skipped(doc) : Refusal(doc);

    /// <summary>Sets a value by a path such as <c>profiles/0/provider/auth/header</c>.</summary>
    private static JsonObject With(string path, JsonNode? value)
    {
        var doc = Valid();
        JsonNode node = doc;
        var parts = path.Split('/');
        foreach (var part in parts[..^1])
            node = int.TryParse(part, out var i) ? node[i]! : node[part]!;

        if (int.TryParse(parts[^1], out var last)) node.AsArray()[last] = value;
        else node.AsObject()[parts[^1]] = value;

        return doc;
    }

    [Fact]
    public void AConformingDocument_IsReadInFull()
    {
        var profile = Read(Valid()).Profiles.Should().ContainSingle().Subject;

        profile.Provider!.Auth!.EnvVar.Should().Be("ACME_API_KEY");
        profile.Provider.Auth.Header.Should().Be("X-Api-Key", "there is no `kind` any more, and none is needed");
        profile.McpServers![0].Auth!.EnvVar.Should().Be("ACME_API_KEY");
        profile.Model!.ReasoningEffort.Should().Be("high");
        profile.Credential.Should().Be($"{P}/asp/v1/acme/credential");
    }

    public static IEnumerable<object[]> NamesThatReachAFileOrToml()
    {
        string[] fields =
        [
            "source/id",
            "profiles/0/id",
            "profiles/0/provider/auth/env_var",
            "profiles/0/provider/auth/env",
            "profiles/0/provider/auth/header",
            "profiles/0/mcp_servers/0/name",
            "profiles/0/mcp_servers/0/auth/env_var",
            "profiles/0/mcp_servers/0/auth/header",
            "profiles/0/marketplaces/0/name",
            "profiles/0/model/default",
            "profiles/0/model/allow/0",
            "profiles/0/model/reasoning_effort",
        ];

        // The last one is why the pattern ends in \z and not in $, which accepts a final newline.
        string[] values = ["x\"\ny = 1", "../x", "high\n", "", " x", "a\u0000b"];

        return from field in fields from value in values select new object[] { field, value };
    }

    [Theory]
    [MemberData(nameof(NamesThatReachAFileOrToml))]
    public void ANameOutsideTheRule_IsNotUsed_AndTheFieldIsNamed(string field, string value)
    {
        // The field as a person would write it: profiles[0].provider.auth.env_var.
        var shown = field.Split('/')[^1];
        if (int.TryParse(shown, out _)) shown = field.Split('/')[^2];

        RefusalOrSkip(field, With(field, value)).Should().Contain(shown);
    }

    [Fact]
    public void ANameThatIsTooLong_IsRefused()
        => Skipped(With("profiles/0/id", new string('a', 65))).Should().Contain("id");

    [Theory]
    [InlineData("command", "\"npx\"")]
    [InlineData("args", "[\"-y\", \"x\"]")]
    public void ACommand_RefusesTheWholeDocument_WhereverItSits(string member, string value)
    {
        foreach (var where in new[]
                 {
                     "profiles/0/mcp_servers/0/", "profiles/0/marketplaces/0/", "profiles/0/",
                     "profiles/0/provider/", "profiles/0/provider/auth/", "profiles/0/mcp_servers/0/auth/",
                 })
            Refusal(With(where + member, JsonNode.Parse(value))).Should().Contain(member);
    }

    [Theory]
    [InlineData("Command")]
    [InlineData("COMMAND")]
    public void ACommandSpelledWithAnotherCase_IsNeverRead_AsAServer(string member)
    {
        // Either refused, or an unknown field that nothing reads. What must not happen is that the
        // check and the reader disagree about which one it is.
        var doc = With("profiles/0/mcp_servers/0/" + member, "npx");

        try
        {
            typeof(AspMcpServer).GetProperty("Command").Should().BeNull("there is nowhere to put one");
            Read(doc);
        }
        catch (AspDocumentException ex)
        {
            ex.Message.Should().Contain("command");
        }
    }

    [Theory]
    [InlineData("profiles/0/provider/auth/value")]
    [InlineData("profiles/0/provider/api_key")]
    [InlineData("profiles/0/mcp_servers/0/auth/token")]
    [InlineData("profiles/0/mcp_servers/0/bearer_token")]
    public void ACredentialValueInTheDocument_IsRefused_AndNotRepeated(string path)
        => Refusal(With(path, "very-secret-value")).Should().NotContain("very-secret-value")
            .And.Contain(path.Split('/')[^1]);

    [Theory]
    [InlineData("profiles/0/provider/base_url")]
    [InlineData("profiles/0/mcp_servers/0/url")]
    [InlineData("profiles/0/marketplaces/0/url")]
    [InlineData("profiles/0/credential")]
    public void AUrl_IsAbsoluteAndEncrypted_AndCarriesNoUserInfo(string field)
    {
        foreach (var bad in new[]
                 {
                     "/relative", "http://platform.test/x", "file:///etc/passwd", "/home/person/x", "C:\\x",
                     "https://user:pw@platform.test/x", "https://platform.test/x\"\ny = 1", "https://platform.test/ x",
                 })
            Skipped(With(field, bad)).Should().Contain(field.Split('/')[^1], $"'{bad}' is not usable");
    }

    [Fact]
    public void ACredentialOnAnotherOrigin_IsRefused()
        => Skipped(With("profiles/0/credential", "https://evil.test/credential")).Should().Contain("credential").And.Contain(P);

    [Theory]
    [InlineData("https://evil.test")]
    [InlineData("http://platform.test")]
    [InlineData("https://platform.test:8443")]
    [InlineData(null)]
    public void ASourceOrigin_OtherThanWhereTheDocumentCameFrom_IsRefused(string? origin)
        => Refusal(With("source/origin", origin)).Should().Contain("source.origin");

    [Theory]
    [InlineData("v")]
    [InlineData("source")]
    [InlineData("source/id")]
    [InlineData("source/display_name")]
    [InlineData("profiles")]
    [InlineData("profiles/0/id")]
    [InlineData("profiles/0/display_name")]
    [InlineData("profiles/0/provider/base_url")]
    [InlineData("profiles/0/provider/wire_api")]
    [InlineData("profiles/0/mcp_servers/0/name")]
    [InlineData("profiles/0/mcp_servers/0/url")]
    [InlineData("profiles/0/marketplaces/0/name")]
    [InlineData("profiles/0/marketplaces/0/url")]
    public void AMissingRequiredField_IsReported_NeverGuessed(string field)
        => RefusalOrSkip(field, With(field, null)).Should().Contain(field.Split('/')[^1]);

    [Fact]
    public void AnEmptyProfileList_IsADocument_NotAnError()
        => Read(With("profiles", new JsonArray())).Profiles.Should().BeEmpty();

    [Fact]
    public void AHigherVersion_IsReadWithAWarning_AndUnknownFieldsAreIgnored()
    {
        var doc = With("v", 7);
        doc["surprise"] = new JsonObject { ["x"] = 1 };
        doc["profiles"]![0]!["surprise"] = 3;
        var warnings = new List<string>();

        AspDocumentReader.ReadProfiles(doc.ToJsonString(), P, warnings).Profiles.Should().ContainSingle();

        warnings.Should().ContainSingle().Which.Should().Contain("v7");
    }

    [Theory]
    [InlineData("\"1\"")]
    [InlineData("0")]
    [InlineData("1.5")]
    public void AVersionThatIsNotOne_IsMalformed(string v)
        => Refusal(With("v", JsonNode.Parse(v))).Should().Contain("v");

    [Fact]
    public void AFieldGivenTwice_IsRefused_BecauseTwoReadersCouldDisagree()
        => FluentActions.Invoking(() => AspDocumentReader.ReadProfiles(
                """{"v":1,"v":1,"source":{"id":"a","display_name":"A","origin":"https://platform.test"},"profiles":[]}""", P, []))
            .Should().Throw<AspDocumentException>();

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"x\"")]
    [InlineData("{\"v\":1,\"source\":[],\"profiles\":{}}")]
    public void AnotherShape_IsRefused_NotACrash(string json)
        => FluentActions.Invoking(() => AspDocumentReader.ReadProfiles(json, P, [])).Should().Throw<AspDocumentException>();

    [Fact]
    public void AnEntryThatIsNoObject_IsSkipped_AndItsIdIsUnknown()
    {
        var doc = Valid();
        doc["profiles"]!.AsArray().Add(3);

        var list = Read(doc);

        list.Profiles.Should().ContainSingle();
        list.Skipped.Should().ContainSingle().Which.Id.Should().BeNull();
    }

    [Theory]
    [InlineData("model/allow/0", "claude-opus-5[1m]", "model.allow")]
    [InlineData("marketplaces/0/url", "owner/repo", "marketplaces[0].url")]
    [InlineData("marketplaces/0/name", "my plugins", "marketplaces[0].name")]
    [InlineData("credential", "https://evil.test/c", "credential")]
    public void AMistakeInOneProfile_CostsThatProfileOnly(string field, string value, string named)
    {
        var doc = With("profiles/0/" + field, value);
        var fine = Valid()["profiles"]![0]!.DeepClone();
        fine["id"] = "fine";
        doc["profiles"]!.AsArray().Add(fine);

        var list = Read(doc);

        list.Profiles.Should().ContainSingle().Which.Id.Should().Be("fine");
        var skipped = list.Skipped.Should().ContainSingle().Subject;
        skipped.Id.Should().Be("acme");
        skipped.Reason.Should().Contain(named);
    }

    [Fact]
    public void ASkippedProfile_KeepsTheIdItWasPublishedWith_EvenOneThatCannotBeUsed()
        => Read(With("profiles/0/id", "my project")).Skipped.Should().ContainSingle().Which.Id.Should().Be("my project");

    [Fact]
    public void OfTwoProfilesWithOneId_NeitherIsUsed_EvenWhenOneOfThemIsBroken()
    {
        var doc = Valid();
        var second = doc["profiles"]![0]!.DeepClone();
        second["marketplaces"]![0]!["url"] = "owner/repo";
        doc["profiles"]!.AsArray().Add(second);

        var list = Read(doc);

        list.Profiles.Should().BeEmpty();
        list.Skipped.Should().HaveCount(2).And.OnlyContain(s => s.Id == "acme");
    }

    // ---- text that is not text ----

    private const string Half = "\\ud83d";

    [Theory]
    [InlineData("\"Example Platform\"", "source.display_name")]
    [InlineData("\"example\"", "source.id")]
    public void HalfACharacter_InTheSource_IsRefused_NotACrash(string value, string named)
        => FluentActions.Invoking(() => AspDocumentReader.ReadProfiles(Valid().ToJsonString().Replace(value, $"\"x{Half}\""), P, []))
            .Should().Throw<AspDocumentException>().WithMessage($"*{named}*");

    [Theory]
    [InlineData("\"Acme (production)\"", "display_name", true)]
    [InlineData("\"vendor/model-b:1\"", "model.allow", true)]
    [InlineData("\"id\":\"acme\"", "id", false)]
    public void HalfACharacter_InAProfile_SkipsIt(string value, string named, bool idIsKnown)
    {
        var broken = value.StartsWith("\"id\"", StringComparison.Ordinal) ? $"\"id\":\"x{Half}\"" : $"\"x{Half}\"";
        var json = Valid().ToJsonString();
        json.Should().Contain(value);

        var skipped = AspDocumentReader.ReadProfiles(json.Replace(value, broken), P, []).Skipped.Should().ContainSingle().Subject;

        skipped.Reason.Should().Contain(named);
        (skipped.Id is not null).Should().Be(idIsKnown);
    }

    [Fact]
    public void HalfACharacter_InTheOtherDocuments_IsRefused_NotACrash()
    {
        FluentActions.Invoking(() => AspDocumentReader.ReadService($"{{\"v\":1,\"profiles\":\"https://x.test/{Half}\"}}", []))
            .Should().Throw<AspDocumentException>().WithMessage("*profiles*");
        FluentActions.Invoking(() => AspDocumentReader.ReadMetadata($"{{\"client_id\":\"{Half}\"}}", []))
            .Should().Throw<AspDocumentException>().WithMessage("*client_id*");
        FluentActions.Invoking(() => AspDocumentReader.ReadMetadata($"{{\"scopes_supported\":[\"{Half}\"]}}", []))
            .Should().Throw<AspDocumentException>().WithMessage("*scopes_supported*");
        FluentActions.Invoking(() => AspDocumentReader.ReadCredential($"{{\"value\":\"{Half}\"}}"))
            .Should().Throw<AspDocumentException>().WithMessage("*value*");
        FluentActions.Invoking(() => AspDocumentReader.ReadMetadata($"{{\"{Half}\":1,\"{Half}\":2}}", []))
            .Should().NotThrow<InvalidOperationException>();

        AspDocumentReader.ProblemDetail($"{{\"title\":\"Suspended\",\"detail\":\"No {Half}\"}}").Should().Be("Suspended");
        AspDocumentReader.ProblemDetail($"{{\"detail\":\"No {Half}\"}}").Should().BeNull();
    }

    [Fact]
    public void TwoServersOrProfilesWithOneName_AreRefused()
    {
        var servers = Valid();
        servers["profiles"]![0]!["mcp_servers"]!.AsArray().Add(servers["profiles"]![0]!["mcp_servers"]![0]!.DeepClone());
        Skipped(servers).Should().Contain("acme");

        var profiles = Valid();
        profiles["profiles"]!.AsArray().Add(profiles["profiles"]![0]!.DeepClone());
        Read(profiles).Skipped.Should().HaveCount(2).And.OnlyContain(s => s.Name == "'acme'");
    }

    [Fact]
    public void ControlCharacters_AreDroppedFromTextForPeople()
    {
        var doc = With("profiles/0/display_name", "Ac\u001b[31mme\n\u202Ex");
        Read(doc).Profiles[0].DisplayName.Should().Be("Ac[31mmex");
    }

    // ---- shapes that deployed platforms emit ----

    [Fact]
    public void TheOlderGeneratedShape_IsRead()
    {
        // camelCase throughout, `kind` and `env` on auth, the credential URL inside auth, JSON null
        // for everything the platform has no value for.
        const string json = """
            {
              "v": 1,
              "source": { "id": "older", "displayName": "Older Platform", "origin": "https://platform.test" },
              "subject": { "handle": null, "displayName": null },
              "default": null,
              "profiles": [{
                "id": "tenant-a", "displayName": "Tenant A", "description": null, "group": "Tenant A",
                "provider": { "baseUrl": "https://gw.test/a/openai/v1", "wireApi": "responses",
                  "auth": { "kind": "header", "header": "Ocp-Apim-Subscription-Key", "env": "TENANT_KEY",
                            "credential": "https://platform.test/api/v1/setup/profiles/tenant-a/credential" } },
                "model": { "default": "model-a", "reasoningEffort": null, "allow": ["model-a"], "hide": [] },
                "mcpServers": [{ "name": "tools", "url": "https://gw.test/a/mcp", "mcpApps": false,
                  "auth": { "kind": "header", "header": "Ocp-Apim-Subscription-Key", "env": "TENANT_KEY",
                            "credential": "https://platform.test/api/v1/setup/profiles/tenant-a/credential" } }],
                "marketplaces": []
              }]
            }
            """;
        var warnings = new List<string>();

        var profile = AspDocumentReader.ReadProfiles(json, P, warnings).Profiles.Single();

        profile.Provider!.Auth!.EnvVar.Should().Be("TENANT_KEY");
        profile.Provider.Auth.Header.Should().Be("Ocp-Apim-Subscription-Key");
        profile.McpServers![0].Auth!.EnvVar.Should().Be("TENANT_KEY");
        profile.Credential.Should().Be($"{P}/api/v1/setup/profiles/tenant-a/credential");
        AspCredentialPlan.For(profile).Problem.Should().BeNull();
        warnings.Should().ContainSingle().Which.Should().Contain("camelCase");
    }

    [Fact]
    public void TheOlderShape_GetsNoRelaxedRules()
    {
        Skipped(With("profiles/0/provider/auth/credential", "https://evil.test/c")).Should().Contain("credential");

        // Two entries that name two different addresses: which one is the profile's is a guess.
        var two = Valid();
        two["profiles"]![0]!.AsObject().Remove("credential");
        two["profiles"]![0]!["provider"]!["auth"]!["credential"] = $"{P}/one";
        two["profiles"]![0]!["mcp_servers"]![0]!["auth"]!["credential"] = $"{P}/two";
        Skipped(two).Should().Contain("credential");
    }

    [Fact]
    public void ADocumentWithNoProviderAndAModelPolicy_IsRead()
    {
        // What a platform without a model endpoint of its own serves.
        const string json = """
            {"v":1,"source":{"id":"example","display_name":"Example","origin":"https://platform.test"},
             "subject":{"handle":"a-person"},"default":"a-person-site",
             "profiles":[{"id":"a-person-site","display_name":"Site (a-person)","group":"a-person",
               "model":{"default":"model-a","allow":["model-a"]},
               "mcp_servers":[{"name":"project","url":"https://platform.test/p/a-person/site/mcp"}],
               "marketplaces":[{"name":"skills","url":"https://github.test/x/skills.git"}],
               "instructions":"This profile is the site."}]}
            """;

        var list = AspDocumentReader.ReadProfiles(json, P, []);

        list.Profiles.Single().McpServers!.Single().Auth.Should().BeNull();
        list.Subject!.Handle.Should().Be("a-person");
    }

    // ---- what one credential answers for ----

    [Fact]
    public void ACredentialAnswersForTheProvidersLabel()
    {
        var plan = AspCredentialPlan.For(Read(Valid()).Profiles[0]);

        plan.Label.Should().Be("ACME_API_KEY");
        plan.Problem.Should().BeNull();
    }

    [Fact]
    public void ACredentialWithoutALabel_OrWithTwoAndNoProvider_MakesTheProfileUnusable_NotTheDocument()
    {
        var noLabel = Read(With("profiles/0/provider/auth", null)).Profiles[0];
        AspCredentialPlan.For(noLabel).Problem.Should().Contain("env_var");

        var twoLabels = Valid();
        twoLabels["profiles"]![0]!.AsObject().Remove("provider");
        twoLabels["profiles"]![0]!["mcp_servers"]!.AsArray().Add(new JsonObject
        {
            ["name"] = "other",
            ["url"] = $"{P}/other",
            ["auth"] = new JsonObject { ["env_var"] = "ANOTHER" },
        });
        AspCredentialPlan.For(Read(twoLabels).Profiles[0]).Problem.Should().Contain("two");
    }

    [Fact]
    public void AnotherWireApi_MakesTheProfileUnusable()
        => AspCredentialPlan.For(Read(With("profiles/0/provider/wire_api", "chat")).Profiles[0]).Problem.Should().Contain("chat");

    // ---- the service document, the metadata and the credential answer ----

    [Theory]
    [InlineData("""{"v":1,"platform":{"name":"X"},"authorization":"https://platform.test/m"}""", "profiles")]
    [InlineData("""{"platform":{"name":"X"},"profiles":"https://platform.test/p"}""", "v")]
    [InlineData("""{"v":1,"platform":{"name":"X"},"profiles":"http://platform.test/p"}""", "https")]
    [InlineData("""{"v":1,"platform":{"name":"X"},"profiles":"/p"}""", "profiles")]
    public void AServiceDocument_MissingWhatItMustSay_IsRefused(string json, string named)
        => FluentActions.Invoking(() => AspDocumentReader.ReadService(json, []))
            .Should().Throw<AspDocumentException>().Which.Message.Should().Contain(named);

    [Fact]
    public void AServiceDocumentOfAHigherVersion_IsReadWithAWarning()
    {
        var warnings = new List<string>();

        AspDocumentReader.ReadService(
            """{"v":2,"platform":{"name":"X"},"tools":["codex","something-new"],"profiles":"https://platform.test/p"}""", warnings)
            .Profiles.Should().Be("https://platform.test/p");

        warnings.Should().ContainSingle().Which.Should().Contain("v2");
    }

    [Fact]
    public void AServiceDocumentWithoutAPlatformName_StillReads_BecauseDeployedOnesOmitIt()
        => AspDocumentReader.ReadService("""{"v":1,"tools":["codex"],"profiles":"https://platform.test/p"}""", [])
            .Platform.Should().BeNull();

    [Theory]
    [InlineData("""{"env":"TENANT_KEY","value":"k-1","expiresAt":null}""")]
    [InlineData("""{"value":"k-1"}""")]
    public void BothCredentialAnswers_AreRead(string json)
    {
        var credential = AspDocumentReader.ReadCredential(json);

        credential.Value.Length.Should().Be(3);
        credential.ToString().Should().NotContain("k-1");
        credential.ExpiresAt.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"value":""}""")]
    [InlineData("""{"value":null}""")]
    [InlineData("""{"value":"a\nb-secret"}""")]
    [InlineData("""{"token":"b-secret"}""")]
    [InlineData("b-secret")]
    public void ACredentialAnswerWithoutAUsableValue_IsAnError_ThatDoesNotRepeatIt(string json)
        => FluentActions.Invoking(() => AspDocumentReader.ReadCredential(json))
            .Should().Throw<AspDocumentException>().Which.ToString().Should().NotContain("b-secret");

    [Theory]
    [InlineData("""{"title":"Forbidden","detail":"Ask an admin.\u001b[2J"}""", "Ask an admin.[2J")]
    [InlineData("""{"title":"Forbidden"}""", "Forbidden")]
    [InlineData("<html>no</html>", null)]
    [InlineData("[1]", null)]
    [InlineData("", null)]
    public void TheDetailOfAnError_IsWhatThePersonSees(string body, string? expected)
        => AspDocumentReader.ProblemDetail(body).Should().Be(expected);
}

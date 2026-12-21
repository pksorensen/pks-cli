using FluentAssertions;
using PKS.Infrastructure.Services.Agent.Codex;
using Xunit;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>The one way a value or a name becomes TOML.</summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class CodexTomlTests
{
    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("a\"b\\c", "\"a\\\"b\\\\c\"")]
    [InlineData("a\nmodel = 1", "\"a\\nmodel = 1\"")]
    [InlineData("\t\r\b\f", "\"\\t\\r\\b\\f\"")]
    [InlineData("\u0000\u001b\u007f", "\"\\u0000\\u001B\\u007F\"")]
    [InlineData("a\u2028b\u0085", "\"a\\u2028b\\u0085\"")]
    [InlineData("æ € 日", "\"æ € 日\"")]
    public void AString_IsQuotedAndEveryControlCharacterEscaped(string value, string expected)
        => CodexToml.String(value).Should().Be(expected);

    [Fact]
    public void AHalfSurrogate_DoesNotReachTheFile()
        => CodexToml.String("a\ud800b").Should().Be("\"a\uFFFDb\"");

    [Theory]
    [InlineData("agentics-project", "mcp_servers.agentics-project")]
    [InlineData("a.b", "mcp_servers.\"a.b\"")]
    [InlineData("a\"]\n[x", "mcp_servers.\"a\\\"]\\n[x\"")]
    [InlineData("", "mcp_servers.\"\"")]
    public void ATableName_IsBareWhenItCanBe_AndQuotedOtherwise(string name, string expected)
        => CodexToml.Path("mcp_servers", name).Should().Be(expected);

    [Fact]
    public void RemovingATable_DoesNotTakeOneWhoseNameContainsADot()
    {
        const string toml = "[mcp_servers.a]\nurl = \"1\"\n\n[mcp_servers.\"a.b\"]\nurl = \"2\"\n\n[mcp_servers.a.tools.x]\nk = 1\n";

        CodexTomlEditor.RemoveTable(toml, "mcp_servers.a").Should().Be("[mcp_servers.\"a.b\"]\nurl = \"2\"\n\n");
        CodexTomlEditor.RemoveTable(toml, "mcp_servers.\"a.b\"").Should().Contain("[mcp_servers.a]").And.NotContain("\"2\"");
    }

    [Fact]
    public void AHeaderWithACommentAfterIt_IsStillAHeader()
    {
        // Missing it would delete the person's own table together with the one before it.
        const string toml = "[mcp_servers.a]\nurl = \"1\"\n\n[desktop] # mine\ntheme = \"dark\"\n";

        CodexTomlEditor.RemoveTable(toml, "mcp_servers.a").Should().Be("[desktop] # mine\ntheme = \"dark\"\n");
    }

    [Theory]
    [InlineData("[mcp_servers.github]\nurl = \"x\"\n", true)]
    [InlineData("[mcp_servers.\"github\"]\nbearer_token_env_var = \"T\"\n", true)]
    [InlineData("[mcp_servers.github.env_http_headers]\nX = \"T\"\n", true)]
    [InlineData("[mcp_servers]\ngithub = { url = \"x\" }\n", true)]
    [InlineData("[mcp_servers]\ngithub.url = \"x\"\n", true)]
    [InlineData("mcp_servers.github.bearer_token_env_var = \"T\"\n", true)]
    [InlineData("mcp_servers = { github = { url = \"x\" } }\n", true)]
    [InlineData("[mcp_servers.github.tools.search]\napproval_mode = \"approve\"\n", false)]
    [InlineData("[mcp_servers.other]\nurl = \"x\"\n", false)]
    [InlineData("[plugins.github]\nurl = \"x\"\n", false)]
    [InlineData("", false)]
    public void FindsAServerThePersonHasDefined_InEveryFormTomlHas(string toml, bool defined)
        => CodexTomlEditor.DefinesEntry(toml, "mcp_servers", "github").Should().Be(defined);
}

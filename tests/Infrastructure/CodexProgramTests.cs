using FluentAssertions;
using PKS.Infrastructure.Services.Agent.Codex;
using PKS.Infrastructure.Services.Security;
using Xunit;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// Where Codex is on a Windows machine, decided from a PATH and a set of files. Nothing here runs on
/// Windows: what is tested is which program would be started, and with which arguments.
/// </summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class CodexProgramTests
{
    private const string Npm = @"C:\Users\a person\AppData\Roaming\npm";
    private const string Node = @"C:\Program Files\nodejs";
    private const string Script = Npm + @"\node_modules\@openai\codex\bin\codex.js";

    /// <summary>What <c>npm i -g @openai/codex</c> leaves: a shell script, a cmd script, and the package.</summary>
    private static readonly string[] NpmInstall = [Npm + @"\codex", Npm + @"\codex.cmd", Npm + @"\codex.ps1", Script];

    private static CodexProgram Find(string path, string[] files, string? pathExt = ".COM;.EXE;.BAT;.CMD;.VBS;.JS")
        => CodexProgram.Find(windows: true, path, pathExt, f => files.Contains(f, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void AnNpmInstall_IsStartedThroughNode_AndNeverThroughAScript()
    {
        var command = Find($"{Npm};{Node}", [.. NpmInstall, Node + @"\node.exe"]);

        command.Problem.Should().BeNull();
        command.FileName.Should().Be(Node + @"\node.exe");
        command.Prefix.Should().Equal(Script);
    }

    [Fact]
    public void TheNodeBesideTheScript_ComesFirst_AsInNpmsOwn()
        => Find($"{Node};{Npm}", [.. NpmInstall, Node + @"\node.exe", Npm + @"\node.exe"]).FileName.Should().Be(Npm + @"\node.exe");

    [Fact]
    public void AnInstallInAProject_IsFoundFromItsBinFolder()
    {
        const string modules = @"D:\work\node_modules";
        var command = Find($@"{modules}\.bin;{Node}",
            [modules + @"\.bin\codex.cmd", modules + @"\@openai\codex\bin\codex.js", Node + @"\node.exe"]);

        command.Prefix.Should().Equal(modules + @"\@openai\codex\bin\codex.js");
    }

    [Fact]
    public void AnExecutable_IsStartedAsItIs()
    {
        var command = Find($"\"C:\\Tools\\\";{Npm}", [@"C:\Tools\codex.exe", .. NpmInstall]);

        command.FileName.Should().Be(@"C:\Tools\codex.exe");
        command.Prefix.Should().BeEmpty();
    }

    [Fact]
    public void TheShellScriptBesideIt_IsNotWhatWindowsCanStart()
        => Find($"{Npm};{Node}", [Npm + @"\codex", Script, Node + @"\node.exe"]).Problem.Should().Be(CodexProgram.Missing);

    [Fact]
    public void AScriptThatLeadsNowhere_IsPassedOver_ForAnExecutableFurtherOn()
        => Find($@"{Npm};C:\Tools", [Npm + @"\codex.cmd", @"C:\Tools\codex.exe"]).FileName.Should().Be(@"C:\Tools\codex.exe");

    [Theory]
    [InlineData(true, "node.exe")]
    [InlineData(false, "program that starts")]
    public void AnInstallThatCannotBeStarted_IsNotReportedAsMissing(bool withScript, string says)
    {
        var command = Find(Npm, withScript ? NpmInstall : [Npm + @"\codex.cmd"]);

        command.FileName.Should().BeNull();
        command.Problem.Should().Contain("Codex is installed as").And.Contain(says);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("")]
    [InlineData(@"tools")]
    [InlineData(@"C:tools")]
    public void AFolderThatDependsOnWhereOneStands_IsNotSearched(string folder)
        => CodexProgram.Find(windows: true, folder, null, _ => true).Problem.Should().Be(CodexProgram.Missing);

    [Fact]
    public void WithoutPathExt_TheUsualOnesAreTried()
        => Find($"{Npm};{Node}", [.. NpmInstall, Node + @"\node.exe"], pathExt: null).Prefix.Should().Equal(Script);

    [Fact]
    public void ElsewhereThanOnWindows_TheSystemFindsIt()
        => CodexProgram.Find(windows: false, "/usr/bin", null, _ => false).Should().BeEquivalentTo(new CodexProgram("codex", [], null));

    [Fact]
    public void ThePersonsArguments_ArePassedOneByOne_AndTheKeyIsNotAmongThem()
    {
        var command = Find($"{Npm};{Node}", [.. NpmInstall, Node + @"\node.exe"]);
        const string nasty = "a & calc.exe \"%PATH%\" ^| b";

        var start = CodexLauncher.BuildStartInfo(command, "example-a", ["exec", nasty], "PKS_ASP_X", SecretValue.From("the-key"));

        start.UseShellExecute.Should().BeFalse();
        start.Arguments.Should().BeEmpty();
        start.ArgumentList.Should().Equal(Script, "-p", "example-a", "exec", nasty);
        start.Environment["PKS_ASP_X"].Should().Be("the-key");
    }
}

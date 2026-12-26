using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure.Services.Runner.Threads;
using Xunit;
using static PKS.CLI.Tests.Services.Runner.Threads.ThreadLaneFixture;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>The command itself, as a process that can be killed.</summary>
[SupportedOSPlatform("linux")]
[Trait("Category", "Integration")]
[Trait("Speed", "Slow")]
public class ThreadLaneProcessTests
{
    [Fact]
    public async Task Workers_survive_kill_9_and_ctrl_c_and_the_next_runner_reports_how_they_ended()
    {
        using var f = new ThreadLaneFixture(awakeLimit: 1);
        // A container whose whole disk is its own layer has nowhere a state folder may live.
        if (ThreadLaneMachine.RefuseStateFolder(f.StateDir) is not null) return;

        using var first = StartRunner(f, out _);
        var hostId = await HostIdAsync(f);
        f.Platform.Queue("a", "poul/one", hostId, Thread(1));
        await Until(() => f.Workers(1).Count == 1 && f.Platform.Find("a").Status == "in_progress", "the worker");
        first.Kill();
        await first.WaitForExitAsync();
        f.LivingWorkers(1).Should().HaveCount(1);

        using var second = StartRunner(f, out var output);
        await Until(() => output().Contains("taken over"), "the adoption");
        f.Platform.Queue("b", "poul/two", hostId, Thread(2));
        await Task.Delay(TimeSpan.FromSeconds(4));
        f.Platform.Claimed.Should().Equal(["a"], "the adopted worker still holds the only slot");

        f.Finish(1, 14);
        await Until(() => f.Workers(2).Count == 1, "the second wake");
        f.Platform.Find("a").Result!["completionReason"]!.GetValue<string>().Should().Be("generation_replaced");
        f.Platform.Find("a").Result!["exitCode"]!.GetValue<int>().Should().Be(14);
        f.Workers(1).Should().HaveCount(1, "it was adopted, not started again");

        var clock = Stopwatch.StartNew();
        using (var interrupt = Process.Start("kill", ["-INT", second.Id.ToString()])) await interrupt.WaitForExitAsync();
        await second.WaitForExitAsync();
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        second.ExitCode.Should().Be(0);
        f.LivingWorkers(2).Should().HaveCount(1);
        f.Platform.Find("b").Result.Should().BeNull();
        f.Read("env", 2).Should().NotContain("a-user-credential");
        output().Should().NotContain(FakeThreadPlatform.ThreadToken).And.NotContain("runner-token");
    }

    [Fact]
    public async Task A_state_folder_in_memory_is_refused_before_anything_is_written()
    {
        using var f = new ThreadLaneFixture();
        var memory = $"/dev/shm/pks-threads-{Guid.NewGuid():N}";
        using var runner = StartRunner(f, out var output, state: memory);
        await runner.WaitForExitAsync();

        runner.ExitCode.Should().Be(1);
        output().Should().Contain("in memory");
        Directory.Exists(memory).Should().BeFalse();
        f.Platform.Calls.Should().BeEmpty();
    }

    private static async Task<string> HostIdAsync(ThreadLaneFixture f)
    {
        await Until(() => f.Platform.CallsTo("threads/hosts").Count > 0, "the host report");
        return (string)JsonNode.Parse(f.Platform.CallsTo("threads/hosts")[0].Body)!["hostId"]!;
    }

    private static Process StartRunner(ThreadLaneFixture f, out Func<string> output, string? state = null)
    {
        var start = new ProcessStartInfo("dotnet",
        [
            typeof(AgenticsRunnerRunCommand).Assembly.Location, "agentics", "runner", "run", "--threads",
            "--state", state ?? f.StateDir, "--policy", f.PolicyFile, "--vibecast-binary", f.Binary, "--polling-interval", "1",
        ])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["HOME"] = Directory.CreateDirectory(Path.Combine(f.Root, "home")).FullName;
        start.Environment["AGENTICS_REGISTRATION_TOKEN"] = "a-user-credential";

        var process = Process.Start(start)!;
        var text = new System.Text.StringBuilder();
        void Keep(object _, DataReceivedEventArgs e) { lock (text) text.AppendLine(e.Data); }
        process.OutputDataReceived += Keep;
        process.ErrorDataReceived += Keep;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        output = () => { lock (text) return text.ToString(); };
        return process;
    }
}

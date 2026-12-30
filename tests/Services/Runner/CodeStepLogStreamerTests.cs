using System.Collections.Concurrent;
using FluentAssertions;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>
/// <see cref="CodeStepLogStreamer"/>: a code step's output reaches the job's build log while the step
/// runs -- flushed by size and by time, capped, and never in the step's way when the platform fails.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class CodeStepLogStreamerTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

    private sealed class Sink
    {
        public ConcurrentQueue<string> Chunks { get; } = new();
        public string All => string.Concat(Chunks);
        public Task Post(string chunk, CancellationToken _) { Chunks.Enqueue(chunk); return Task.CompletedTask; }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        condition().Should().BeTrue();
    }

    [Fact]
    public async Task SmallOutput_WaitsForTheInterval_NotPostedPerLine()
    {
        var sink = new Sink();
        await using var streamer = new CodeStepLogStreamer(sink.Post, flushChars: 1000, flushInterval: Long);
        streamer.Start();

        streamer.Append("venter: checks\n");
        streamer.Append("venter: checks\n");
        await Task.Delay(100);

        sink.Chunks.Should().BeEmpty();
        await streamer.CompleteAsync();
        sink.Chunks.Should().Equal("venter: checks\nventer: checks\n");
    }

    [Fact]
    public async Task ReachingTheSizeThreshold_FlushesWithoutWaitingForTheInterval()
    {
        var sink = new Sink();
        await using var streamer = new CodeStepLogStreamer(sink.Post, flushChars: 10, flushInterval: Long);
        streamer.Start();

        streamer.Append("0123456789AB");

        await WaitForAsync(() => sink.Chunks.Count == 1);
        sink.Chunks.Single().Should().Be("0123456789AB");
    }

    [Fact]
    public async Task TheInterval_FlushesWhatIsWaiting()
    {
        var sink = new Sink();
        await using var streamer = new CodeStepLogStreamer(sink.Post, flushChars: 1000, flushInterval: TimeSpan.FromMilliseconds(50));
        streamer.Start();

        streamer.Append("venter: 1\n");
        await WaitForAsync(() => sink.All == "venter: 1\n");
        streamer.Append("venter: 2\n");
        await WaitForAsync(() => sink.All == "venter: 1\nventer: 2\n");
        sink.Chunks.Should().HaveCount(2);
    }

    [Fact]
    public async Task Complete_PostsTheRest_EvenWithoutStart()
    {
        var sink = new Sink();
        var streamer = new CodeStepLogStreamer(sink.Post, flushInterval: Long);
        streamer.Append("exit soon\n");

        await streamer.DisposeAsync();

        sink.All.Should().Be("exit soon\n");
    }

    [Fact]
    public async Task PastTheCap_OneMarker_ThenNothing()
    {
        var sink = new Sink();
        await using var streamer = new CodeStepLogStreamer(sink.Post, maxTotalChars: 10, flushInterval: Long);

        streamer.Append("12345678");
        streamer.Append("abcdef");
        streamer.Append("more");
        streamer.Append("and more");
        await streamer.CompleteAsync();

        sink.All.Should().Be("12345678ab" + CodeStepLogStreamer.TruncatedMarker);
        streamer.Truncated.Should().BeTrue();
        streamer.AcceptedChars.Should().Be(10);
    }

    [Fact]
    public async Task OutputThatFitsExactly_IsNotMarkedTruncated()
    {
        var sink = new Sink();
        await using var streamer = new CodeStepLogStreamer(sink.Post, maxTotalChars: 4, flushInterval: Long);

        streamer.Append("abcd");
        await streamer.CompleteAsync();

        sink.All.Should().Be("abcd");
        streamer.Truncated.Should().BeFalse();
    }

    [Fact]
    public async Task AFailingPost_DropsItsChunk_ReportsIt_AndTheNextOneStillGoesOut()
    {
        var sink = new Sink();
        var failures = new ConcurrentQueue<string>();
        var calls = 0;
        await using var streamer = new CodeStepLogStreamer(
            (chunk, ct) => Interlocked.Increment(ref calls) == 1
                ? throw new HttpRequestException("POST logs returned 503")
                : sink.Post(chunk, ct),
            failures.Enqueue,
            flushInterval: Long);

        streamer.Append("lost\n");
        await streamer.FlushAsync();
        streamer.Append("kept\n");
        await streamer.FlushAsync();

        sink.All.Should().Be("kept\n");
        failures.Should().ContainSingle().Which.Should().Contain("503");
    }

    [Fact]
    public async Task AHangingPost_NeitherBlocksAppend_NorHoldsCompletePastTheTimeout()
    {
        var never = new TaskCompletionSource();
        var failures = new ConcurrentQueue<string>();
        var streamer = new CodeStepLogStreamer(
            (_, _) => never.Task, failures.Enqueue,
            flushChars: 1, flushInterval: Long, postTimeout: TimeSpan.FromMilliseconds(200));
        streamer.Start();

        var appending = Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++) streamer.Append("line\n");
        });
        (await Task.WhenAny(appending, Task.Delay(2000))).Should().BeSameAs(appending);

        var completing = streamer.CompleteAsync();
        (await Task.WhenAny(completing, Task.Delay(3000))).Should().BeSameAs(completing);
        failures.Should().NotBeEmpty().And.AllBe("timed out");
        await streamer.DisposeAsync();
    }
}

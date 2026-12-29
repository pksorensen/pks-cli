using System.Diagnostics;
using System.Net;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>A job whose runner stopped before reporting it must not keep its task waiting for ever.</summary>
[Trait("Category", "Core")]
public sealed class JobNotesTests : IDisposable
{
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "job-notes", Guid.NewGuid().ToString("N"));
    private readonly List<string> _requests = [];
    private string _status = "in_progress";
    private HttpStatusCode _get = HttpStatusCode.OK, _patch = HttpStatusCode.OK;

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private Task<IReadOnlyList<string>> ReportAsync() =>
        new JobNotes(_directory).ReportLeftBehindAsync(new HttpClient(new Server(this)), "https://platform.test/api", StopAsync, default);

    private Task StopAsync(string task)
    {
        _requests.Add($"STOP {task}");

        return Task.CompletedTask;
    }

    private bool HasNote => Directory.Exists(_directory) && Directory.GetFiles(_directory).Length > 0;

    [Fact]
    public async Task A_job_left_behind_is_reported_once_as_cancelled()
    {
        new JobNotes(_directory).Claimed("job-1", "run-1");

        Assert.Equal(["job-1"], await ReportAsync());
        Assert.Contains("\"conclusion\":\"cancelled\"", Assert.Single(_requests, r => r.StartsWith("PATCH https://platform.test/api/runs/run-1/jobs/job-1", StringComparison.Ordinal)));
        Assert.Empty(await ReportAsync());
    }

    [Fact]
    public async Task A_job_this_runner_still_works_on_is_left_alone()
    {
        var notes = new JobNotes(_directory);
        notes.Claimed("job-1", "run-1");

        Assert.Empty(await notes.ReportLeftBehindAsync(new HttpClient(new Server(this)), "https://platform.test/api", StopAsync, default, id => id == "job-1"));
        Assert.Empty(_requests);
        Assert.True(HasNote);
    }

    [Fact]
    public async Task A_job_that_was_reported_is_left_alone()
    {
        var notes = new JobNotes(_directory);
        notes.Claimed("job-1", "run-1");
        notes.Ended("job-1");

        Assert.Empty(await ReportAsync());
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task A_job_the_platform_already_ended_is_not_reported_again()
    {
        new JobNotes(_directory).Claimed("job-1", "run-1");
        _status = "completed";

        Assert.Empty(await ReportAsync());
        Assert.DoesNotContain(_requests, r => r.StartsWith("PATCH", StringComparison.Ordinal));
        Assert.False(HasNote);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.OK)]
    public async Task While_the_platform_is_away_the_note_stays(HttpStatusCode get, HttpStatusCode patch)
    {
        new JobNotes(_directory).Claimed("job-1", "run-1");
        (_get, _patch) = (get, patch);
        Assert.Empty(await ReportAsync());
        Assert.True(HasNote);

        (_get, _patch) = (HttpStatusCode.OK, HttpStatusCode.OK);
        Assert.Equal(["job-1"], await ReportAsync());
    }

    [Fact]
    public async Task A_job_of_another_live_runner_is_not_touched_until_that_runner_is_gone()
    {
        if (!OperatingSystem.IsLinux()) return;
        new JobNotes(_directory).Claimed("job-1", "run-1");
        using var other = Process.Start("sleep", "60");
        try
        {
            var file = Directory.GetFiles(_directory).Single();
            await File.WriteAllTextAsync(file, $$"""{"JobId":"job-1","RunId":"run-1","ProcessId":{{other.Id}},"ProcessStart":"{{other.StartTime.ToUniversalTime():O}}","TaskId":"task-1"}""");
            Assert.Empty(await ReportAsync());
            Assert.True(HasNote);
        }
        finally
        {
            other.Kill();
            await other.WaitForExitAsync();
        }
        Assert.Equal(["job-1"], await ReportAsync());
        Assert.Equal(["GET", "STOP", "PATCH"], _requests.Select(r => r.Split(' ')[0]));
    }

    private sealed class Server(JobNotesTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            test._requests.Add($"{request.Method} {request.RequestUri} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken))}");

            return request.Method == HttpMethod.Get
                ? new HttpResponseMessage(test._get) { Content = new StringContent($$"""{"status":"{{test._status}}"}""") }
                : new HttpResponseMessage(test._patch);
        }
    }
}

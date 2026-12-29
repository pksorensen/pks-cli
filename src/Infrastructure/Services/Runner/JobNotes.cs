using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// A note on disk for each job this runner has claimed and not yet reported as ended. A runner that is
/// killed or restarted in the middle of a job never reports it, and the platform cannot tell: the same
/// runner keeps polling, so the job looks alive and its task never moves again. A note that is still
/// there while the runner has nothing to do is such a job, and it is reported then.
/// </summary>
public sealed class JobNotes(string directory)
{
    private sealed record Note(string JobId, string RunId, int ProcessId, DateTime ProcessStart, string? TaskId = null);

    /// <summary>One folder per registration: its token is the only one that may report the job.</summary>
    public static JobNotes For(string registrationId) => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pks-cli", "agentics-jobs", Path.GetFileName(registrationId)));

    private string PathOf(string jobId) => Path.Combine(directory, Path.GetFileName(jobId) + ".json");

    public void Claimed(string jobId, string runId, string? taskId = null)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var self = Process.GetCurrentProcess();
            File.WriteAllText(PathOf(jobId), JsonSerializer.Serialize(new Note(jobId, runId, self.Id, self.StartTime.ToUniversalTime(), taskId)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The job matters more than the note about it.
        }
    }

    public void Ended(string jobId)
    {
        try { File.Delete(PathOf(jobId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Reports what is left behind and returns those jobs. What the platform did not answer is
    /// tried again on the next call. <paramref name="isRunning"/> names the jobs this process still works on.
    /// <paramref name="stopTask"/> stops the agent of a task: it goes on without its runner, and the job
    /// that takes over would then do the same work beside it.</summary>
    public async Task<IReadOnlyList<string>> ReportLeftBehindAsync(HttpClient client, string baseUrl, Func<string, Task> stopTask, CancellationToken ct, Func<string, bool>? isRunning = null)
    {
        var reported = new List<string>();
        if (!Directory.Exists(directory)) return reported;
        foreach (var file in Directory.GetFiles(directory, "*.json"))
        {
            Note? note = null;
            try { note = JsonSerializer.Deserialize<Note>(await File.ReadAllTextAsync(file, ct)); }
            catch (JsonException) { }
            catch (IOException) { continue; }
            if (note is null)
            {
                Ended(Path.GetFileNameWithoutExtension(file));
                continue;
            }
            if (IsAnotherLiveRunner(note) || isRunning?.Invoke(note.JobId) == true) continue;

            var url = $"{baseUrl}/runs/{note.RunId}/jobs/{note.JobId}";
            try
            {
                // Reporting an ended job once more would move its task a second time.
                using var current = await client.GetAsync(url, ct);
                if (IsNoAnswer(current.StatusCode)) continue;
                if (current.IsSuccessStatusCode && !IsCompleted(await current.Content.ReadFromJsonAsync<JsonElement>(ct)))
                {
                    if (note.TaskId is not null && note.ProcessId != Environment.ProcessId) await stopTask(note.TaskId);
                    using var response = await client.PatchAsJsonAsync(url, new
                    {
                        status = "completed",
                        conclusion = "cancelled",
                        logs = "The runner stopped before it could report how the job ended.",
                    }, ct);
                    if (IsNoAnswer(response.StatusCode)) continue;
                    if (response.IsSuccessStatusCode) reported.Add(note.JobId);
                }
                Ended(note.JobId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException) { }
        }

        return reported;
    }

    private static bool IsCompleted(JsonElement job) =>
        job.ValueKind == JsonValueKind.Object && job.TryGetProperty("status", out var status) && status.ValueEquals("completed");

    /// <summary>A refused token says nothing about the job: it may work again after a new registration.</summary>
    private static bool IsNoAnswer(HttpStatusCode code) =>
        (int)code >= 500 || code is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout;

    /// <summary>Two runners on one registration share the folder, and the other one's job is still running.</summary>
    private static bool IsAnotherLiveRunner(Note note)
    {
        if (note.ProcessId == Environment.ProcessId) return false;
        try
        {
            using var process = Process.GetProcessById(note.ProcessId);

            return Math.Abs((process.StartTime.ToUniversalTime() - note.ProcessStart).TotalSeconds) < 2;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

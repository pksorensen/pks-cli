namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// The thread turns a runner works on now. A task has at most one: the next turn uses the same container
/// and socket folders, and the platform queues it as soon as the last one is reported, which is before
/// the runner has cleaned up after it.
/// </summary>
public sealed class ThreadTurnSlots(int limit)
{
    private readonly Dictionary<string, string?> _taskByJob = new(StringComparer.Ordinal);

    public bool IsFull { get { lock (_taskByJob) return _taskByJob.Count >= limit; } }

    public bool IsRunning(string jobId) { lock (_taskByJob) return _taskByJob.ContainsKey(jobId); }

    public bool TryTake(string jobId, string? taskId)
    {
        lock (_taskByJob)
        {
            if (_taskByJob.Count >= limit || _taskByJob.ContainsKey(jobId)) return false;
            if (taskId is not null && _taskByJob.ContainsValue(taskId)) return false;
            _taskByJob.Add(jobId, taskId);

            return true;
        }
    }

    public void Release(string jobId) { lock (_taskByJob) _taskByJob.Remove(jobId); }
}

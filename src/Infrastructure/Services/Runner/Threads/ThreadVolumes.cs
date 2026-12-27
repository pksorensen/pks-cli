namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>How the container and the volume of a thread on an ordinary runner are recognised.
/// Everything that cleans up docker leaves whatever carries the label alone.</summary>
public static class ThreadVolumes
{
    /// <summary>On the container and on its volume. The value is the thread id.</summary>
    public const string Label = "pks.agentics.thread";

    /// <summary>On the container: the host id of the runner the thread lives on.</summary>
    public const string HostLabel = "pks.agentics.thread-host";

    /// <summary>On the container: <c>hosted</c> or <c>external</c>, where its repository is.</summary>
    public const string SourceLabel = "pks.agentics.thread-source";

    public const string NamePrefix = "pks-thread-";

    /// <summary>The runner's and vibecast's own files, next to the repository.</summary>
    public const string PrivateFolder = "/workspaces/.pks-thread";

    public static string NameFor(string threadId) => NamePrefix + threadId;
}

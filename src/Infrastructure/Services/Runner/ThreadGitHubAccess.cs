using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// How a runner's threads reach a project on GitHub. It is the runner owner's choice, saved with the
/// registration and changed with <c>pks agentics runner github-access</c>.
/// </summary>
public static class ThreadGitHubAccess
{
    /// <summary>The GitHub login the runner's jobs use. Also what a runner without a choice does.</summary>
    public const string Shared = "shared";

    /// <summary>A GitHub App of the runner owner's own: an hour-long token for one repository.</summary>
    public const string OwnApp = "own-app";

    /// <summary>
    /// Tells the platform that this runner's threads never get the login its jobs use. A runner that
    /// does not say it shares that login, which is also what older ones do.
    /// </summary>
    public const string AppCapability = "threads-github-app:v1";

    /// <summary>A value nobody knows counts as the narrow choice. It can only come from an edited file.</summary>
    public static bool IsOwnApp(AgenticsRunnerRegistration registration) =>
        registration.ThreadGitHubAccess is { } choice && !choice.Equals(Shared, StringComparison.OrdinalIgnoreCase);

    /// <summary>The saved spelling of what somebody typed, or null when it is not a choice.</summary>
    public static string? Parse(string value) =>
        new[] { Shared, OwnApp }.FirstOrDefault(c => c.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>What the choice means, in one line.</summary>
    public static string Explain(bool ownApp) => ownApp
        ? "Threads only use a GitHub App of your own: an hour-long token for the project's repository, never this runner's GitHub login."
        : "Threads use the same GitHub login as this runner's jobs. Whoever can write in the project's threads can have the agent use everything that login reaches.";

    /// <summary>Why a thread on GitHub cannot run, when the runner is set to its own App and that does not work.</summary>
    public static string Refusal(AgenticsRunnerRegistration registration, string reason) =>
        $"threads here only use the runner's own GitHub App, and {reason}. To use the runner's GitHub login instead, run "
        + $"'pks agentics runner github-access {registration.Owner}/{registration.Project} --use {Shared}' on its machine and restart it";

    /// <summary>The reason of a runner that never got as far as looking for the App.</summary>
    public const string NoApp = "it has none";
}

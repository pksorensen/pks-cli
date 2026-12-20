using Spectre.Console;

namespace PKS.Commands.Runner;

/// <summary>
/// Whether a runner's startup gates can ask a question at all.
/// </summary>
internal static class RunnerPrompting
{
    /// <summary>
    /// Two signals, not one. The console profile's <c>Interactive</c> capability comes from
    /// <c>Environment.UserInteractive</c>, which is hardcoded <c>true</c> on Unix — a service unit
    /// would look interactive and the runner would block on a prompt nobody can see. <c>stdin</c>
    /// not being a terminal is the signal that actually distinguishes them.
    ///
    /// <para>It has to be a branch rather than a try/catch around <c>Confirm</c>: Spectre throws
    /// when the console cannot read a key, and swallowing that would silently turn every gate that
    /// depends on it into "do nothing".</para>
    /// </summary>
    public static bool CanPrompt(IAnsiConsole console) =>
        console.Profile.Capabilities.Interactive && !InputRedirected();

    /// <summary>
    /// Whether stdin is redirected. A seam for tests, whose own stdin is always redirected and so
    /// could never show what happens on a real terminal such as a tmux pane.
    /// </summary>
    internal static Func<bool> InputRedirected { get; set; } = () => System.Console.IsInputRedirected;
}

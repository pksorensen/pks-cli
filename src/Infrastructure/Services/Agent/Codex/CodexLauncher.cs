using System.ComponentModel;
using System.Diagnostics;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Agent.Codex;

/// <param name="ExitCode">Codex' own exit code.</param>
/// <param name="Problem">Why nothing was started, or null when it was.</param>
public sealed record CodexLaunchResult(int ExitCode, string? Problem = null);

/// <summary>Starts Codex with a connected profile.</summary>
public interface ICodexLauncher
{
    /// <param name="variable">The variable the profile reads its key from. Null when it needs none.</param>
    Task<CodexLaunchResult> LaunchAsync(
        string ns, IReadOnlyList<string> arguments, string? variable, SecretValue value, CancellationToken ct = default);
}

/// <summary>
/// The value goes into the environment of the process that is started and nowhere else: not into a
/// file, not into this process, and not on the command line, which every user of the machine can read.
/// </summary>
public sealed class CodexLauncher : ICodexLauncher
{
    public async Task<CodexLaunchResult> LaunchAsync(
        string ns, IReadOnlyList<string> arguments, string? variable, SecretValue value, CancellationToken ct = default)
    {
        var command = CodexProgram.Find(OperatingSystem.IsWindows(),
            Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("PATHEXT"), File.Exists);
        if (command.Problem is { } problem) return new CodexLaunchResult(127, problem);

        try
        {
            using var process = Process.Start(BuildStartInfo(command, ns, arguments, variable, value))!;
            await process.WaitForExitAsync(ct);

            return new CodexLaunchResult(process.ExitCode);
        }
        catch (Win32Exception ex)
        {
            // 2 is "no such file" on Windows and elsewhere. Anything else was found and would not start.
            return new CodexLaunchResult(127, ex.NativeErrorCode == 2
                ? CodexProgram.Missing
                : $"Could not start {command.FileName}: {ex.Message}");
        }
    }

    internal static ProcessStartInfo BuildStartInfo(
        CodexProgram command, string ns, IReadOnlyList<string> arguments, string? variable, SecretValue value)
    {
        // The list and never one string: the runtime quotes each entry for the program that gets it.
        var start = new ProcessStartInfo(command.FileName!) { UseShellExecute = false };
        foreach (var argument in command.Prefix) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("-p");
        start.ArgumentList.Add(ns);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        // Another profile's key has no business in this one's process, where a server of this
        // platform's could be the thing that reads the environment.
        foreach (var name in start.Environment.Keys
                     .Where(k => k.StartsWith(CodexProfileApplier.EnvVarPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);

        if (variable is not null) SecretSink.SetEnvironmentVariable(start, variable, value);

        return start;
    }
}

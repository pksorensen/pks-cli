using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Oidc;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Ai;

/// <summary>
/// <c>pks ai codex open</c>: Codex Desktop for one project, in its own CODEX_HOME and its own
/// app profile, in a clean work folder. Several projects open side by side; the person's own
/// <c>~/.codex</c> and their own ChatGPT are not touched. See <see cref="AiCodexOpen"/> for the
/// measured facts it rests on.
/// </summary>
[Description("Open Codex Desktop for a project in a home and folder of its own (side by side with others)")]
public sealed class AiCodexOpenCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiCodexOpenCommand.Settings>(console, oidc, device)
{
    public sealed class Settings : AiSettings
    {
        [CommandOption("--project <ID>")]
        [Description("Project id (default: the project you created last)")]
        public string? Project { get; set; }

        [CommandOption("--app <APP>")]
        [Description("App id whose key Codex uses (default: codex)")]
        public string App { get; set; } = "codex";

        [CommandOption("--model <ROLE>")]
        [Description("Model role Codex sends (default: code)")]
        public string Model { get; set; } = "code";

        [CommandOption("--folder <PATH>")]
        [Description("Work folder (default: a new one, ~/<platform>/<project>-<time>)")]
        public string? Folder { get; set; }

        [CommandOption("--fresh")]
        [Description("A new Codex home too, so no earlier sessions of this project are listed")]
        public bool Fresh { get; set; }

        [CommandOption("--no-mcp")]
        [Description("Do not write the platform's MCP server into the home")]
        public bool NoMcp { get; set; }

        [CommandOption("--plan")]
        [Description("Print what would be written and started, and do nothing")]
        public bool PlanOnly { get; set; }
    }

    protected override async Task<int> RunAsync(Settings settings)
    {
        var session = await OpenSessionAsync(settings);
        var project = settings.Project
            ?? session.Cache.Read(session.PlatformId)?["defaults"]?["project"]?.GetValue<string>()
            ?? throw new AiCliException(AiExit.Usage,
                "Which project? Pass --project, or create one first: pks ai project create \"<name>\"");
        if (!AiSlug.IsValidId(project))
            throw new AiCliException(AiExit.Usage, $"'{project}' is not a valid project id.");

        var plan = AiCodexOpen.Plan(session.Cache.Home,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            session.Discovery.Name, project, settings.Folder, settings.Fresh, DateTime.Now, OperatingSystem.IsWindows());

        if (settings.PlanOnly)
        {
            Print(plan, settings.Json, null, launched: false);
            return AiExit.Ok;
        }

        var b = await AiBinding.EnsureAsync(session, project, settings.App, "dev", "pks ai codex open", registerIfMissing: true);
        if (!b.Roles.Contains(settings.Model))
            throw new AiCliException(AiExit.GrantNotActive,
                $"The model role '{settings.Model}' is not granted to {b.Project}/{b.App} (granted: {string.Join(", ", b.Roles)}).",
                $"Ask for it: pks ai project create \"{b.Project}\" --id {b.Project} --app {b.App} --role chat --role {settings.Model}");

        Directory.CreateDirectory(plan.CodexHome);
        Directory.CreateDirectory(plan.UserDataDir);
        Directory.CreateDirectory(plan.Folder);

        var w = await AiCodexWriter.WriteAsync(session, Http, b, settings.Model, makeDefault: true, settings.NoMcp, plan.CodexHome);
        var current = await File.ReadAllTextAsync(w.ConfigPath);
        var hardened = AiCodexOpen.Harden(current, plan.Folder);
        if (hardened != current)
        {
            var tmp = w.ConfigPath + ".tmp";
            await File.WriteAllTextAsync(tmp, hardened, new System.Text.UTF8Encoding(false));
            File.Move(tmp, w.ConfigPath, overwrite: true);
        }

        LinkPackages(plan);

        var launched = false;
        if (plan.Windows)
        {
            EndSameProfile(plan);
            launched = Launch(plan, b.Key);
        }
        Print(plan, settings.Json, w.EnvPath, launched);
        return launched || !plan.Windows ? AiExit.Ok : AiExit.Error;
    }

    private static void Print(AiCodexOpenPlan p, bool json, string? envPath, bool launched)
    {
        if (json)
        {
            PrintJson(new JsonObject
            {
                ["project"] = p.Project,
                ["codexHome"] = p.CodexHome,
                ["userDataDir"] = p.UserDataDir,
                ["folder"] = p.Folder,
                ["envKey"] = p.EnvKey,
                ["start"] = p.Windows ? p.CommandLine : null,
                ["packages"] = p.PackagesTarget,
                ["launched"] = launched,
            });
            return;
        }
        Row("Project", p.Project, 10);
        Row("Home", p.CodexHome, 10);
        Row("Profile", p.UserDataDir, 10);
        Row("Folder", p.Folder, 10);
        if (p.Windows)
        {
            Row("Start", p.CommandLine + (launched ? "" : "  (not started)"), 10);
            if (launched) Line($"Codex opened for {p.Project}. Open folder: {p.Folder}");
        }
        else
        {
            Line("Codex Desktop is started only on Windows here. In a terminal:");
            Line(AiCodexOpen.PosixCommand(p, envPath ?? "$PKS_AI_HOME/env.sh"));
        }
    }

    /// <summary>
    /// <c>packages</c> → the shared <c>~/.codex/packages</c>: a fresh home otherwise installs its own
    /// copy of the app-server package (~540 MB; ~3 MB with the link). Best effort.
    /// </summary>
    private static void LinkPackages(AiCodexOpenPlan p)
    {
        if (!Directory.Exists(p.PackagesTarget) || Directory.Exists(p.PackagesLink) || File.Exists(p.PackagesLink)) return;
        try
        {
            if (p.Windows)
            {
                // A junction needs no admin rights or developer mode, unlike a directory symlink.
                var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in new[] { "/c", "mklink", "/J", p.PackagesLink, p.PackagesTarget }) info.ArgumentList.Add(a);
                using var proc = Process.Start(info);
                proc?.WaitForExit(10_000);
            }
            else
            {
                Directory.CreateSymbolicLink(p.PackagesLink, p.PackagesTarget);
            }
        }
        catch (Exception ex)
        {
            System.Console.Error.WriteLine($"packages link failed, the home will fetch its own: {ex.Message}");
        }
    }

    /// <summary>Ends only ChatGPT processes started with THIS project's user-data-dir.</summary>
    private static void EndSameProfile(AiCodexOpenPlan p)
    {
        try
        {
            var escaped = p.UserDataDir.Replace("'", "''");
            var script = "Get-CimInstance Win32_Process -Filter \"Name='ChatGPT.exe'\" | " +
                $"Where-Object {{ $_.CommandLine -and $_.CommandLine.Contains('{escaped}') }} | " +
                "ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }";
            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) info.ArgumentList.Add(a);
            using var proc = Process.Start(info);
            proc?.WaitForExit(15_000);
            Thread.Sleep(500);
        }
        catch (Exception ex)
        {
            System.Console.Error.WriteLine($"could not check for an open window of {p.Project}: {ex.Message}");
        }
    }

    /// <summary>
    /// ShellExecute of the alias, with CODEX_HOME and the key set on this process for the moment
    /// of the start (the child inherits this process's block) and restored right after. Never a
    /// user-level variable, which would persist and reach every other window.
    /// </summary>
    private static bool Launch(AiCodexOpenPlan p, string key)
    {
        var oldHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        var oldKey = Environment.GetEnvironmentVariable(p.EnvKey);
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", p.CodexHome);
            Environment.SetEnvironmentVariable(p.EnvKey, key);
            var info = new ProcessStartInfo(p.Exe) { UseShellExecute = true, WorkingDirectory = p.Folder };
            foreach (var a in p.Args) info.ArgumentList.Add(a);
            Process.Start(info);
            Thread.Sleep(3000);
            return true;
        }
        catch (Exception ex)
        {
            System.Console.Error.WriteLine($"could not start {p.Exe}: {ex.Message}");
            System.Console.Error.WriteLine("Is the ChatGPT app with Codex installed (Microsoft Store)?");
            return false;
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", oldHome);
            Environment.SetEnvironmentVariable(p.EnvKey, oldKey);
        }
    }
}

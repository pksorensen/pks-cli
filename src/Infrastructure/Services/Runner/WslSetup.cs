using System.ComponentModel;
using System.Diagnostics;
using PKS.Infrastructure.Services.Machine;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>Which container engine the WSL runner uses.</summary>
public enum ContainerEngine
{
    /// <summary>Docker Engine inside the Ubuntu distro. Free, no Docker Desktop.</summary>
    Engine,
    /// <summary>Podman with its docker-compatible CLI inside the Ubuntu distro.</summary>
    Podman,
    /// <summary>Docker Desktop on Windows, reached through its WSL integration.</summary>
    DockerDesktop,
}

/// <summary>Runs wsl.exe. Captured output is UTF-8 because of WSL_UTF8=1; wsl.exe writes UTF-16LE otherwise.</summary>
internal interface IWslShell
{
    Task<(int Exit, string Output)> RunAsync(params string[] args);
    Task<int> RunInteractiveAsync(string file, params string[] args);
}

internal sealed class WslShell : IWslShell
{
    private static ProcessStartInfo Start(string file, string[] args)
    {
        var start = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["WSL_UTF8"] = "1";
        return start;
    }

    public async Task<(int Exit, string Output)> RunAsync(params string[] args)
    {
        var start = Start("wsl.exe", args);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        // Closed stdin: the stub wsl.exe of a machine without WSL may wait for a key press.
        start.RedirectStandardInput = true;
        start.CreateNoWindow = true;
        try
        {
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return (-3, "wsl.exe did not answer within 60 seconds");
            }
            return (process.ExitCode, ((await output) + (await error)).Replace("\0", ""));
        }
        catch (Win32Exception)
        {
            return (-2, "wsl.exe not found");
        }
    }

    public Task<int> RunInteractiveAsync(string file, params string[] args) =>
        ProcessRunner.RunInteractiveAsync(Start(file, args), CancellationToken.None);
}

/// <summary>What the Ubuntu distro already has.</summary>
internal sealed record WslState(
    bool Wsl,
    bool Current,
    bool Distro,
    string? User = null,
    bool Systemd = false,
    bool Docker = false,
    bool Dockerd = false,
    bool PodmanInstalled = false,
    bool Devcontainer = false,
    bool Pks = false,
    string DistroName = WslSetup.DefaultDistro)
{
    /// <summary>The distro can take over: a working engine, the devcontainer CLI and pks.</summary>
    public bool Ready => Distro && Docker && Devcontainer && Pks;
}

/// <summary>Stops a plan after a step that needs the user (a restart, a setting in Docker Desktop).</summary>
internal sealed class WslSetupPausedException(string message) : Exception(message);

/// <summary>
/// Prepares a Windows machine to host the runner inside WSL2. The runner cannot run on Windows
/// itself — jobs reach the host's git credentials through a Unix socket mounted into a Linux
/// container — so everything lands in one Ubuntu distro, and init continues there.
/// </summary>
internal sealed class WslSetup(IWslShell shell)
{
    public const string DefaultDistro = "Ubuntu";

    /// <summary>The distro the runner lives in: an existing Ubuntu* one, else the one init installs.</summary>
    public string Distro { get; private set; } = DefaultDistro;

    internal const string SystemdScript =
        "f=/etc/wsl.conf; touch $f; " +
        "if grep -q '^\\[boot\\]' $f; then " +
        "if grep -q '^systemd=' $f; then sed -i 's/^systemd=.*/systemd=true/' $f; else sed -i '/^\\[boot\\]/a systemd=true' $f; fi; " +
        "else printf '\\n[boot]\\nsystemd=true\\n' >> $f; fi";

    internal const string EngineScript =
        "curl -fsSL https://get.docker.com | sh && systemctl enable --now docker";

    internal const string PodmanScript =
        "apt-get update && apt-get install -y podman podman-docker && mkdir -p /etc/containers && touch /etc/containers/nodocker";

    internal const string DevcontainerScript =
        NodeRuntime.AptInstallScript + " && npm install -g @devcontainers/cli";

    internal const string PksScript = "curl -fsSL https://agentics.dk/install/pks-cli.sh | bash";
    // .NET needs ICU, and the WSL Ubuntu 26.04 image does not ship it: pks then dies at
    // start with "Couldn't find a valid ICU package" (PX13 20/12). libicu-dev depends on
    // whatever libicuNN the release has, so the name does not change between Ubuntu versions.
    internal const string IcuScript = "dpkg -s libicu-dev >/dev/null 2>&1 || { apt-get update && apt-get install -y libicu-dev; }";

    // WSL appends the Windows PATH, where npm's shims and a Windows pks would also
    // answer `command -v`; a tool found under /mnt/ does not run in Linux, so it does not count.
    private const string ProbeScript =
        "has() { p=$(command -v \"$1\") && case \"$p\" in /mnt/*) false;; esac; }; " +
        "echo user=$(whoami); " +
        "grep -qs '^systemd=true' /etc/wsl.conf && echo systemd=1; " +
        "has dockerd && echo dockerd=1; " +
        "has podman && echo podman=1; " +
        "has docker && docker info >/dev/null 2>&1 && echo docker=1; " +
        "has devcontainer && echo devcontainer=1; " +
        // Present is not enough: a pks that cannot start (no ICU) must count as missing.
        "p=$(command -v pks); case \"$p\" in ''|/mnt/*) p=\"$HOME/.local/bin/pks\";; esac; " +
        "\"$p\" --version >/dev/null 2>&1 && echo pks=1; true";

    public async Task<WslState> InspectAsync()
    {
        var status = await shell.RunAsync("--status");
        if (status.Exit != 0) return new WslState(false, false, false);
        // The inbox WSL of older Windows builds has no --version; systemd needs the Store WSL.
        var current = (await shell.RunAsync("--version")).Exit == 0;
        var list = await shell.RunAsync("--list", "--quiet");
        var found = list.Exit == 0 ? PickDistro(ParseDistros(list.Output)) : null;
        if (found is null) return new WslState(true, current, false);
        Distro = found;
        var probe = await shell.RunAsync("-d", Distro, "--exec", "bash", "-lc", ProbeScript);
        return ParseProbe(current, probe.Output) with { DistroName = found };
    }

    internal static IEnumerable<string> ParseDistros(string output) =>
        output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>"Ubuntu" itself if present, else the first Ubuntu-* (e.g. Ubuntu-24.04 from the manual steps).</summary>
    internal static string? PickDistro(IEnumerable<string> distros)
    {
        var names = distros.ToList();
        return names.FirstOrDefault(n => n.Equals(DefaultDistro, StringComparison.OrdinalIgnoreCase))
            ?? names.FirstOrDefault(n => n.StartsWith(DefaultDistro + "-", StringComparison.OrdinalIgnoreCase));
    }

    internal static WslState ParseProbe(bool current, string output)
    {
        var values = output.Split('\n', StringSplitOptions.TrimEntries)
            .Select(line => line.Split('=', 2)).Where(pair => pair.Length == 2)
            .GroupBy(pair => pair[0]).ToDictionary(group => group.Key, group => group.Last()[1]);
        bool Has(string key) => values.GetValueOrDefault(key) == "1";
        return new WslState(true, current, true, values.GetValueOrDefault("user"), Has("systemd"), Has("docker"),
            Has("dockerd"), Has("podman"), Has("devcontainer"), Has("pks"));
    }

    private Task<int> Root(string script) =>
        shell.RunInteractiveAsync("wsl.exe", "-d", Distro, "-u", "root", "--exec", "bash", "-c", script);

    private Task<int> AsUser(string script) =>
        shell.RunInteractiveAsync("wsl.exe", "-d", Distro, "--exec", "bash", "-lc", script);

    private static async Task Check(Task<int> run, string what)
    {
        if (await run != 0) throw new InvalidOperationException($"{what} failed (see the output above).");
    }

    public MachinePlan Plan(WslState state, ContainerEngine engine)
    {
        var plan = new MachinePlan();
        void Add(string step, string current, string change, Func<Task> run) => plan.Steps.Add(new(step, current, change, run));

        if (!state.Wsl)
        {
            Add("WSL", "Not installed", "wsl --install --no-distribution (asks for administrator)", async () =>
            {
                await Check(shell.RunInteractiveAsync("wsl.exe", "--install", "--no-distribution"), "Installing WSL");
                throw new WslSetupPausedException("WSL is installed. Restart Windows, then run 'pks github runner init' again to continue.");
            });
            return plan;
        }
        if (!state.Current)
            Add("WSL update", "Inbox WSL", "wsl --update (systemd needs the current WSL)", () =>
                Check(shell.RunInteractiveAsync("wsl.exe", "--update"), "Updating WSL"));
        if (!state.Distro)
            Add("Ubuntu", "Not installed", $"wsl --install -d {Distro}: choose a Linux user name and password, then type exit", async () =>
            {
                await Check(shell.RunInteractiveAsync("wsl.exe", "--install", "-d", Distro), $"Installing {Distro}");
                // When Windows still has to finish turning on WSL's own features, the install
                // exits 0 with "changes take effect after a restart" and no distro exists yet:
                // every later step would fail with WSL_E_DISTRO_NOT_FOUND. Seen on PX13 20/12.
                var list = await shell.RunAsync("--list", "--quiet");
                if (list.Exit != 0 || PickDistro(ParseDistros(list.Output)) is null)
                    throw new WslSetupPausedException(
                        $"{Distro} is not there yet: Windows has to restart to finish installing WSL. Restart, then run 'pks github runner init' again.");
            });
        if (!state.Distro || !state.Systemd)
            Add("systemd", "Off", "[boot] systemd=true in /etc/wsl.conf, then restart the distro", async () =>
            {
                await Check(Root(SystemdScript), "Turning on systemd");
                await Check(shell.RunInteractiveAsync("wsl.exe", "--terminate", Distro), "Restarting the distro");
            });

        if (!state.Docker)
        {
            switch (engine)
            {
                case ContainerEngine.Engine:
                    if (!state.Dockerd)
                        Add("Docker Engine", "Not installed", "curl -fsSL https://get.docker.com | sh", () => Check(Root(EngineScript), "Installing Docker Engine"));
                    Add("Docker access", "Not in the docker group", "usermod -aG docker <your Linux user>, then restart the distro", async () =>
                    {
                        // The distro's default user; uid 1000 when Ubuntu was created in this run.
                        var user = state.User is { Length: > 0 } known && known != "root" ? $"'{known}'" : "\"$(getent passwd 1000 | cut -d: -f1)\"";
                        await Check(Root($"usermod -aG docker {user}"), "Adding your user to the docker group");
                        await Check(shell.RunInteractiveAsync("wsl.exe", "--terminate", Distro), "Restarting the distro");
                    });
                    break;
                case ContainerEngine.Podman:
                    if (!state.PodmanInstalled)
                        Add("Podman", "Not installed", "apt-get install podman podman-docker", () => Check(Root(PodmanScript), "Installing Podman"));
                    break;
                case ContainerEngine.DockerDesktop:
                    Add("Docker Desktop", "Not reachable from Ubuntu", "winget install Docker.DockerDesktop, then turn on its WSL integration for Ubuntu", async () =>
                    {
                        await shell.RunInteractiveAsync("winget.exe", "install", "--id", "Docker.DockerDesktop", "--exact", "--source", "winget",
                            "--accept-package-agreements", "--accept-source-agreements");
                        throw new WslSetupPausedException(
                            $"Start Docker Desktop and turn on Settings → Resources → WSL integration → {Distro}. Then run 'pks github runner init' again.");
                    });
                    break;
            }
        }
        if (!state.Devcontainer)
            Add("devcontainer CLI", "Missing", "Node.js 22 (if older or missing) + npm install -g @devcontainers/cli", () =>
                Check(Root(DevcontainerScript), "Installing the devcontainer CLI"));
        if (!state.Pks)
            Add("pks", "Missing in Ubuntu", "ICU (libicu-dev) + " + PksScript, async () =>
            {
                await Check(Root(IcuScript), "Installing ICU for .NET");
                await Check(AsUser(PksScript), "Installing pks in Ubuntu");
            });
        return plan;
    }

    /// <summary>Continues init inside the distro with the same arguments, and returns its exit code.</summary>
    public Task<int> HandOffAsync(IEnumerable<string> args) =>
        shell.RunInteractiveAsync("wsl.exe",
            new[] { "-d", Distro, "--cd", "~", "--exec", "bash", "-lc", "p=$(command -v pks || echo \"$HOME/.local/bin/pks\"); exec \"$p\" \"$@\"", "pks" }
                .Concat(args).ToArray());
}

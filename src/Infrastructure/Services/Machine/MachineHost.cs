using System.Diagnostics;
using Spectre.Console;
using System.Security.Principal;
using System.Text;
using PKS.Infrastructure.Services.Runner;

namespace PKS.Infrastructure.Services.Machine;

internal enum SshService { Missing, Stopped, Running }

internal sealed record MachineState(SshService Service, bool User, bool Folder, bool Files, bool Firewall, bool DefaultFirewall, bool HasModify = false);

internal interface IMachineHost
{
    MachineLayout Layout { get; }
    Task CheckAdminAsync();
    Task<TailnetStatus> TailnetAsync();
    Task<MachineState> InspectAsync(string folder);
    string? Read(string path);
    void Write(string path, string? text);
    Task JoinAsync();
    Task InstallTailscaleAsync();
    Task LogoutAsync();
    Task InstallServerAsync();
    Task StartServerAsync();
    Task ValidateAsync();
    Task RestartAsync();
    Task CreateUserAsync(string folder);
    Task RemoveUserAsync();
    Task CreateFolderAsync(string path, bool writable);
    bool RemoveIfEmpty(string path);
    Task GrantAccessAsync(string folder, bool grant);
    Task SetFirewallAsync(bool enable, bool changeDefault);
}

internal sealed class MachineHost(IProcessRunner runner) : IMachineHost
{
    public MachineLayout Layout { get; } = new(OperatingSystem.IsWindows());

    private async Task<string> RunAsync(string command, string arguments)
    {
        var result = await runner.RunAsync(command, arguments);
        if (result.ExitCode != 0) throw new InvalidOperationException($"{command} failed: {result.StandardError.Trim()}");
        return result.StandardOutput.Trim();
    }

    // A thrown PowerShell error arrives as a whole error record (position,
    // CategoryInfo, ...). Show its first line, which is the message itself.
    // Started from PowerShell 7, powershell.exe (5.1) inherits pwsh's PSModulePath
    // and autoloads pwsh's Microsoft.PowerShell.Security, which it cannot load:
    // "The 'ConvertTo-SecureString' command was found in the module ... but the
    // module could not be loaded". Reset it to Windows PowerShell's own modules.
    private const string WindowsPowerShellModules =
        @"$env:PSModulePath = $env:SystemRoot + '\System32\WindowsPowerShell\v1.0\Modules;' + $env:ProgramFiles + '\WindowsPowerShell\Modules';";

    private async Task<string> PowerShellAsync(string script)
    {
        var result = await runner.RunAsync("powershell.exe", $"-NoProfile -NonInteractive -Command \"$ErrorActionPreference='Stop'; {WindowsPowerShellModules} {script}\"");
        if (result.ExitCode == 0) return result.StandardOutput.Trim();
        // PowerShell wraps a long message over several lines, so keep every line
        // up to where the error record's position block starts.
        var lines = result.StandardError.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToList();
        // The error record's position block is a localized "At line:N char:M" line followed
        // by "+ " lines; drop it by its shape, not by its (translated) words.
        var block = lines.FindIndex(line => line.StartsWith("+ "));
        if (block > 0) lines = lines.Take(block - 1).ToList();
        else if (block == 0) lines.Clear();
        throw new InvalidOperationException(lines.Count > 0 ? string.Join(" ", lines) : result.StandardError.Trim() is { Length: > 0 } all ? all : "powershell.exe failed");
    }

    public async Task CheckAdminAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return;
        }
        else if (OperatingSystem.IsLinux())
        {
            if (await RunAsync("id", "-u") == "0") return;
        }
        else throw new PlatformNotSupportedException("Enrollment requires Linux or Windows.");
        throw new InvalidOperationException("Run as root (sudo) or in an administrator PowerShell.");
    }

    public Task<TailnetStatus> TailnetAsync() => TailscaleService.ReadStatusAsync(runner);

    public async Task<MachineState> InspectAsync(string folder)
    {
        for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            if (dir.LinkTarget != null) throw new InvalidOperationException("The machine folder cannot traverse symbolic links.");
        var exists = Directory.Exists(folder);
        if (Layout.Windows)
        {
            var state = (await PowerShellAsync($$"""
                $server = Get-Service sshd -ErrorAction SilentlyContinue
                if (!$server) {
                    # Installed (or pending) but no service: installing again will not
                    # help, and the plan would fail at "Service". Say why up front.
                    $capability = try { (Get-WindowsCapability -Online -Name 'OpenSSH.Server*' -ErrorAction Stop | Select-Object -First 1).State } catch { $null }
                    if ("$capability" -eq 'InstallPending') { throw 'OpenSSH Server is installed but waits for a Windows restart before the sshd service exists. Restart Windows, then run enroll again.' }
                    if ("$capability" -eq 'Installed') { throw 'OpenSSH Server is installed but the sshd service is not registered. Remove and re-add OpenSSH Server under Settings > System > Optional features (or restart Windows), then run enroll again.' }
                }
                if (!$server) { 'Missing' } else { $server.Status }
                $user = Get-LocalUser {{MachineLayout.Account}} -ErrorAction SilentlyContinue
                if ($user -and (Get-LocalGroupMember -SID S-1-5-32-544 | Where-Object SID -eq $user.SID)) { throw '{{MachineLayout.Account}} must not be an administrator' }
                [bool]$user
                $rule = Get-NetFirewallRule -Name pks-machine-ssh -ErrorAction SilentlyContinue
                if ($rule) {
                    $ports = $rule | Get-NetFirewallPortFilter
                    $addresses = $rule | Get-NetFirewallAddressFilter
                    $interfaces = $rule | Get-NetFirewallInterfaceFilter
                    if ($rule.Enabled -ne 'True' -or $rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Allow' -or
                        $ports.Protocol -ne 'TCP' -or ($ports.LocalPort -join ',') -ne '22' -or
                        ($addresses.RemoteAddress -join ',') -notin '100.64.0.0/10','100.64.0.0/255.192.0.0' -or ($interfaces.InterfaceAlias -join ',') -ne 'Tailscale') {
                        throw 'Check the scope of the existing pks-machine-ssh firewall rule.'
                    }
                }
                [bool]$rule
                [bool](Get-NetFirewallRule -Name OpenSSH-Server-In-TCP -ErrorAction SilentlyContinue | Where-Object Enabled -eq True)
                $other = Get-NetFirewallRule -Enabled True -Direction Inbound -Action Allow |
                    Where-Object { $_.Name -notin 'OpenSSH-Server-In-TCP','pks-machine-ssh' } |
                    Get-NetFirewallPortFilter | Where-Object { $_.Protocol -eq 'TCP' -and $_.LocalPort -contains '22' }
                if ($other) { throw 'Review other inbound TCP port 22 firewall rules before enrolling.' }
                $modify = [System.Security.AccessControl.FileSystemRights]::Modify
                $access = $false
                if ($user -and (Test-Path -LiteralPath '{{folder}}')) {
                    $acl = Get-Acl -LiteralPath '{{folder}}'
                    $access = [bool]($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) | Where-Object {
                        $_.IdentityReference -eq $user.SID -and $_.AccessControlType -eq 'Allow' -and ($_.FileSystemRights -band $modify) -eq $modify
                    })
                }
                $access
                """)).Split('\n', StringSplitOptions.TrimEntries);
            return new(Enum.Parse<SshService>(state[0]), bool.Parse(state[1]), exists, false, bool.Parse(state[2]), bool.Parse(state[3]), bool.Parse(state[4]));
        }

        if (!File.Exists("/usr/sbin/sshd") && (await runner.RunAsync("which", "sshd")).ExitCode != 0)
            throw new InvalidOperationException("Install openssh-server using your package manager first.");
        var user = await runner.RunAsync("id", $"-Gn {MachineLayout.Account}");
        if (user.ExitCode == 0 && (user.StandardOutput.Trim().Split(' ').Intersect(["sudo", "wheel", "root", "admin"]).Any() ||
            await RunAsync("id", $"-u {MachineLayout.Account}") == "0")) throw new InvalidOperationException($"{MachineLayout.Account} must not be an administrator.");
        if (user.ExitCode == 0 && (await RunAsync("getent", $"passwd {MachineLayout.Account}")).Split(':').ElementAtOrDefault(5) != folder)
            throw new InvalidOperationException($"Existing {MachineLayout.Account} account has a different home. Specify its dedicated --folder.");
        if (exists && await RunAsync("stat", $"-c %u:%a -- \"{folder}\"") != "0:755")
            throw new InvalidOperationException("The existing folder must be root-owned with permissions 0755.");
        var files = $"{folder}/files";
        if (new DirectoryInfo(files).LinkTarget != null || Directory.Exists(files) && await RunAsync("stat", $"-c %U -- \"{files}\"") != MachineLayout.Account)
            throw new InvalidOperationException($"The files directory must be owned by {MachineLayout.Account} and cannot be a link.");
        return new(SshService.Running, user.ExitCode == 0, exists, Directory.Exists(files), false, false);
    }

    private static readonly UTF8Encoding Utf8 = new(false, true);

    public string? Read(string path)
    {
        if (new FileInfo(path).LinkTarget != null) throw new InvalidOperationException($"Refusing to manage symbolic link: {path}");
        return File.Exists(path) ? Utf8.GetString(File.ReadAllBytes(path)) : null;
    }

    public void Write(string path, string? text)
    {
        if (text == null) { File.Delete(path); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (path == Layout.Manifest)
        {
            var temporary = path + "." + Path.GetRandomFileName();
            try
            {
                File.WriteAllText(temporary, text, Utf8);
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        else File.WriteAllText(path, text, Utf8);
    }

    public async Task JoinAsync()
    {
        // No --advertise-tags: a tailnet without a tagOwners entry for the tag does
        // not fail the command, it fails the browser login ("requested tags are
        // invalid or not permitted"), so the user is stuck with no way forward.
        // The machine joins as the signed-in user.
        if (await UpAsync(null) != 0)
        {
            // Earlier pks versions asked for the tag; Tailscale keeps that as a
            // setting and refuses a plain `up` until it is mentioned or reset.
            // Only reached when the machine is not on the tailnet, so --reset
            // drops nothing that is in use.
            // --reset also drops other non-default settings (exit node, routes,
            // Tailscale SSH), so it is the owner's call, not ours.
            AnsiConsole.MarkupLine("[yellow]tailscale up refused the settings already stored on this machine (see the message above).[/]");
            if (!AnsiConsole.Profile.Capabilities.Interactive || Console.IsInputRedirected ||
                !AnsiConsole.Confirm("Reset Tailscale's settings to defaults with [cyan]tailscale up --reset[/]? This also clears any exit node, routes or Tailscale SSH set here.", defaultValue: false))
                throw new InvalidOperationException("Tailscale is not up. Run 'tailscale up' yourself with the flags it asks for (or --reset), then run enroll again.");
            await UpAsync("--reset");
        }
        if (!(await TailnetAsync()).Running) throw new InvalidOperationException("tailscale up failed.");
    }

    private static Task<int> UpAsync(string? tags)
    {
        var start = new ProcessStartInfo(TailscaleService.Executable()) { ArgumentList = { "up" } };
        if (tags != null) start.ArgumentList.Add(tags);
        return ProcessRunner.RunInteractiveAsync(start, CancellationToken.None);
    }

    /// <summary>
    /// Installs Tailscale on Windows from a source whose integrity is checked: winget
    /// (which verifies the package hash) when present, otherwise the official installer
    /// from pkgs.tailscale.com, run only if its Authenticode signature is valid and issued
    /// to Tailscale Inc. Never a piped script.
    /// </summary>
    public async Task InstallTailscaleAsync()
    {
        if (!Layout.Windows)
        {
            // Tailscale's own installer: it picks the distro's signed package repository.
            var linux = new ProcessStartInfo("sh") { ArgumentList = { "-c", MachineEnrollment.LinuxTailscaleInstall } };
            if (await ProcessRunner.RunInteractiveAsync(linux, CancellationToken.None) != 0)
                throw new InvalidOperationException("Tailscale installation failed.");
            return;
        }
        var winget = await runner.RunAsync("powershell.exe", "-NoProfile -NonInteractive -Command \"if (Get-Command winget -ErrorAction SilentlyContinue) { 'yes' }\"");
        if (winget.StandardOutput.Trim() == "yes")
        {
            var start = new ProcessStartInfo("winget")
            {
                ArgumentList = { "install", "--id", "Tailscale.Tailscale", "--exact", "--source", "winget", "--silent",
                    "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity" }
            };
            if (await ProcessRunner.RunInteractiveAsync(start, CancellationToken.None) == 0 && File.Exists(TailscaleService.Executable()) && TailscaleService.Executable() != "tailscale")
                return;
            AnsiConsole.MarkupLine("[yellow]winget did not install Tailscale; using the signed installer from pkgs.tailscale.com.[/]");
        }
        await PowerShellAsync(
            "$f = Join-Path $env:TEMP ('tailscale-setup-' + [guid]::NewGuid() + '.exe'); " +
            "try { Invoke-WebRequest -UseBasicParsing -Uri 'https://pkgs.tailscale.com/stable/tailscale-setup-latest.exe' -OutFile $f; " +
            "$sig = Get-AuthenticodeSignature $f; " +
            "if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notlike '*O=*Tailscale Inc*') { throw ('Refusing installer: signature ' + $sig.Status + ' ' + $sig.SignerCertificate.Subject) }; " +
            "$p = Start-Process -FilePath $f -ArgumentList '/quiet','/norestart' -Wait -PassThru; " +
            "if ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010) { throw ('Tailscale installer exit ' + $p.ExitCode) } } " +
            "finally { Remove-Item -Force -ErrorAction SilentlyContinue $f }");
        for (var i = 0; i < 30 && !File.Exists(TailscaleService.Executable()); i++) await Task.Delay(1000);
        if (TailscaleService.Executable() == "tailscale") throw new InvalidOperationException("Tailscale was installed but tailscale.exe was not found.");
    }

    public Task LogoutAsync() => RunAsync(TailscaleService.Executable(), "logout");

    // Add-WindowsCapability fetches OpenSSH Server from Windows Update: often 2–10
    // minutes, and it says nothing while it works. Run it on the console so its
    // own progress bar is visible, and say up front that the wait is normal.
    public async Task InstallServerAsync()
    {
        AnsiConsole.MarkupLine("      [grey]Downloading OpenSSH Server from Windows Update. This usually takes 2–10 minutes; the progress bar below is dism's own.[/]");
        AnsiConsole.MarkupLine("      [grey]To check from another admin PowerShell: Get-WindowsCapability -Online -Name OpenSSH.Server*[/]");
        // dism.exe, not the Add-WindowsCapability cmdlet: the cmdlet failed on a
        // Windows 11 laptop with "Class not registered" (REGDB_E_CLASSNOTREG)
        // after several minutes, and dism draws its own progress bar.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "dism.exe"))
        {
            ArgumentList = { "/Online", "/Add-Capability", "/CapabilityName:OpenSSH.Server~~~~0.0.1.0", "/NoRestart" }
        };
        var exit = await ProcessRunner.RunInteractiveAsync(start, CancellationToken.None);
        // 3010 = ERROR_SUCCESS_REBOOT_REQUIRED: installed, but not usable before a restart.
        if (exit == 3010)
            throw new InvalidOperationException("OpenSSH Server is installed but Windows needs a restart before the sshd service exists. Restart, then run enroll again.");
        if (exit != 0)
            throw new InvalidOperationException("Installing OpenSSH Server failed. If Windows Update is blocked by policy, install it under Settings → System → Optional features, then run enroll again.");
        // Seen on a Windows 11 laptop: the capability reported success and the
        // next step found no sshd service. Stop here with the reason instead.
        if (await PowerShellAsync("[bool](Get-Service sshd -ErrorAction SilentlyContinue)") != "True")
            throw new InvalidOperationException(
                "OpenSSH Server reports installed, but the sshd service is not registered. Check with: " +
                "Get-WindowsCapability -Online -Name OpenSSH.Server*  — if State is InstallPending, restart Windows; " +
                "if it is Installed, remove and re-add it under Settings → System → Optional features. Then run enroll again.");
    }
    public Task StartServerAsync() => PowerShellAsync("Set-Service sshd -StartupType Automatic; Start-Service sshd");

    public Task ValidateAsync() => RunAsync(Layout.Windows ? Path.Combine(Environment.SystemDirectory, "OpenSSH", "sshd.exe") :
        File.Exists("/usr/sbin/sshd") ? "/usr/sbin/sshd" : "sshd", "-t");

    public async Task RestartAsync()
    {
        if (Layout.Windows) await PowerShellAsync("Restart-Service sshd");
        else
        {
            var service = (await runner.RunAsync("systemctl", "cat ssh.service")).ExitCode == 0 ? "ssh" : "sshd";
            await RunAsync("systemctl", $"restart {service}");
        }
    }

    public Task CreateUserAsync(string folder) => Layout.Windows
        ? PowerShellAsync("$password = ConvertTo-SecureString (([guid]::NewGuid().ToString('N')) + 'aA9!') -AsPlainText -Force; " +
            $"New-LocalUser {MachineLayout.Account} -Password $password -PasswordNeverExpires; net.exe user {MachineLayout.Account} /homedir:'{folder}'; if ($LASTEXITCODE) {{ throw 'Cannot set home' }}")
        : RunAsync("useradd", $"-M -U -p * -d \"{folder}\" -s /bin/sh {MachineLayout.Account}");

    public Task RemoveUserAsync() => Layout.Windows ? PowerShellAsync($"Remove-LocalUser {MachineLayout.Account}") : RunAsync("userdel", MachineLayout.Account);

    public async Task CreateFolderAsync(string path, bool writable)
    {
        if (Layout.Windows) Directory.CreateDirectory(path);
        else await RunAsync("install", $"-d -o {(writable ? MachineLayout.Account : "root")} -m 0755 -- \"{path}\"");
    }

    public bool RemoveIfEmpty(string path)
    {
        if (!Directory.Exists(path)) return true;
        if (new DirectoryInfo(path).LinkTarget != null || Directory.EnumerateFileSystemEntries(path).Any()) return false;
        Directory.Delete(path);
        return true;
    }

    public Task GrantAccessAsync(string folder, bool grant) => PowerShellAsync($$"""
        $acl = Get-Acl -LiteralPath '{{folder}}'
        $rule = [System.Security.AccessControl.FileSystemAccessRule]::new((Get-LocalUser {{MachineLayout.Account}}).SID, 'Modify', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.{{(grant ? "AddAccessRule" : "RemoveAccessRuleSpecific")}}($rule)
        Set-Acl -LiteralPath '{{folder}}' -AclObject $acl
        """);

    public Task SetFirewallAsync(bool enable, bool changeDefault) => PowerShellAsync(enable
        ? "if (Get-NetFirewallRule -Name OpenSSH-Server-In-TCP -ErrorAction SilentlyContinue) { Disable-NetFirewallRule -Name OpenSSH-Server-In-TCP }; " +
          "if (!(Get-NetFirewallRule -Name pks-machine-ssh -ErrorAction SilentlyContinue)) { " +
          "New-NetFirewallRule -Name pks-machine-ssh -DisplayName pks-machine-ssh -Direction Inbound -Action Allow -Protocol TCP -LocalPort 22 -InterfaceAlias Tailscale -RemoteAddress 100.64.0.0/10 }"
        : "if (Get-NetFirewallRule -Name pks-machine-ssh -ErrorAction SilentlyContinue) { Remove-NetFirewallRule -Name pks-machine-ssh }; " +
          (changeDefault ? "Enable-NetFirewallRule -Name OpenSSH-Server-In-TCP" : ""));
}

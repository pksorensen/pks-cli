using System.Text.Json;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Machine;

internal sealed class MachineManifest
{
    public required string Signer { get; init; }
    public required string Owner { get; init; }
    public required string Name { get; init; }
    public required string Folder { get; init; }
    // What the owner typed last time, so a rerun suggests it again. Saved with
    // the first applied step, long before the signer learns the label.
    public string? Label { get; set; }
    public string[]? Profiles { get; set; }
    public bool Joined { get; set; }
    public bool CreatedUser { get; set; }
    public bool CreatedFolder { get; set; }
    public bool CreatedFiles { get; set; }
    public bool GrantedModify { get; set; }
    public bool Firewall { get; set; }
    public bool DisabledDefaultRule { get; set; }
    public bool Registered { get; set; }
    public bool ManagedSsh { get; set; }
    public bool DropIn { get; set; }
    public bool CreatedDropIn { get; set; }
    public string? Ca { get; set; }

    public string Serialize() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);
    public static MachineManifest Parse(string json) => JsonSerializer.Deserialize<MachineManifest>(json, JsonSerializerOptions.Web)
        ?? throw new InvalidDataException("Invalid machine manifest.");
}

internal sealed record MachineStep(string Step, string Current, string Change, Func<Task> Run);

internal sealed class MachinePlan
{
    public List<MachineStep> Steps { get; } = [];
    public List<string> Warnings { get; } = [];

    // `starting` may decline a step; the run then stops there and returns false.
    // Every step is idempotent against the next plan, so a stopped run is
    // finished later by running enroll again.
    public async Task<bool> ApplyAsync(Func<int, MachineStep, bool>? starting = null, Action<MachineStep, TimeSpan>? done = null)
    {
        for (var i = 0; i < Steps.Count; i++)
        {
            var step = Steps[i];
            if (starting != null && !starting(i, step)) return false;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await step.Run();
            done?.Invoke(step, clock.Elapsed);
        }
        return true;
    }
}

internal sealed class MachineEnrollment(IMachineHost host, MachineSigner signer)
{
    private MachineLayout Layout => host.Layout;

    // Reports what the planning phase is waiting on. Each probe can take seconds
    // (tailscale status, sshd inspection, signer round trips), and a silent
    // prompt for half a minute reads as a hang.
    public Action<string> Progress { get; set; } = _ => { };

    // The manifest of an enrollment begun earlier, or null.
    public MachineManifest? Previous() => Load();

    private MachineManifest? Load()
    {
        var text = host.Read(Layout.Manifest);
        if (text == null) return null;
        var manifest = MachineManifest.Parse(text);
        if (manifest.Signer != signer.Url || manifest.Owner != signer.Owner)
            throw new InvalidOperationException($"Use --signer {manifest.Signer} --owner {manifest.Owner} to match the manifest.");
        MachineRegistration.ValidateName(manifest.Name);
        ValidateFolder(manifest.Folder);
        return manifest;
    }

    private void ValidateFolder(string folder)
    {
        var absolute = Layout.Windows ? Regex.IsMatch(folder, @"^[a-zA-Z]:\\") : folder.StartsWith('/');
        if (!absolute || folder[(Layout.Windows ? 3 : 1)..].Split(Layout.Windows ? '\\' : '/').Any(part =>
            !Regex.IsMatch(part, @"\A[\p{L}\p{N}_. -]+\z") || part.TrimEnd(' ', '.') == "" || part != part.Trim() || Layout.Windows && part.EndsWith('.')))
            throw new ArgumentException("Use an absolute, dedicated --folder without special characters or relative segments.");
    }

    internal const string LinuxTailscaleInstall = "curl -fsSL https://tailscale.com/install.sh | sh";

    public async Task<MachinePlan> EnrollAsync(string? name, string? label, string? folder, string profiles)
    {
        Progress("Checking administrator rights");
        await host.CheckAdminAsync();
        var previous = Load();
        name = MachineRegistration.ValidateName(name ?? MachineRegistration.Sanitize(Environment.MachineName));
        folder ??= Layout.DefaultFolder;
        ValidateFolder(folder);
        if (previous != null && (previous.Name != name || previous.Folder != folder))
            throw new InvalidOperationException("Unenroll first to change the name or folder.");
        var selected = profiles.Split(',', StringSplitOptions.TrimEntries).Select(MachineRegistration.ValidateProfile).Distinct().ToArray();
        var machine = new MachineRegistration(name, label ?? name, Layout.Os, selected);
        if (string.IsNullOrWhiteSpace(machine.Label) || machine.Label.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException("Specify a non-empty single-line --label.");
        Progress("Reading Tailscale status");
        var tailnet = await host.TailnetAsync();
        Progress("Inspecting OpenSSH, firewall and " + folder);
        var state = await host.InspectAsync(folder);
        if (!Layout.Windows && state.Service == SshService.Missing)
            throw new InvalidOperationException("Install openssh-server using your package manager first.");
        Progress("Looking up " + name + " at the signer");
        var current = (await signer.ListAsync()).SingleOrDefault(item => item.Name == name);
        Progress("Fetching the signer's CA key");
        var ca = await signer.GetCaAsync();
        var manifest = previous ?? new MachineManifest { Name = name, Folder = folder, Owner = signer.Owner, Signer = signer.Url };
        manifest.Label = machine.Label;
        manifest.Profiles = selected;
        var plan = new MachinePlan();
        void Add(string step, string before, string after, Func<Task> apply) =>
            plan.Steps.Add(new(step, before, after, async () =>
            {
                await apply();
                host.Write(Layout.Manifest, manifest.Serialize());
            }));

        if (!tailnet.Installed)
            Add("Tailscale install", "Missing", Layout.Windows ? "winget install --id Tailscale.Tailscale --exact (fallback: signed installer from pkgs.tailscale.com)" : LinuxTailscaleInstall, host.InstallTailscaleAsync);
        if (!tailnet.Running)
            Add("Tailscale", tailnet.BackendState, "tailscale up --advertise-tags=tag:pks-machine", async () =>
            {
                await host.JoinAsync();
                manifest.Joined = true;
            });
        if (Layout.Windows)
        {
            var install = state.Service == SshService.Missing;
            if (state.Firewall && !manifest.Firewall) throw new InvalidOperationException("Unmanaged firewall rule pks-machine-ssh already exists.");
            if (install) Add("OpenSSH", "Missing", "dism /Online /Add-Capability /CapabilityName:OpenSSH.Server~~~~0.0.1.0", host.InstallServerAsync);
            if (install || !state.Firewall || state.DefaultFirewall)
                Add("Firewall", state.DefaultFirewall ? "OpenSSH-Server-In-TCP" : "No scoped rule", "pks-machine-ssh: TCP 22 only on Tailscale (100.64.0.0/10)", async () =>
                {
                    await host.SetFirewallAsync(true, state.DefaultFirewall);
                    manifest.Firewall = true;
                    manifest.DisabledDefaultRule |= state.DefaultFirewall;
                });
            if (state.Service != SshService.Running)
                Add("Service", state.Service.ToString(), "Set-Service sshd -StartupType Automatic; Start-Service sshd", host.StartServerAsync);
        }
        if (current == null || current.Label != machine.Label || current.Os != machine.Os || current.FilesForceCommand != machine.FilesForceCommand ||
            !current.Profiles.SequenceEqual(selected) || ca == null || !manifest.Registered)
            Add("Signer", current == null ? "Not registered" : $"{current.Label}: {string.Join(',', current.Profiles)}",
                $"{signer.Owner}/{name}: {machine.Label} ({profiles})", async () =>
                {
                    await signer.RegisterAsync(machine);
                    manifest.Registered = true;
                });
        if (ca == null)
            Add("CA", "Missing", "Fetch ca.pub after registration", async () =>
                ca = await signer.GetCaAsync() ?? throw new InvalidOperationException("CA not available after registration."));
        if (!state.Folder)
            Add("Folder", "Missing", Layout.Windows ? folder : $"{folder} (root 0755)", async () =>
            {
                await host.CreateFolderAsync(folder, false);
                manifest.CreatedFolder = true;
            });
        if (!state.User)
            Add("Account", "Missing", $"Create non-admin {MachineLayout.Account}, home {folder}", async () =>
            {
                await host.CreateUserAsync(folder);
                manifest.CreatedUser = true;
            });
        if (Layout.Windows && !state.HasModify)
            Add("Access", "Not configured", $"Grant {MachineLayout.Account} Modify on {folder}", async () =>
            {
                await host.GrantAccessAsync(folder, true);
                manifest.GrantedModify = true;
            });
        if (!Layout.Windows && !state.Files)
            Add("Files", "Missing", $"{folder}/files ({MachineLayout.Account})", async () =>
            {
                await host.CreateFolderAsync($"{folder}/files", true);
                manifest.CreatedFiles = true;
            });

        var main = host.Read(Layout.Main);
        if (main == null && state.Service == SshService.Running) throw new InvalidOperationException($"Missing {Layout.Main}.");
        var dropIn = manifest.ManagedSsh ? manifest.DropIn : Layout.UseDropIn(main ?? "");
        var config = dropIn ? Layout.DropIn : Layout.Main;
        var original = host.Read(config);
        var block = Layout.Block(folder, selected is ["files"]);
        string Insert(string text) => MachineSshConfig.Insert(text, block, !Layout.Windows);
        var principal = $"pks.{name}\n";
        if (!manifest.ManagedSsh && (host.Read(Layout.Ca) != null || host.Read(Layout.Principals) != null ||
            original != null && MachineSshConfig.Remove(original) != original))
            throw new InvalidOperationException("Existing unmanaged pks SSH configuration. Resolve the conflict first.");
        if (dropIn && !Layout.UseDropIn(main ?? "")) throw new InvalidOperationException("Restore the sshd_config.d Include or unenroll first.");
        if (!manifest.ManagedSsh || ca == null || ca != host.Read(Layout.Ca) || principal != host.Read(Layout.Principals) || Insert(original ?? "") != original)
            Add("sshd", original == null ? "Missing" : config, $"Trust CA for pks.{name}, {profiles}; sshd -t and restart", async () =>
            {
                var text = host.Read(config);
                if (original != null && original != text) throw new InvalidOperationException("sshd configuration changed. Re-run enroll.");
                if (!dropIn && text == null) throw new InvalidOperationException($"Missing {config}.");
                await UpdateSshAsync(config, Insert(text ?? ""), ca, principal);
                manifest.DropIn = dropIn;
                manifest.CreatedDropIn |= dropIn && text == null;
                manifest.ManagedSsh = true;
                manifest.Ca = ca;
            });
        return plan;
    }

    private async Task UpdateSshAsync(string path, string? config, string? ca, string? principal)
    {
        var changes = new Dictionary<string, string?> { [Layout.Ca] = ca, [Layout.Principals] = principal, [path] = config };
        var original = changes.Keys.ToDictionary(file => file, host.Read);
        try
        {
            foreach (var (file, value) in changes)
                if (value != original[file]) host.Write(file, value);
            await host.ValidateAsync();
            await host.RestartAsync();
        }
        catch
        {
            foreach (var (file, value) in original)
                if (value != changes[file]) host.Write(file, value);
            throw;
        }
    }

    public async Task<MachinePlan> UnenrollAsync(bool keepTailscale, bool keepUser)
    {
        Progress("Checking administrator rights");
        await host.CheckAdminAsync();
        var plan = new MachinePlan();
        var manifest = Load();
        if (manifest == null) return plan;
        var folder = manifest.Folder;
        void Add(string step, string before, string after, Func<Task> apply, Action completed) =>
            plan.Steps.Add(new(step, before, after, async () =>
            {
                await apply();
                completed();
                host.Write(Layout.Manifest, manifest.Serialize());
            }));
        if (manifest.ManagedSsh)
        {
            var config = manifest.DropIn ? Layout.DropIn : Layout.Main;
            var original = host.Read(config);
            var clean = original == null ? null : MachineSshConfig.Remove(original);
            if (manifest.CreatedDropIn && clean == "") clean = null;
            if (host.Read(Layout.Ca) is { } ca && ca != manifest.Ca ||
                host.Read(Layout.Principals) is { } principals && principals != $"pks.{manifest.Name}\n")
                throw new InvalidOperationException("The managed CA or principals changed. Check them before unenrolling.");
            Add("sshd", config, "Remove block, CA and principal; sshd -t and restart", async () =>
            {
                if (original != host.Read(config)) throw new InvalidOperationException("sshd configuration changed. Re-run unenroll.");
                await UpdateSshAsync(config, clean, null, null);
            }, () => manifest.ManagedSsh = false);
        }
        if (manifest.Firewall)
            Add("Firewall", "pks-machine-ssh", manifest.DisabledDefaultRule ? "Remove and restore OpenSSH-Server-In-TCP" : "Remove",
                () => host.SetFirewallAsync(false, manifest.DisabledDefaultRule), () => manifest.Firewall = false);
        if (!keepUser)
        {
            if (manifest.GrantedModify) Add("Access", folder, "Revoke pks Modify", () => host.GrantAccessAsync(folder, false), () => manifest.GrantedModify = false);
            if (manifest.CreatedUser) Add("Account", MachineLayout.Account, "Remove user", host.RemoveUserAsync, () => manifest.CreatedUser = false);
            void RemoveFolder(string path, Action completed) => Add("Folder", path, "Remove only if empty", () =>
            {
                if (!host.RemoveIfEmpty(path)) plan.Warnings.Add($"Kept non-empty folder: {path}");
                return Task.CompletedTask;
            }, completed);
            if (manifest.CreatedFiles) RemoveFolder($"{folder}/files", () => manifest.CreatedFiles = false);
            if (manifest.CreatedFolder) RemoveFolder(folder, () => manifest.CreatedFolder = false);
        }
        if (manifest.Registered) Add("Signer", $"{manifest.Owner}/{manifest.Name}", "Delete registration", () => signer.DeleteAsync(manifest.Name), () => manifest.Registered = false);
        if (manifest.Joined && !keepTailscale) Add("Tailscale", "Joined by enroll", "tailscale logout", host.LogoutAsync, () => manifest.Joined = false);
        plan.Steps.Add(new("Manifest", Layout.Manifest, "Remove", () =>
        {
            host.Write(Layout.Manifest, null);
            return Task.CompletedTask;
        }));
        return plan;
    }
}

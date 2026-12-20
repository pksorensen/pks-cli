using System.Text.Json;
using Microsoft.Extensions.Logging;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// Manages the lifecycle of running a GitHub Actions runner inside a devcontainer.
/// Orchestrates: clone -> devcontainer up -> install runner -> run -> cleanup
/// </summary>
public class RunnerContainerService : IRunnerContainerService
{
    // The runner does not just unpack itself here — it does ALL of its work here:
    // the repo clone, the submodules, the package install, the build tree. So this
    // directory has to be on real disk, and in a devcontainer /tmp is not: it is a
    // tmpfs, i.e. host RAM, deliberately capped (agentic-live-www caps it at 8 GB).
    // Runs there died mid-`npm ci` with "No space left on device" while the box
    // itself had hundreds of gigabytes free. The container's home directory is on
    // the container filesystem, which is where a build tree belongs.
    private const string RunnerDirName = ".agentics";

    // Only if the container cannot tell us where home is. Keeps a job running the
    // way it always did rather than failing it outright over a resolve.
    private const string RunnerRootFallback = "/tmp";

    // Resolves the latest GitHub Actions runner release at install time so we
    // don't have to bump a hardcoded version every time GitHub deprecates one.
    // The script reads the target dir from $1 and is shipped base64-encoded
    // so we don't have to fight quoting through ProcessStartInfo.Arguments.
    private const string RunnerInstallScript =
        "set -e\n" +
        "TARGET=\"$1\"\n" +
        "VER=$(curl -sfL https://api.github.com/repos/actions/runner/releases/latest | grep -oE '\"tag_name\"[[:space:]]*:[[:space:]]*\"v[^\"]+\"' | head -n1 | sed -E 's/.*\"v([^\"]+)\"/\\1/')\n" +
        "test -n \"$VER\" || { echo 'failed to resolve latest GitHub Actions runner version' >&2; exit 1; }\n" +
        "echo \"Using GitHub Actions runner v$VER\"\n" +
        "mkdir -p \"$TARGET\"\n" +
        "curl -sfL \"https://github.com/actions/runner/releases/download/v${VER}/actions-runner-linux-x64-${VER}.tar.gz\" | tar xz -C \"$TARGET\"\n";

    private static readonly string RunnerInstallScriptBase64 =
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(RunnerInstallScript));

    private static string BuildRunnerInstallDockerArgs(string containerId, string targetPath)
        => $"exec {containerId} bash -c \"echo {RunnerInstallScriptBase64} | base64 -d | bash -s {targetPath}\"";

    /// <summary>
    /// Where runners live inside <paramref name="containerId"/>: the home directory of
    /// whatever user that container actually runs as, asked of the container instead of
    /// assumed. Every devcontainer base image picks its own user — node, vscode, root,
    /// or something a project invented — so hardcoding one is how this breaks silently
    /// on the next repo. `$HOME` is evaluated by the container's own shell, which is the
    /// only place the answer exists.
    /// </summary>
    private async Task<string> ResolveRunnerRootAsync(
        string containerId,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        string? home = null;

        try
        {
            var result = await _processRunner.RunAsync(
                "docker", $"exec {containerId} sh -c \"printf %s $HOME\"", null, cancellationToken);

            if (result.ExitCode == 0)
                home = result.StandardOutput?.Trim();
        }
        catch (Exception ex)
        {
            // Never let the resolve be the thing that fails a job — fall back below.
            _logger.LogWarning(ex, "Failed to resolve $HOME in container {ContainerId}", containerId);
        }

        // A home directory is an absolute path. Anything else — empty, an error
        // message, a shell that did not expand it — means we did not get an answer.
        if (string.IsNullOrWhiteSpace(home) || !home.StartsWith('/'))
        {
            _logger.LogWarning(
                "Could not resolve the home directory of container {ContainerId}; installing the runner under {Fallback}",
                containerId, RunnerRootFallback);
            onProgress?.Invoke(
                $"Could not resolve the container's home directory — installing the runner under {RunnerRootFallback}");

            return RunnerRootFallback;
        }

        return $"{home.TrimEnd('/')}/{RunnerDirName}";
    }

    private readonly IProcessRunner _processRunner;
    private readonly ICoolifyLookupService _coolifyLookup;
    private readonly IJobTokenService _jobTokenService;
    private readonly ICoolifyTokenStore _coolifyTokenStore;
    private readonly IDevcontainerSpawnerService _spawnerService;
    private readonly ILogger<RunnerContainerService> _logger;

    public RunnerContainerService(
        IProcessRunner processRunner,
        ICoolifyLookupService coolifyLookup,
        IJobTokenService jobTokenService,
        ICoolifyTokenStore coolifyTokenStore,
        IDevcontainerSpawnerService spawnerService,
        ILogger<RunnerContainerService> logger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _coolifyLookup = coolifyLookup ?? throw new ArgumentNullException(nameof(coolifyLookup));
        _jobTokenService = jobTokenService ?? throw new ArgumentNullException(nameof(jobTokenService));
        _coolifyTokenStore = coolifyTokenStore ?? throw new ArgumentNullException(nameof(coolifyTokenStore));
        _spawnerService = spawnerService ?? throw new ArgumentNullException(nameof(spawnerService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public async Task<bool> IsContainerRunningAsync(string containerId, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _processRunner.RunAsync("docker", $"inspect --format={{{{.State.Running}}}} {containerId}", null, cancellationToken);
            return result.ExitCode == 0 && result.StandardOutput?.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<(bool DockerAvailable, bool DevcontainerCliAvailable, string? Error)> CheckPrerequisitesAsync(
        CancellationToken cancellationToken = default)
    {
        bool dockerAvailable = false;
        bool devcontainerAvailable = false;
        var errors = new List<string>();

        // Check Docker
        try
        {
            var dockerResult = await _processRunner.RunAsync("docker", "version", null, cancellationToken);
            dockerAvailable = dockerResult.ExitCode == 0;
            if (!dockerAvailable)
            {
                errors.Add("Docker is not available or not running");
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Not on PATH: that is an answer, not a fault, so no stack trace.
            errors.Add("Docker is not installed");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check Docker availability");
            errors.Add($"Docker check failed: {ex.Message}");
        }

        // Check devcontainer CLI
        try
        {
            var devcontainerResult = await _processRunner.RunAsync("devcontainer", "--version", null, cancellationToken);
            devcontainerAvailable = devcontainerResult.ExitCode == 0;
            if (!devcontainerAvailable)
            {
                errors.Add("devcontainer CLI is not installed. Install with: npm install -g @devcontainers/cli");
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            errors.Add("devcontainer CLI is not installed. Install with: npm install -g @devcontainers/cli");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check devcontainer CLI availability");
            errors.Add($"devcontainer CLI check failed: {ex.Message}");
        }

        var error = errors.Count > 0 ? string.Join("; ", errors) : null;
        return (dockerAvailable, devcontainerAvailable, error);
    }

    /// <inheritdoc/>
    public Task<RunnerJobState> ExecuteJobAsync(
        RunnerRegistration registration,
        long runId,
        string branch,
        string accessToken,
        string encodedJitConfig,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default,
        string? credentialSocketPath = null,
        string? environment = null,
        string? lookupBranch = null)
        => ExecuteJobAsync(registration, runId, branch, accessToken, encodedJitConfig, onProgress, cancellationToken, containerName: null, credentialSocketPath: credentialSocketPath, environment: environment, lookupBranch: lookupBranch);

    /// <summary>
    /// Execute a full job lifecycle with optional container name for reuse.
    /// When containerName is set, the container is kept alive after the job completes.
    /// </summary>
    public async Task<RunnerJobState> ExecuteJobAsync(
        RunnerRegistration registration,
        long runId,
        string branch,
        string accessToken,
        string encodedJitConfig,
        Action<string>? onProgress,
        CancellationToken cancellationToken,
        string? containerName,
        string? credentialSocketPath = null,
        string? environment = null,
        string? lookupBranch = null)
    {
        var job = new RunnerJobState
        {
            Registration = registration,
            RunId = runId,
            Branch = branch,
            StartedAt = DateTime.UtcNow,
            Status = RunnerJobStatus.Cloning
        };

        try
        {
            // Step 1+2: Clone into a Docker volume and run devcontainer up via the spawner service.
            // This replaces the host-side git clone and direct devcontainer up call, fixing Windows
            // path translation issues (/tmp → C:\tmp) and removing the requirement for host git.
            job.Status = RunnerJobStatus.Building;

            // Coolify lookup runs before spawn so the env vars can be passed as RemoteEnv
            var remoteEnv = new Dictionary<string, string>
            {
                ["PKS_RUNNER"] = "true"
            };
            if (!string.IsNullOrEmpty(credentialSocketPath))
            {
                remoteEnv["GIT_ASKPASS"] = "/tmp/git-askpass.sh";
            }

            // Always issue a scoped PKS_TOKEN for the job — registry access and git credentials
            // work for any repo, not just those with a Coolify deployment.
            var jobId = $"{runId}-{Guid.NewGuid():N}";
            var coolifyBranch = lookupBranch ?? branch;
            remoteEnv["PKS_TOKEN_URL"] = "/var/run/pks-creds/creds.sock";
            var pksToken = _jobTokenService.CreateToken(
                registration.Owner, registration.Repository, coolifyBranch,
                "", "", jobId);

            _coolifyTokenStore.RegisterRelookup(jobId,
                () => LookupDeployableAppsAsync(registration, coolifyBranch, null, forceRefresh: true));
            try
            {
                onProgress?.Invoke($"Coolify lookup: {registration.Owner}/{registration.Repository}@{coolifyBranch} (all environments)");
                var allApps = await LookupDeployableAppsAsync(registration, coolifyBranch, onProgress);
                if (allApps.Count > 0)
                {
                    var defaultApp = allApps.FirstOrDefault(a =>
                        string.Equals(a.EnvironmentName, "production", StringComparison.OrdinalIgnoreCase))
                        ?? allApps[0];
                    remoteEnv["COOLIFY_APP_FQDN"] = defaultApp.Fqdn;
                    remoteEnv["COOLIFY_ENVIRONMENT"] = defaultApp.EnvironmentName;

                    _coolifyTokenStore.RegisterAll(jobId, allApps);

                    onProgress?.Invoke($"Coolify proxy configured for {allApps.Count} app(s) across environments [scoped JWT]");
                    _logger.LogInformation("Prepared scoped PKS_TOKEN for {Count} app(s) matching {Owner}/{Repo}@{Branch} (jobId={JobId})",
                        allApps.Count, registration.Owner, registration.Repository, coolifyBranch, jobId);
                }
                else
                {
                    _logger.LogInformation("No Coolify apps for {Owner}/{Repo}@{Branch} — PKS_TOKEN issued for registry/git access only (jobId={JobId})",
                        registration.Owner, registration.Repository, coolifyBranch, jobId);
                }
            }
            catch (Exception ex)
            {
                // The job still runs — most jobs never deploy, and registry and git access do not
                // depend on Coolify. But the failure is recorded against the job, so a deploy step
                // gets this message (and a retry) from the broker instead of an empty "app not found".
                _coolifyTokenStore.RegisterLookupFailure(jobId, CoolifyLookupFailure.From(ex));
                _logger.LogError(ex, "Coolify lookup failed for {Owner}/{Repo}@{Branch} — PKS_TOKEN still valid for registry/git access",
                    registration.Owner, registration.Repository, coolifyBranch);
                onProgress?.Invoke($"ERROR: Coolify lookup failed (deploys from this job will retry it, then fail with this reason): {ex.Message}");
            }

            Dictionary<string, string>? idLabels = containerName != null
                ? new Dictionary<string, string>
                {
                    ["pks.runner.name"] = containerName,
                    ["pks.runner.owner"] = registration.Owner,
                    ["pks.runner.repo"] = registration.Repository
                }
                : null;

            var spawnOptions = new DevcontainerSpawnOptions
            {
                ProjectName = registration.Repository,
                ProjectPath = string.Empty,
                DevcontainerPath = string.Empty,
                LaunchVsCode = false,
                ReuseExisting = false,
                CopySourceFiles = false,
                UseBootstrapContainer = true,
                CredentialSocketPath = credentialSocketPath,
                GitUrl = GitCloneUrl.ForRepository(
                    $"{registration.Owner}/{registration.Repository}", SecretValue.From(accessToken)),
                GitBranch = branch,
                RemoteEnv = remoteEnv,
                IdLabels = idLabels,
                RemoveExistingContainer = containerName == null
            };

            onProgress?.Invoke($"Spawning devcontainer for {registration.Owner}/{registration.Repository}@{branch}...");
            _logger.LogInformation("Spawning devcontainer via SpawnLocalAsync for {Owner}/{Repo}@{Branch}",
                registration.Owner, registration.Repository, branch);

            var spawnResult = await _spawnerService.SpawnLocalAsync(spawnOptions, onProgress);

            if (!spawnResult.Success)
            {
                var errorMsg = spawnResult.Errors.Count > 0 ? string.Join("; ", spawnResult.Errors) : spawnResult.Message;
                onProgress?.Invoke($"Devcontainer spawn failed: {errorMsg}");
                _logger.LogError("SpawnLocalAsync failed for {Owner}/{Repo}@{Branch}: {Error}",
                    registration.Owner, registration.Repository, branch, errorMsg);
                job.Status = RunnerJobStatus.Failed;
                return job;
            }

            var containerId = spawnResult.ContainerId!;
            job.ContainerId = containerId;
            job.VolumeName = spawnResult.VolumeName;
            if (containerName != null)
                job.ContainerName = containerName;
            onProgress?.Invoke($"Devcontainer ready: container {containerId[..Math.Min(12, containerId.Length)]}");

            // Write the askpass script if credential socket is mounted
            if (!string.IsNullOrEmpty(credentialSocketPath))
            {
                await WriteAskpassScriptAsync(containerId, onProgress, cancellationToken);
            }

            // Step 3: Install the GitHub Actions runner inside the container
            onProgress?.Invoke("Installing latest GitHub Actions runner in container...");
            _logger.LogInformation("Installing runner in container {ContainerId}", containerId);

            var runnerInstallPath = $"{await ResolveRunnerRootAsync(containerId, onProgress, cancellationToken)}/actions-runner";

            var installArgs = BuildRunnerInstallDockerArgs(containerId, runnerInstallPath);
            var installResult = await _processRunner.RunAsync("docker", installArgs, null, cancellationToken);

            if (installResult.ExitCode != 0)
            {
                var errorMsg = installResult.StandardError?.Trim();
                onProgress?.Invoke($"Runner install failed (exit {installResult.ExitCode}): {errorMsg}");
                _logger.LogError("Runner installation failed with exit code {ExitCode}: {StdErr}",
                    installResult.ExitCode, installResult.StandardError);
                job.Status = RunnerJobStatus.Failed;
                return job;
            }

            onProgress?.Invoke("Runner binary installed");

            // Step 4: Start the runner with JIT config
            job.Status = RunnerJobStatus.Running;
            onProgress?.Invoke("Starting runner with JIT config (waiting for job to complete)...");
            _logger.LogInformation("Starting runner in container {ContainerId} for run {RunId}", containerId, runId);

            // Write the JIT config to a file inside the container to avoid shell escaping issues
            var writeConfigArgs = $"exec {containerId} bash -c \"echo '{encodedJitConfig}' > {runnerInstallPath}/.jitconfig\"";
            await _processRunner.RunAsync("docker", writeConfigArgs, null, cancellationToken);

            // Run the runner with RUNNER_ALLOW_RUNASROOT and per-job PKS_TOKEN
            var envFlags = "-e RUNNER_ALLOW_RUNASROOT=1";
            if (!string.IsNullOrEmpty(pksToken))
                envFlags += $" -e PKS_TOKEN={pksToken} -e PKS_TOKEN_URL=/var/run/pks-creds/creds.sock";
            var runArgs = $"exec -w {runnerInstallPath} {envFlags} {containerId} bash -c \"./run.sh --jitconfig $(cat .jitconfig) 2>&1\"";
            var runResult = await _processRunner.RunAsync("docker", runArgs, null, cancellationToken);

            // Always log the runner output for debugging
            var stdout = runResult.StandardOutput?.Trim();
            var stderr = runResult.StandardError?.Trim();
            if (!string.IsNullOrEmpty(stdout))
                onProgress?.Invoke($"Runner output: {stdout}");
            if (!string.IsNullOrEmpty(stderr))
                onProgress?.Invoke($"Runner stderr: {stderr}");

            _logger.LogInformation("Runner exit code {ExitCode} for run {RunId}. stdout: {StdOut}, stderr: {StdErr}",
                runResult.ExitCode, runId, stdout, stderr);

            // Step 5: Runner has exited - determine outcome
            if (runResult.ExitCode == 0 && !string.IsNullOrEmpty(stdout) && stdout.Contains("Runner.Listener"))
            {
                job.Status = RunnerJobStatus.Completed;
                onProgress?.Invoke("Runner completed successfully");
            }
            else if (runResult.ExitCode == 0 && string.IsNullOrEmpty(stdout))
            {
                // Runner exited 0 but produced no output — likely didn't actually start
                job.Status = RunnerJobStatus.Failed;
                onProgress?.Invoke("Runner exited with code 0 but produced no output — may not have started properly");
            }
            else if (runResult.ExitCode == 0)
            {
                job.Status = RunnerJobStatus.Completed;
                onProgress?.Invoke("Runner completed successfully");
            }
            else
            {
                job.Status = RunnerJobStatus.Failed;
                var details = !string.IsNullOrEmpty(stderr) ? stderr : stdout;
                onProgress?.Invoke($"Runner exited with code {runResult.ExitCode}: {details}");
            }

            // Step 6: Cleanup (skip for named containers)
            if (containerName == null)
            {
                onProgress?.Invoke("Cleaning up container and clone directory...");
                await CleanupJobAsync(job, cancellationToken);
                onProgress?.Invoke("Cleanup complete");
            }
            else
            {
                onProgress?.Invoke($"Keeping named container '{containerName}' alive for reuse");
            }

            return job;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Job {JobId} was cancelled", job.JobId);
            job.Status = RunnerJobStatus.Failed;
            onProgress?.Invoke("Job cancelled. Cleaning up...");

            // Best-effort cleanup on cancellation
            try
            {
                await CleanupJobAsync(job, CancellationToken.None);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "Cleanup after cancellation failed for job {JobId}", job.JobId);
            }

            return job;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during job execution for run {RunId}", runId);
            job.Status = RunnerJobStatus.Failed;
            onProgress?.Invoke($"Error: {ex.Message}");

            // Best-effort cleanup on failure
            try
            {
                await CleanupJobAsync(job, CancellationToken.None);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "Cleanup after failure failed for job {JobId}", job.JobId);
            }

            return job;
        }
    }

    /// <inheritdoc/>
    public async Task<RunnerJobState> ExecuteJobInExistingContainerAsync(
        RunnerRegistration registration,
        long runId,
        long jobId,
        string branch,
        string containerId,
        string clonePath,
        string containerName,
        string encodedJitConfig,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default,
        string? credentialSocketPath = null,
        string? lookupBranch = null)
    {
        var job = new RunnerJobState
        {
            Registration = registration,
            RunId = runId,
            WorkflowJobId = jobId,
            Branch = branch,
            ContainerId = containerId,
            ClonePath = clonePath,
            ContainerName = containerName,
            StartedAt = DateTime.UtcNow,
            Status = RunnerJobStatus.Running
        };

        var runnerRoot = await ResolveRunnerRootAsync(containerId, onProgress, cancellationToken);
        var runnerPath = $"{runnerRoot}/actions-runner-{jobId}";

        try
        {
            // Write/update the askpass script if credential socket is available
            if (!string.IsNullOrEmpty(credentialSocketPath))
            {
                await WriteAskpassScriptAsync(containerId, onProgress, cancellationToken);
            }

            // Always issue a scoped PKS_TOKEN — registry/git access works for any repo.
            var coolifyBranch = lookupBranch ?? branch;
            var coolifyJobId = $"{runId}-{jobId}-{Guid.NewGuid():N}";
            var pksToken = _jobTokenService.CreateToken(
                registration.Owner, registration.Repository, coolifyBranch,
                "", "", coolifyJobId);

            _coolifyTokenStore.RegisterRelookup(coolifyJobId,
                () => LookupDeployableAppsAsync(registration, coolifyBranch, null, forceRefresh: true));
            try
            {
                onProgress?.Invoke($"Coolify lookup: {registration.Owner}/{registration.Repository}@{coolifyBranch} (all environments)");
                var allApps = await LookupDeployableAppsAsync(registration, coolifyBranch, onProgress);
                if (allApps.Count > 0)
                {
                    _coolifyTokenStore.RegisterAll(coolifyJobId, allApps);

                    onProgress?.Invoke($"Coolify proxy configured for {allApps.Count} app(s) across environments [scoped JWT]");
                    _logger.LogInformation("Prepared scoped PKS_TOKEN for {Count} app(s) in existing container (jobId={JobId})",
                        allApps.Count, coolifyJobId);
                }
                else
                {
                    _logger.LogInformation("No Coolify apps for {Owner}/{Repo}@{Branch} — PKS_TOKEN issued for registry/git access only (jobId={JobId})",
                        registration.Owner, registration.Repository, coolifyBranch, coolifyJobId);
                }
            }
            catch (Exception ex)
            {
                _coolifyTokenStore.RegisterLookupFailure(coolifyJobId, CoolifyLookupFailure.From(ex));
                _logger.LogError(ex, "Coolify lookup failed for {Owner}/{Repo}@{Branch} in existing container — PKS_TOKEN still valid",
                    registration.Owner, registration.Repository, coolifyBranch);
                onProgress?.Invoke($"ERROR: Coolify lookup failed (deploys from this job will retry it, then fail with this reason): {ex.Message}");
            }

            // Step 1: Install the GitHub Actions runner to a unique path
            onProgress?.Invoke($"Installing latest GitHub Actions runner in existing container {containerId[..Math.Min(12, containerId.Length)]}...");
            _logger.LogInformation("Installing runner to {RunnerPath} in container {ContainerId} for job {JobId}",
                runnerPath, containerId, jobId);

            var installArgs = BuildRunnerInstallDockerArgs(containerId, runnerPath);
            var installResult = await _processRunner.RunAsync("docker", installArgs, null, cancellationToken);

            if (installResult.ExitCode != 0)
            {
                var errorMsg = installResult.StandardError?.Trim();
                onProgress?.Invoke($"Runner install failed (exit {installResult.ExitCode}): {errorMsg}");
                _logger.LogError("Runner installation failed with exit code {ExitCode}: {StdErr}",
                    installResult.ExitCode, installResult.StandardError);
                job.Status = RunnerJobStatus.Failed;
                return job;
            }

            onProgress?.Invoke("Runner binary installed");

            // Step 2: Start the runner with JIT config
            onProgress?.Invoke("Starting runner with JIT config (waiting for job to complete)...");
            _logger.LogInformation("Starting runner in container {ContainerId} for run {RunId}, job {JobId}",
                containerId, runId, jobId);

            var writeConfigArgs = $"exec {containerId} bash -c \"echo '{encodedJitConfig}' > {runnerPath}/.jitconfig\"";
            await _processRunner.RunAsync("docker", writeConfigArgs, null, cancellationToken);

            var envFlags2 = "-e RUNNER_ALLOW_RUNASROOT=1";
            if (!string.IsNullOrEmpty(pksToken))
                envFlags2 += $" -e PKS_TOKEN={pksToken} -e PKS_TOKEN_URL=/var/run/pks-creds/creds.sock";
            var runArgs = $"exec -w {runnerPath} {envFlags2} {containerId} bash -c \"./run.sh --jitconfig $(cat .jitconfig) 2>&1\"";
            var runResult = await _processRunner.RunAsync("docker", runArgs, null, cancellationToken);

            var stdout = runResult.StandardOutput?.Trim();
            var stderr = runResult.StandardError?.Trim();
            if (!string.IsNullOrEmpty(stdout))
                onProgress?.Invoke($"Runner output: {stdout}");
            if (!string.IsNullOrEmpty(stderr))
                onProgress?.Invoke($"Runner stderr: {stderr}");

            _logger.LogInformation("Runner exit code {ExitCode} for run {RunId}, job {JobId}. stdout: {StdOut}, stderr: {StdErr}",
                runResult.ExitCode, runId, jobId, stdout, stderr);

            // Step 3: Determine outcome
            if (runResult.ExitCode == 0 && !string.IsNullOrEmpty(stdout) && stdout.Contains("Runner.Listener"))
            {
                job.Status = RunnerJobStatus.Completed;
                onProgress?.Invoke("Runner completed successfully");
            }
            else if (runResult.ExitCode == 0 && string.IsNullOrEmpty(stdout))
            {
                job.Status = RunnerJobStatus.Failed;
                onProgress?.Invoke("Runner exited with code 0 but produced no output — may not have started properly");
            }
            else if (runResult.ExitCode == 0)
            {
                job.Status = RunnerJobStatus.Completed;
                onProgress?.Invoke("Runner completed successfully");
            }
            else
            {
                job.Status = RunnerJobStatus.Failed;
                var details = !string.IsNullOrEmpty(stderr) ? stderr : stdout;
                onProgress?.Invoke($"Runner exited with code {runResult.ExitCode}: {details}");
            }

            // Step 4: Clean up the runner install directory only (container stays alive)
            onProgress?.Invoke($"Cleaning up runner directory {runnerPath}...");
            try
            {
                await _processRunner.RunAsync("docker", $"exec {containerId} rm -rf {runnerPath}", null, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to clean up runner directory {RunnerPath} in container {ContainerId}", runnerPath, containerId);
            }

            onProgress?.Invoke($"Keeping named container '{containerName}' alive for reuse");
            return job;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Job {JobId} was cancelled", job.JobId);
            job.Status = RunnerJobStatus.Failed;
            onProgress?.Invoke("Job cancelled");
            return job;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during job execution in existing container for run {RunId}, job {JobId}", runId, jobId);
            job.Status = RunnerJobStatus.Failed;
            onProgress?.Invoke($"Error: {ex.Message}");
            return job;
        }
    }

    /// <inheritdoc/>
    public async Task CleanupJobAsync(RunnerJobState job, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(job.ContainerName))
        {
            _logger.LogInformation("Skipping cleanup for named container '{Name}' (job {JobId})", job.ContainerName, job.JobId);
            return;
        }

        _logger.LogInformation("Cleaning up job {JobId}", job.JobId);

        // Recover the devcontainerId from the container's mounts BEFORE removing it. The devcontainer
        // CLI derives that id by hashing the --id-label set, and never reports it back, so the only
        // remaining trace is the names of the feature volumes it created — and those disappear from
        // reach the moment the container is gone. Missing this step is what left 231 orphaned
        // dind-var-lib-docker-* volumes, 319 GB, on the si14agents host.
        var featureVolumes = await ResolveFeatureVolumesAsync(job.ContainerId, cancellationToken);

        // Remove the Docker container (ignore errors)
        if (!string.IsNullOrEmpty(job.ContainerId))
        {
            try
            {
                var rmResult = await _processRunner.RunAsync("docker", $"rm -f -v {job.ContainerId}", null, cancellationToken);
                if (rmResult.ExitCode != 0)
                {
                    _logger.LogWarning("docker rm failed for container {ContainerId}: {StdErr}",
                        job.ContainerId, rmResult.StandardError);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to remove container {ContainerId}", job.ContainerId);
            }
        }

        // Remove the clone directory (legacy path — new jobs use volumes, not host clone dirs)
        if (!string.IsNullOrEmpty(job.ClonePath) && Directory.Exists(job.ClonePath))
        {
            try
            {
                Directory.Delete(job.ClonePath, recursive: true);
                _logger.LogInformation("Removed clone directory {Path}", job.ClonePath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to remove clone directory {Path}", job.ClonePath);
            }
        }

        // Remove the Docker volume created by SpawnLocalAsync
        if (!string.IsNullOrEmpty(job.VolumeName))
        {
            try
            {
                var rmVolumeResult = await _processRunner.RunAsync("docker", $"volume rm {job.VolumeName}", null, cancellationToken);
                if (rmVolumeResult.ExitCode != 0)
                {
                    _logger.LogWarning("docker volume rm failed for {VolumeName}: {StdErr}",
                        job.VolumeName, rmVolumeResult.StandardError);
                }
                else
                {
                    _logger.LogInformation("Removed Docker volume {VolumeName}", job.VolumeName);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to remove Docker volume {VolumeName}", job.VolumeName);
            }
        }

        // Remove the devcontainerId-keyed feature volumes. job.VolumeName above covers only the
        // workspace volume; the inner Docker daemon's image store lives in dind-var-lib-docker-*,
        // which is where the tens of gigabytes per job actually accumulate.
        foreach (var volume in featureVolumes)
        {
            try
            {
                var result = await _processRunner.RunAsync("docker", $"volume rm {volume}", null, cancellationToken);
                if (result.ExitCode == 0)
                {
                    _logger.LogInformation("Removed feature volume {VolumeName}", volume);
                }
                else if (!result.StandardError.Contains("no such volume", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("docker volume rm failed for {VolumeName}: {StdErr}",
                        volume, result.StandardError.Trim());
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to remove feature volume {VolumeName}", volume);
            }
        }
    }

    /// <summary>
    /// The devcontainerId-keyed volumes attached to <paramref name="containerId"/> that this job owns
    /// and may delete once the container is gone.
    ///
    /// <para>Session transcripts (<c>claude-code-config-*</c>) are deliberately left behind: Brain/ASF
    /// ingests them, and reclaiming their ~1 MB per job is not worth losing a session recording.</para>
    /// </summary>
    /// <summary>
    /// Every Coolify application this job is allowed to deploy: the ones built from the registered
    /// repository itself, plus the ones built from any repository listed in
    /// <see cref="RunnerRegistration.DeployRepositories"/>.
    ///
    /// The second list is what makes a coordination repository deployable. Its release workflow runs
    /// in a repository that owns no Coolify application — the application is built from the
    /// submodule's repository — so a lookup limited to the registered repository finds nothing to
    /// deploy. Entries may pin a branch (<c>owner/repo@branch</c>); without one they follow the
    /// job's own branch, which is the common case where a release on <c>main</c> deploys the app
    /// tracking <c>main</c>.
    ///
    /// A malformed entry is logged and skipped. A Coolify that did not answer is not: that would
    /// register a list missing this repository's applications as if it were complete, so the
    /// <see cref="CoolifyLookupException"/> propagates and the job records the failure.
    /// </summary>
    private async Task<List<CoolifyAppMatch>> LookupDeployableAppsAsync(
        RunnerRegistration registration,
        string branch,
        Action<string>? onProgress,
        bool forceRefresh = false)
    {
        var apps = forceRefresh
            ? await _coolifyLookup.FindAllAppsAsync(registration.Owner, registration.Repository, branch, forceRefresh: true)
            : await _coolifyLookup.FindAllAppsAsync(registration.Owner, registration.Repository, branch);

        foreach (var entry in registration.DeployRepositories ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;

            var (slug, pinnedBranch) = ParseDeployRepository(entry);
            var parts = slug.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                _logger.LogWarning("Ignoring deploy repository '{Entry}' on {Owner}/{Repo}: expected owner/repo[@branch]",
                    entry, registration.Owner, registration.Repository);
                continue;
            }

            var extraBranch = pinnedBranch ?? branch;
            try
            {
                onProgress?.Invoke($"Coolify lookup: {slug}@{extraBranch} (deploy repository of {registration.Owner}/{registration.Repository})");
                var extra = forceRefresh
                    ? await _coolifyLookup.FindAllAppsAsync(parts[0], parts[1], extraBranch, forceRefresh: true)
                    : await _coolifyLookup.FindAllAppsAsync(parts[0], parts[1], extraBranch);

                foreach (var app in extra)
                {
                    if (apps.Any(a => string.Equals(a.Uuid, app.Uuid, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    apps.Add(app);
                }

                _logger.LogInformation("Deploy repository {Slug}@{Branch} contributed {Count} app(s) to {Owner}/{Repo}",
                    slug, extraBranch, extra.Count, registration.Owner, registration.Repository);
            }
            catch (CoolifyLookupException)
            {
                // Coolify did not answer. Skipping this repository would register an incomplete list
                // as if it were complete — the deployable of a coordination repository lives here.
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Coolify lookup failed for deploy repository {Slug}@{Branch}", slug, extraBranch);
                onProgress?.Invoke($"Warning: Coolify lookup failed for {slug}: {ex.Message}");
            }
        }

        return apps;
    }

    /// <summary>Splits <c>owner/repo@branch</c> into its slug and branch. The <c>@</c> is optional.</summary>
    internal static (string Slug, string? Branch) ParseDeployRepository(string entry)
    {
        var text = entry.Trim();
        var at = text.LastIndexOf('@');
        return at > 0
            ? (text[..at].Trim(), text[(at + 1)..].Trim())
            : (text, null);
    }

    private async Task<IReadOnlyList<string>> ResolveFeatureVolumesAsync(string? containerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(containerId))
        {
            return Array.Empty<string>();
        }

        try
        {
            var inspect = await _processRunner.RunAsync(
                "docker",
                RunnerReaperParsing.InspectArguments(containerId),
                null,
                cancellationToken);

            if (inspect.ExitCode != 0)
            {
                _logger.LogWarning("docker inspect failed for {ContainerId}; feature volumes may leak: {StdErr}",
                    containerId, inspect.StandardError.Trim());
                return Array.Empty<string>();
            }

            var info = RunnerReaperParsing.ParseInspectLine(inspect.StandardOutput.Trim());
            if (info is null)
            {
                return Array.Empty<string>();
            }

            // IncludeWorkspaces stays false here: the workspace volume is removed separately, by the
            // name the job recorded, so it is never guessed at from a prefix.
            return RunnerReaperParsing.ReapableVolumes(info, new ReapOptions());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve feature volumes for container {ContainerId}", containerId);
            return Array.Empty<string>();
        }
    }

    /// <inheritdoc/>
    public async Task<List<NamedContainerEntry>> DiscoverNamedContainersAsync(CancellationToken cancellationToken = default)
    {
        var entries = new List<NamedContainerEntry>();

        try
        {
            // Find running containers with pks.runner.name label
            var psResult = await _processRunner.RunAsync("docker",
                "ps --filter label=pks.runner.name --filter status=running --format {{.ID}}",
                null, cancellationToken);

            if (psResult.ExitCode != 0 || string.IsNullOrWhiteSpace(psResult.StandardOutput))
                return entries;

            var containerIds = psResult.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var containerId in containerIds)
            {
                try
                {
                    // Read labels from the container
                    var inspectResult = await _processRunner.RunAsync("docker",
                        $"inspect --format {{{{index .Config.Labels \"pks.runner.name\"}}}}|{{{{index .Config.Labels \"pks.runner.owner\"}}}}|{{{{index .Config.Labels \"pks.runner.repo\"}}}} {containerId}",
                        null, cancellationToken);

                    if (inspectResult.ExitCode != 0 || string.IsNullOrWhiteSpace(inspectResult.StandardOutput))
                        continue;

                    var parts = inspectResult.StandardOutput.Trim().Split('|');
                    if (parts.Length < 3 || string.IsNullOrEmpty(parts[0]))
                        continue;

                    var entry = new NamedContainerEntry
                    {
                        Name = parts[0],
                        ContainerId = containerId,
                        Owner = parts[1],
                        Repository = parts[2],
                        CreatedAt = DateTime.UtcNow,
                        LastUsedAt = DateTime.UtcNow
                    };

                    entries.Add(entry);
                    _logger.LogInformation("Discovered named container '{Name}' in container {ContainerId}", entry.Name, containerId);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to inspect container {ContainerId} for labels", containerId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to discover named containers");
        }

        return entries;
    }

    /// <summary>
    /// Writes the git-askpass.sh script into a container so that git operations
    /// can retrieve credentials from the credential server Unix socket.
    /// </summary>
    private async Task WriteAskpassScriptAsync(
        string containerId,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        // The askpass script fetches credentials from the Unix socket and extracts the password.
        // We base64-encode it to avoid all shell escaping issues with nested quotes and special chars.
        // Both scripts come from GitCredentialHelperScript so this path and the agentics spawner
        // stay in step -- they had already drifted into two subtly different copies.
        var base64 = GitCredentialHelperScript.Encode(GitCredentialHelperScript.Askpass);
        var writeAskpassArgs = $"exec {containerId} sh -c \"echo {base64} | base64 -d > {GitCredentialHelperScript.AskpassPath} && chmod +x {GitCredentialHelperScript.AskpassPath}\"";
        var askpassResult = await _processRunner.RunAsync("docker", writeAskpassArgs, null, cancellationToken);

        if (askpassResult.ExitCode == 0)
        {
            onProgress?.Invoke($"GIT_ASKPASS script written to {GitCredentialHelperScript.AskpassPath}");
            _logger.LogInformation("Wrote git-askpass.sh to container {ContainerId}", containerId);

            // Set core.askpass in git config
            var gitConfigArgs = $"exec {containerId} git config --global core.askpass {GitCredentialHelperScript.AskpassPath}";
            await _processRunner.RunAsync("docker", gitConfigArgs, null, cancellationToken);

            // Write a proper git credential helper that speaks the git-credential protocol
            var credBase64 = GitCredentialHelperScript.Encode(GitCredentialHelperScript.CredentialHelper);
            var writeCredHelper = $"exec {containerId} sh -c \"echo {credBase64} | base64 -d > {GitCredentialHelperScript.HelperPath} && chmod +x {GitCredentialHelperScript.HelperPath}\"";
            await _processRunner.RunAsync("docker", writeCredHelper, null, cancellationToken);

            // Make git send the repository path along with the host. Without it every repo on
            // github.com looks the same to the credential server, and a GitHub App token -- which
            // is scoped to one repository -- cannot be narrowed to the right one.
            await _processRunner.RunAsync(
                "docker", $"exec {containerId} git {GitCredentialHelperScript.UseHttpPathConfigArgs}", null, cancellationToken);

            // Unset any system-level credential helpers (e.g. git-credential-manager from /etc/gitconfig)
            // that would run before ours and hang waiting for interactive input
            var unsetSystemHelper = $"exec --user root {containerId} git config --system --unset-all credential.helper";
            var unsetResult = await _processRunner.RunAsync("docker", unsetSystemHelper, null, cancellationToken);
            if (unsetResult.ExitCode == 0)
            {
                onProgress?.Invoke("Removed system-level credential helpers (e.g. git-credential-manager)");
                _logger.LogInformation("Unset system credential.helper in container {ContainerId}", containerId);
            }

            // Set the credential helper globally — this is the most reliable method as it
            // speaks the proper git-credential protocol and won't be overridden by the runner
            var credHelperConfig = $"exec {containerId} git config --global credential.helper {GitCredentialHelperScript.HelperPath}";
            var credResult = await _processRunner.RunAsync("docker", credHelperConfig, null, cancellationToken);
            if (credResult.ExitCode == 0)
            {
                onProgress?.Invoke($"git credential helper configured: {GitCredentialHelperScript.HelperPath}");
                _logger.LogInformation("Set git credential.helper in container {ContainerId}", containerId);
            }
        }
        else
        {
            _logger.LogWarning("Failed to write git-askpass.sh to container {ContainerId}: {StdErr}",
                containerId, askpassResult.StandardError);
            onProgress?.Invoke($"Warning: Failed to write askpass script: {askpassResult.StandardError}");
        }
    }

    /// <summary>
    /// Parses the container ID from the JSON output of 'devcontainer up'
    /// </summary>
    private string? ParseContainerId(string devcontainerOutput)
    {
        try
        {
            // devcontainer up outputs JSON like: {"outcome":"success","containerId":"abc123",...}
            // The output may contain non-JSON lines before the JSON, so find the JSON object
            var jsonStart = devcontainerOutput.IndexOf('{');
            if (jsonStart < 0)
                return null;

            var jsonEnd = devcontainerOutput.LastIndexOf('}');
            if (jsonEnd < 0)
                return null;

            var json = devcontainerOutput[jsonStart..(jsonEnd + 1)];

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("containerId", out var containerIdElement))
            {
                return containerIdElement.GetString();
            }

            return null;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse devcontainer up JSON output");
            return null;
        }
    }
}

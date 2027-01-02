using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Runner.Threads;
using PKS.Infrastructure.Services.Security;
using Spectre.Console;

namespace PKS.Infrastructure.Services;

/// <summary>
/// Service for spawning devcontainers in Docker volumes
/// </summary>
public class DevcontainerSpawnerService : IDevcontainerSpawnerService
{
    private readonly ILogger<DevcontainerSpawnerService> _logger;
    private readonly IDockerClient _dockerClient;
    private readonly IAnsiConsole? _console;
    private readonly IConfigurationHashService _configHashService;
    private readonly ISshCommandRunner? _sshCommandRunner;
    private readonly PKS.Infrastructure.Services.Templates.IDevcontainerTemplateRendererService? _templateRenderer;

    /// <summary>
    /// For steps that download on a machine's first job. The bootstrap image alone is several hundred
    /// MB, which an ordinary home connection does not fetch within the default 120 seconds.
    /// </summary>
    internal const int DownloadTimeoutSeconds = 1800;

    /// <summary>
    /// <c>devcontainer up</c> pulls or builds the project's own image, which can be several GB.
    /// </summary>
    internal const int DevcontainerUpTimeoutSeconds = 3600;

    /// <summary>
    /// Initializes a new instance of the <see cref="DevcontainerSpawnerService"/> class
    /// </summary>
    /// <param name="logger">Logger for diagnostic output</param>
    /// <param name="dockerClient">Docker client for container operations</param>
    /// <param name="configHashService">Service for computing configuration hashes</param>
    /// <param name="console">Optional console for progress indicators</param>
    /// <param name="sshCommandRunner">Optional SSH command runner for remote spawning</param>
    /// <param name="templateRenderer">Optional renderer that resolves a DevcontainerTemplateRef into in-memory files.</param>
    public DevcontainerSpawnerService(
        ILogger<DevcontainerSpawnerService> logger,
        IDockerClient dockerClient,
        IConfigurationHashService configHashService,
        IAnsiConsole? console = null,
        ISshCommandRunner? sshCommandRunner = null,
        PKS.Infrastructure.Services.Templates.IDevcontainerTemplateRendererService? templateRenderer = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dockerClient = dockerClient ?? throw new ArgumentNullException(nameof(dockerClient));
        _configHashService = configHashService ?? throw new ArgumentNullException(nameof(configHashService));
        _console = console;
        _sshCommandRunner = sshCommandRunner;
        _templateRenderer = templateRenderer;
    }

    /// <inheritdoc/>
    public async Task<DevcontainerSpawnResult> SpawnLocalAsync(DevcontainerSpawnOptions options, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var startTime = DateTime.UtcNow;
        var result = new DevcontainerSpawnResult
        {
            CompletedStep = DevcontainerSpawnStep.None
        };

        string? volumeName = null;
        string? bootstrapPath = null;
        BootstrapContainerInfo? bootstrapContainer = null;

        try
        {
            _logger.LogInformation("Starting devcontainer spawn for project: {ProjectName}", options.ProjectName);

            // Step 1: Pre-flight checks - Docker availability
            onProgress?.Invoke("Checking Docker availability...");
            _logger.LogInformation("Checking Docker availability...");
            result.CompletedStep = DevcontainerSpawnStep.DockerCheck;

            var dockerCheck = await CheckDockerAvailabilityAsync();
            if (!dockerCheck.IsAvailable || !dockerCheck.IsRunning)
            {
                result.Success = false;
                result.Message = "Docker is not available or not running";
                result.Errors.Add(dockerCheck.Message);
                return result;
            }

            _logger.LogInformation("Docker is available (version: {Version})", dockerCheck.Version);

            // Step 2: Check devcontainer CLI
            onProgress?.Invoke("Checking devcontainer CLI...");
            _logger.LogInformation("Checking devcontainer CLI...");
            result.CompletedStep = DevcontainerSpawnStep.DevcontainerCliCheck;

            var cliInstalled = await IsDevcontainerCliInstalledAsync();
            for (var attempt = 2; !cliInstalled && attempt <= 3; attempt++)
            {
                // A false "not installed" fails the whole job, and the CLI does not
                // disappear between two checks a few seconds apart.
                _logger.LogWarning("devcontainer CLI check failed; retrying ({Attempt}/3)", attempt);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
                cliInstalled = await IsDevcontainerCliInstalledAsync();
            }
            if (!cliInstalled)
            {
                result.Success = false;
                result.Message = "devcontainer CLI is not installed";
                result.Errors.Add("Please install the devcontainer CLI: npm install -g @devcontainers/cli");
                return result;
            }

            _logger.LogInformation("devcontainer CLI is installed");

            // Compute configuration hash for change detection.
            // Skip when ProjectPath is empty (e.g. GitUrl flow — devcontainer.json is inside the volume).
            string? configHash = null;
            if (!string.IsNullOrEmpty(options.ProjectPath))
            {
                onProgress?.Invoke("Computing configuration hash...");
                _logger.LogInformation("Computing configuration hash...");
                try
                {
                    var devcontainerPath = Path.Combine(options.ProjectPath, ".devcontainer");
                    var hashResult = await _configHashService.ComputeConfigurationHashWithDetailsAsync(
                        options.ProjectPath,
                        devcontainerPath);

                    configHash = hashResult.Hash;
                    _logger.LogInformation("Configuration hash computed: {Hash} (from {FileCount} files)",
                        configHash.Substring(0, 16) + "...",
                        hashResult.IncludedFiles.Count);

                    foreach (var file in hashResult.IncludedFiles)
                    {
                        _logger.LogDebug("  - {File}: {Hash}", file, hashResult.FileHashes[file].Substring(0, 8));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to compute configuration hash, continuing without hash");
                    // Continue without hash - not a critical failure
                }
            } // end if (!string.IsNullOrEmpty(options.ProjectPath))

            // Check for existing container if reuse is enabled
            if (options.ReuseExisting)
            {
                var existing = await FindExistingContainerAsync(options.ProjectPath);
                if (existing != null)
                {
                    _logger.LogInformation("Found existing container: {ContainerId}", existing.ContainerId);

                    // Check if configuration has changed
                    bool configChanged = false;
                    if (configHash != null)
                    {
                        var storedHash = await GetContainerLabelAsync(existing.ContainerId, "devcontainer.config.hash");
                        if (storedHash != null && storedHash != configHash)
                        {
                            configChanged = true;
                            _logger.LogWarning("Configuration has changed! Stored hash: {StoredHash}, Current hash: {CurrentHash}",
                                storedHash.Substring(0, 16) + "...",
                                configHash.Substring(0, 16) + "...");
                        }
                        else if (storedHash == configHash)
                        {
                            _logger.LogInformation("Configuration unchanged (hash match)");
                        }
                        else
                        {
                            _logger.LogWarning("No stored hash found in container labels (container may be from older version)");
                        }
                    }

                    // Determine rebuild action based on configuration changes and rebuild behavior
                    bool shouldRebuild = false;

                    if (configChanged)
                    {
                        switch (options.RebuildBehavior)
                        {
                            case RebuildBehavior.Always:
                                _logger.LogInformation("Rebuild forced via --rebuild flag");
                                shouldRebuild = true;
                                break;

                            case RebuildBehavior.Never:
                                _logger.LogInformation("Skipping rebuild via --no-rebuild flag, reusing existing container");
                                shouldRebuild = false;
                                break;

                            case RebuildBehavior.Auto:
                                // Auto: Rebuild when config changed
                                _logger.LogInformation("Configuration changed, triggering automatic rebuild");
                                shouldRebuild = true;
                                break;

                            case RebuildBehavior.Prompt:
                                // Prompt: This would require user interaction (console prompt)
                                // For now, default to rebuild when config changed
                                _logger.LogInformation("Configuration changed, triggering rebuild (prompt mode not yet implemented)");
                                shouldRebuild = true;
                                break;
                        }
                    }
                    else if (options.RebuildBehavior == RebuildBehavior.Always)
                    {
                        // Force rebuild even if config unchanged
                        _logger.LogInformation("Force rebuild requested via --rebuild flag");
                        shouldRebuild = true;
                    }

                    // If rebuild is needed, trigger rebuild and return
                    if (shouldRebuild)
                    {
                        _logger.LogInformation("Rebuilding devcontainer...");
                        onProgress?.Invoke("Rebuilding devcontainer...");

                        return await RebuildDevcontainerAsync(options, existing.ContainerId, onProgress);
                    }

                    result.Success = true;
                    result.ContainerId = existing.ContainerId;
                    result.VolumeName = existing.VolumeName;
                    result.Message = "Reusing existing devcontainer";
                    result.CompletedStep = DevcontainerSpawnStep.Completed;
                    result.Duration = DateTime.UtcNow - startTime;

                    // Launch VS Code if requested
                    if (options.LaunchVsCode)
                    {
                        var vsCodeInfo = await CheckVsCodeInstallationAsync();
                        if (vsCodeInfo.IsInstalled && vsCodeInfo.ExecutablePath != null)
                        {
                            // TODO: Construct proper VS Code URI for existing container
                            _logger.LogInformation("VS Code launch requested for existing container");
                        }
                    }

                    return result;
                }
            }

            // Step 3: Create Docker volume
            onProgress?.Invoke("Creating Docker volume...");
            _logger.LogInformation("Creating Docker volume...");
            result.CompletedStep = DevcontainerSpawnStep.VolumeCreation;

            volumeName = options.VolumeName ?? GenerateVolumeName(options.ProjectName);
            var volumeLabels = new Dictionary<string, string>
            {
                { "devcontainer.project", options.ProjectName },
                { "pks.managed", "true" },
                { "devcontainer.created", DateTime.UtcNow.ToString("o") },
                { "vsch.local.repository.volume", volumeName }
            };
            foreach (var (key, value) in options.VolumeLabels ?? [])
                volumeLabels[key] = value;
            await CreateVolumeAsync(volumeName, volumeLabels);

            result.VolumeName = volumeName;
            _logger.LogInformation("Created volume: {VolumeName}", volumeName);

            DevcontainerUpResult upResult;

            // Choose workflow based on bootstrap container option
            if (options.UseBootstrapContainer)
            {
                // Bootstrap container workflow - cross-platform bash support
                _logger.LogInformation("Using bootstrap container workflow for cross-platform compatibility");

                // Step 4: Ensure bootstrap image exists
                onProgress?.Invoke("Ensuring bootstrap image exists...");
                _logger.LogInformation("Ensuring bootstrap image...");
                result.CompletedStep = DevcontainerSpawnStep.BootstrapImageCheck;

                var imageResult = await EnsureBootstrapImageAsync(onProgress);
                if (!imageResult.Success)
                {
                    result.Success = false;
                    result.Message = $"Failed to ensure bootstrap image: {imageResult.Message}";
                    result.Errors.Add(imageResult.Message);
                    await CleanupFailedSpawnAsync(volumeName, null);
                    return result;
                }

                if (imageResult.WasBuilt)
                {
                    _logger.LogInformation("Bootstrap image built in {Duration}s", imageResult.BuildDuration.TotalSeconds);
                }

                ct.ThrowIfCancellationRequested();

                // Step 5: Start bootstrap container
                onProgress?.Invoke("Starting bootstrap container...");
                _logger.LogInformation("Starting bootstrap container...");
                result.CompletedStep = DevcontainerSpawnStep.BootstrapContainerStart;

                var bootstrapConfig = new BootstrapContainerConfig
                {
                    ProjectName = options.ProjectName,
                    VolumeName = volumeName,
                    WorkspacePath = "/workspaces",  // Mount at parent directory, not project subdirectory
                    ImageName = "pks-devcontainer-bootstrap",
                    ImageTag = "latest",
                    ContainerNamePrefix = "pks-bootstrap",
                    MountDockerSocket = true,
                    Labels = new Dictionary<string, string>
                    {
                        { "pks.managed", "true" },
                        { "pks.bootstrap", "true" }
                    }
                };

                bootstrapContainer = await StartBootstrapContainerAsync(bootstrapConfig);
                _logger.LogInformation("Bootstrap container started: {ContainerId}", bootstrapContainer.ContainerId);

                // Step 6: Populate the volume — either by git-clone or by copying local files
                if (options.PersistentVolume && await HoldsWorkAsync(bootstrapContainer.ContainerId, options.ProjectName))
                {
                    onProgress?.Invoke("The volume already holds the repository");
                    _logger.LogInformation("Volume {VolumeName} already holds the repository, not cloning", volumeName);
                }
                else if (options.GitUrl.HasValue)
                {
                    onProgress?.Invoke($"Cloning {PKS.Infrastructure.Services.Runner.GitCloneUrl.Redact(options.GitUrl)} into volume...");
                    _logger.LogInformation("Cloning repository into volume {VolumeName}...", volumeName);
                    result.CompletedStep = DevcontainerSpawnStep.GitCloneIntoVolume;

                    await CloneIntoVolumeAsync(
                        volumeName,
                        options.GitUrl.Reveal()!,
                        options.GitBranch,
                        options.ProjectName,
                        onProgress,
                        options.CredentialSocketPath,
                        options.JobToken,
                        ct);

                    _logger.LogInformation("Repository cloned into volume");
                }
                else if (options.CopySourceFiles)
                {
                    onProgress?.Invoke("Copying source files to volume...");
                    _logger.LogInformation("Copying source files to volume via bootstrap container...");
                    result.CompletedStep = DevcontainerSpawnStep.FileCopyToBootstrap;

                    await CopyFilesToBootstrapVolumeAsync(
                        bootstrapContainer.ContainerId,
                        options.ProjectPath,
                        $"/workspaces/{options.ProjectName}");

                    _logger.LogInformation("Files copied to volume");
                }

                // Also for a project without a repository: an unmarked volume is emptied next time.
                if (options.PersistentVolume)
                    await ExecuteInBootstrapAsync(bootstrapContainer.ContainerId, $"touch {ClonedMarker}", timeoutSeconds: 30);

                // Step 6b: Ensure .devcontainer/devcontainer.json exists in the volume.
                // Resolution order: InlineDevcontainerFiles → DevcontainerTemplate (NuGet render)
                // → existing .devcontainer in repo → minimal default.
                await EnsureDevcontainerConfigAsync(
                    bootstrapContainer.ContainerId,
                    $"/workspaces/{options.ProjectName}",
                    options.InlineDevcontainerFiles,
                    options.DevcontainerTemplate,
                    options.ProjectName,
                    onProgress);

                if (options.RefuseHostAccess
                    && await RefuseHostAccessAsync(bootstrapContainer.ContainerId, $"/workspaces/{options.ProjectName}", result.Warnings) is { } refusal)
                {
                    result.Success = false;
                    result.Message = refusal;
                    onProgress?.Invoke(refusal);
                    await CleanupFailedSpawnAsync(volumeName, null);
                    return result;
                }

                ct.ThrowIfCancellationRequested();

                // Step 7: Run devcontainer up inside bootstrap container
                onProgress?.Invoke("Running devcontainer up (this may take several minutes)...");
                _logger.LogInformation("Running devcontainer up in bootstrap container...");
                result.CompletedStep = DevcontainerSpawnStep.DevcontainerUp;

                upResult = await WithStillWorkingAsync(RunDevcontainerUpInBootstrapAsync(
                    bootstrapContainer.ContainerId,
                    $"/workspaces/{options.ProjectName}",
                    volumeName,
                    options.BuildArgs,
                    options.BuildLogPath,
                    options.ForwardDockerConfig,
                    options.DockerConfigPath,
                    configHash,
                    options.CredentialSocketPath,
                    options.AgenticsProxySocketDir,
                    options.OtlpProxySocketDir,
                    options.RemoteEnv,
                    options.IdLabels,
                    options.RemoveExistingContainer,
                    options.PluginVolumeName,
                    options.MemoryBytes,
                    options.ClaudeCredentialVolumeName,
                    options.VaultIdentityVolumeName,
                    options.JobToken,
                    ct), "devcontainer up", onProgress);

                if (upResult.Outcome != "success")
                {
                    result.Success = false;
                    result.Message = $"devcontainer up failed: {upResult.Outcome}";
                    result.Errors.Add($"devcontainer CLI returned outcome: {upResult.Outcome}");
                    await CleanupFailedSpawnAsync(volumeName, null);
                    return result;
                }

                _logger.LogInformation("Container created: {ContainerId}", upResult.ContainerId);
            }
            else
            {
                // Legacy direct workflow (fallback for --no-bootstrap)
                _logger.LogInformation("Using legacy direct workflow (--no-bootstrap)");

                // Step 4: Copy files to volume
                if (options.CopySourceFiles)
                {
                    onProgress?.Invoke("Copying source files to volume...");
                    _logger.LogInformation("Copying source files to volume...");
                    result.CompletedStep = DevcontainerSpawnStep.FileCopyToBootstrap;

                    await CopyToVolumeAsync(
                        options.ProjectPath,
                        volumeName,
                        $"/workspaces/{options.ProjectName}");

                    _logger.LogInformation("Files copied to volume");
                }

                // Step 5: Create bootstrap workspace
                onProgress?.Invoke("Creating bootstrap workspace...");
                _logger.LogInformation("Creating bootstrap workspace...");
                result.CompletedStep = DevcontainerSpawnStep.BootstrapContainerStart;

                bootstrapPath = await CreateBootstrapWorkspaceAsync(
                    options.ProjectName,
                    volumeName,
                    options.DevcontainerPath);

                _logger.LogInformation("Bootstrap workspace created at: {BootstrapPath}", bootstrapPath);

                // Step 6: Run devcontainer up
                onProgress?.Invoke("Running devcontainer up (this may take several minutes)...");
                _logger.LogInformation("Running devcontainer up...");
                result.CompletedStep = DevcontainerSpawnStep.DevcontainerUp;

                upResult = await RunDevcontainerUpAsync(bootstrapPath);
                if (upResult.Outcome != "success")
                {
                    result.Success = false;
                    result.Message = $"devcontainer up failed: {upResult.Outcome}";
                    result.Errors.Add($"devcontainer CLI returned outcome: {upResult.Outcome}");
                    await CleanupFailedSpawnAsync(volumeName, bootstrapPath);
                    return result;
                }

                _logger.LogInformation("Container created: {ContainerId}", upResult.ContainerId);
            }

            result.ContainerId = upResult.ContainerId;
            // The CLI has already reconciled image USER, remoteUser, containerUser, features and
            // updateRemoteUserUID into one answer. Carry it out so callers that docker-exec into the
            // container run as that user instead of whatever the image's USER happens to be.
            result.RemoteUser = string.IsNullOrWhiteSpace(upResult.RemoteUser) ? null : upResult.RemoteUser;

            await EnsureClaudeCredentialsWritableAsync(
                result.ContainerId, result.RemoteUser, options.ClaudeCredentialVolumeName);
            await EnsureVaultIdentityWritableAsync(
                result.ContainerId, result.RemoteUser, options.VaultIdentityVolumeName);

            // Step 8: Launch VS Code
            if (options.LaunchVsCode)
            {
                onProgress?.Invoke("Launching VS Code...");
                _logger.LogInformation("Launching VS Code...");
                result.CompletedStep = DevcontainerSpawnStep.VsCodeLaunch;

                var vsCodeInfo = await CheckVsCodeInstallationAsync();
                if (vsCodeInfo.IsInstalled && vsCodeInfo.ExecutablePath != null)
                {
                    string uri;
                    if (options.UseBootstrapContainer)
                    {
                        // For bootstrap workflow, use container ID directly
                        uri = await GetContainerVsCodeUriAsync(upResult.ContainerId, upResult.RemoteWorkspaceFolder);
                    }
                    else
                    {
                        // For legacy workflow, use bootstrap path
                        uri = ConstructVsCodeUri(bootstrapPath!, upResult.RemoteWorkspaceFolder);
                    }

                    result.VsCodeUri = uri;
                    await LaunchVsCodeAsync(uri, vsCodeInfo.ExecutablePath);
                    _logger.LogInformation("VS Code launched with URI: {Uri}", uri);
                }
                else
                {
                    result.Warnings.Add("VS Code is not installed, skipping launch");
                }
            }

            result.Success = true;
            result.Message = "Devcontainer spawned successfully";
            result.CompletedStep = DevcontainerSpawnStep.Completed;
            result.Duration = DateTime.UtcNow - startTime;

            _logger.LogInformation("Devcontainer spawn completed successfully in {Duration}ms",
                result.Duration.TotalMilliseconds);

            return result;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                _logger.LogError(ex, "Devcontainer spawn failed at step {Step}", result.CompletedStep);

            // Extract CLI output from exception message if available
            // The exception message from RunDevcontainerUpInBootstrapAsync contains both stdout and stderr
            var exceptionMessage = ex.Message;

            // Parse stdout and stderr from the exception message
            if (exceptionMessage.Contains("STDOUT:") || exceptionMessage.Contains("STDERR:"))
            {
                // Extract stdout
                var stdoutMatch = System.Text.RegularExpressions.Regex.Match(
                    exceptionMessage,
                    @"STDOUT:\r?\n(.*?)(?=\r?\n\r?\nSTDERR:|\Z)",
                    System.Text.RegularExpressions.RegexOptions.Singleline);

                if (stdoutMatch.Success && stdoutMatch.Groups.Count > 1)
                {
                    result.DevcontainerCliOutput = stdoutMatch.Groups[1].Value.Trim();
                }

                // Extract stderr
                var stderrMatch = System.Text.RegularExpressions.Regex.Match(
                    exceptionMessage,
                    @"STDERR:\r?\n(.*)",
                    System.Text.RegularExpressions.RegexOptions.Singleline);

                if (stderrMatch.Success && stderrMatch.Groups.Count > 1)
                {
                    result.DevcontainerCliStderr = stderrMatch.Groups[1].Value.Trim();
                }

                _logger.LogDebug("Extracted devcontainer CLI output from exception. " +
                    "Stdout length: {StdoutLength}, Stderr length: {StderrLength}",
                    result.DevcontainerCliOutput?.Length ?? 0,
                    result.DevcontainerCliStderr?.Length ?? 0);
            }

            // Cleanup on failure
            if (volumeName != null)
            {
                await CleanupFailedSpawnAsync(volumeName, bootstrapPath);
            }

            result.Success = false;
            result.Message = $"Devcontainer spawn failed: {ex.Message}";
            result.Errors.Add(ex.Message);
            result.Duration = DateTime.UtcNow - startTime;

            return result;
        }
        finally
        {
            // Always cleanup bootstrap container if it was created
            if (bootstrapContainer != null)
            {
                _logger.LogInformation("Cleaning up bootstrap container...");
                // On a stop this is also what ends `devcontainer up`, which runs inside it.
                await StopBootstrapContainerAsync(bootstrapContainer.ContainerId, stopFirst: !ct.IsCancellationRequested);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<DockerAvailabilityResult> CheckDockerAvailabilityAsync()
    {
        try
        {
            _logger.LogDebug("Pinging Docker daemon...");

            // Try to ping Docker
            await _dockerClient.System.PingAsync();
            var pingSuccessful = true;

            if (pingSuccessful)
            {
                // Get Docker version
                var version = await _dockerClient.System.GetVersionAsync();

                return new DockerAvailabilityResult
                {
                    IsAvailable = true,
                    IsRunning = true,
                    Version = version.Version,
                    Message = $"Docker is running (version {version.Version})"
                };
            }

            return new DockerAvailabilityResult
            {
                IsAvailable = false,
                IsRunning = false,
                Message = "Docker ping failed"
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Docker availability check failed");

            return new DockerAvailabilityResult
            {
                IsAvailable = false,
                IsRunning = false,
                Message = $"Docker is not available: {ex.Message}"
            };
        }
    }

    /// <inheritdoc/>
    public async Task<bool> IsDevcontainerCliInstalledAsync()
    {
        try
        {
            _logger.LogDebug("Checking for devcontainer CLI...");

            // Try different approaches to detect devcontainer CLI
            // On Windows, we need to be more flexible with shell execution

            // Approach 1: Direct execution
            try
            {
                var output = await RunCommandAsync("devcontainer", "--version");
                if (!string.IsNullOrEmpty(output))
                {
                    _logger.LogDebug("devcontainer CLI found (direct): {Output}", output);
                    return true;
                }
            }
            catch (Exception ex1)
            {
                _logger.LogWarning("devcontainer --version failed: {Error}", ex1.Message);
            }

            // Approach 2: Shell execution (Windows PowerShell/CMD)
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var process = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = "cmd.exe",
                            Arguments = "/c devcontainer --version",
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        }
                    };

                    process.Start();
                    var output = await process.StandardOutput.ReadToEndAsync();
                    var error = await process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync();

                    if (!string.IsNullOrEmpty(output) && (output.Contains("devcontainer") || output.Contains("@devcontainers")))
                    {
                        _logger.LogDebug("devcontainer CLI found (shell): {Output}", output);
                        return true;
                    }
                }
                catch (Exception ex2)
                {
                    _logger.LogDebug(ex2, "Shell devcontainer CLI check failed");
                }
            }

            // Approach 3: Check if it's in PATH using 'where' (Windows) or 'which' (Unix)
            try
            {
                var whereCommand = OperatingSystem.IsWindows() ? "where" : "which";
                var output = await RunCommandAsync(whereCommand, "devcontainer");
                if (!string.IsNullOrEmpty(output))
                {
                    _logger.LogDebug("devcontainer CLI found in PATH: {Output}", output);
                    return true;
                }
            }
            catch (Exception ex3)
            {
                _logger.LogWarning("which devcontainer failed: {Error}", ex3.Message);
            }

            _logger.LogDebug("devcontainer CLI not found");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "devcontainer CLI check failed completely");
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<VsCodeInstallationInfo> CheckVsCodeInstallationAsync()
    {
        try
        {
            _logger.LogDebug("Checking for VS Code installation...");

            // Try 'code' first (stable)
            try
            {
                var output = await RunCommandAsync("code", "--version");
                if (!string.IsNullOrEmpty(output) && !output.Contains("not found"))
                {
                    var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    var version = lines.Length > 0 ? lines[0].Trim() : "unknown";

                    return new VsCodeInstallationInfo
                    {
                        IsInstalled = true,
                        ExecutablePath = "code",
                        Version = version,
                        Edition = VsCodeEdition.Stable
                    };
                }
            }
            catch
            {
                // Try insiders
            }

            // Try 'code-insiders'
            try
            {
                var output = await RunCommandAsync("code-insiders", "--version");
                if (!string.IsNullOrEmpty(output) && !output.Contains("not found"))
                {
                    var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    var version = lines.Length > 0 ? lines[0].Trim() : "unknown";

                    return new VsCodeInstallationInfo
                    {
                        IsInstalled = true,
                        ExecutablePath = "code-insiders",
                        Version = version,
                        Edition = VsCodeEdition.Insiders
                    };
                }
            }
            catch
            {
                // Not installed
            }

            return new VsCodeInstallationInfo
            {
                IsInstalled = false
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "VS Code installation check failed");

            return new VsCodeInstallationInfo
            {
                IsInstalled = false
            };
        }
    }

    /// <inheritdoc/>
    public string GenerateVolumeName(string projectName)
    {
        // Sanitize project name: lowercase, alphanumeric + dash/underscore only
        var sanitized = Regex.Replace(projectName.ToLowerInvariant(), @"[^a-z0-9-_]", "");

        // Remove consecutive dashes/underscores
        sanitized = Regex.Replace(sanitized, @"[-_]+", "-");

        // Trim leading/trailing dashes/underscores
        sanitized = sanitized.Trim('-', '_');

        // Generate 8-character GUID suffix
        var guidSuffix = Guid.NewGuid().ToString("N")[..8];

        return $"devcontainer-{sanitized}-{guidSuffix}";
    }

    private const string ClonedMarker = "/workspaces/.pks-cloned";

    /// <summary>
    /// Whether a persistent volume has been cloned into. A clone that was cut short leaves a folder
    /// but no marker, and it is cleared so that the next one can succeed. A thread's own folder
    /// means an agent has worked here, and then nothing is cleared whatever the marker says.
    /// </summary>
    private async Task<bool> HoldsWorkAsync(string bootstrapContainerId, string projectName)
    {
        var folder = $"'/workspaces/{projectName.Replace("'", "'\\''")}'";
        var answer = await ExecuteInBootstrapAsync(bootstrapContainerId,
            $"if [ -e {ClonedMarker} ] || [ -d {ThreadVolumes.PrivateFolder} ]; then echo present; else rm -rf {folder} && echo empty; fi",
            timeoutSeconds: 120);
        return (answer.Output ?? "").Trim() switch
        {
            "present" => true,
            "empty" => false,
            _ => throw new InvalidOperationException($"could not look into the volume: {answer.Error}"),
        };
    }

    /// <summary>The volume of a thread or a task can hold work that exists nowhere else, so a start
    /// that failed may not remove it.</summary>
    private async Task<bool> OutlivesItsContainerAsync(string volumeName)
    {
        if (volumeName.StartsWith(ThreadVolumes.NamePrefix, StringComparison.Ordinal)) return true;
        var volume = await _dockerClient.Volumes.InspectAsync(volumeName);
        return volume?.Labels is { } labels
            && (labels.ContainsKey(ThreadVolumes.Label) || labels.ContainsKey(TaskVolumes.Label));
    }

    /// <inheritdoc/>
    public async Task CleanupFailedSpawnAsync(string volumeName, string? bootstrapPath = null, string? bootstrapContainerId = null)
    {
        _logger.LogInformation("Cleaning up failed spawn (volume: {VolumeName}, bootstrap: {BootstrapPath}, container: {ContainerId})",
            volumeName, bootstrapPath ?? "none", bootstrapContainerId ?? "none");

        try
        {
            // Cleanup bootstrap container first
            if (!string.IsNullOrEmpty(bootstrapContainerId))
            {
                await StopBootstrapContainerAsync(bootstrapContainerId, remove: true);
            }

            // Remove Docker volume
            if (!string.IsNullOrEmpty(volumeName))
            {
                try
                {
                    if (await OutlivesItsContainerAsync(volumeName))
                    {
                        _logger.LogInformation("Kept Docker volume {VolumeName}: it outlives its container", volumeName);
                    }
                    else
                    {
                        _logger.LogDebug("Removing Docker volume: {VolumeName}", volumeName);
                        await _dockerClient.Volumes.RemoveAsync(volumeName, force: true);
                        _logger.LogInformation("Removed Docker volume: {VolumeName}", volumeName);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to remove Docker volume: {VolumeName}", volumeName);
                }
            }

            // Delete bootstrap directory
            if (!string.IsNullOrEmpty(bootstrapPath) && Directory.Exists(bootstrapPath))
            {
                try
                {
                    _logger.LogDebug("Deleting bootstrap directory: {BootstrapPath}", bootstrapPath);
                    Directory.Delete(bootstrapPath, recursive: true);
                    _logger.LogInformation("Deleted bootstrap directory: {BootstrapPath}", bootstrapPath);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to delete bootstrap directory: {BootstrapPath}", bootstrapPath);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during cleanup");
        }
    }

    /// <summary>
    /// Ensures the PKS bootstrap image is available, building it if necessary
    /// </summary>
    /// <param name="onProgress">Told when the image has to be built, and every minute while it is</param>
    /// <param name="imageName">Name of the bootstrap image (default: pks-devcontainer-bootstrap)</param>
    /// <param name="imageTag">Tag for the bootstrap image (default: latest)</param>
    /// <returns>Result containing success status and image ID</returns>
    internal async Task<BootstrapImageResult> EnsureBootstrapImageAsync(
        Action<string>? onProgress = null,
        string imageName = "pks-devcontainer-bootstrap",
        string imageTag = "latest")
    {
        var startTime = DateTime.UtcNow;
        var fullImageName = $"{imageName}:{imageTag}";

        try
        {
            _logger.LogDebug("Checking for bootstrap image: {ImageName}", fullImageName);

            // Step 1: Check if image already exists
            var images = await _dockerClient.Images.ListImagesAsync(new ImagesListParameters
            {
                Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["reference"] = new Dictionary<string, bool>
                    {
                        [fullImageName] = true
                    }
                }
            });

            if (images.Count > 0)
            {
                var existingImage = images[0];
                _logger.LogInformation("Bootstrap image already exists: {ImageId}", existingImage.ID);

                return new BootstrapImageResult
                {
                    Success = true,
                    ImageId = existingImage.ID,
                    ImageName = fullImageName,
                    WasBuilt = false,
                    BuildDuration = TimeSpan.Zero,
                    Message = "Bootstrap image already exists"
                };
            }

            _logger.LogInformation("Bootstrap image not found, building from embedded Dockerfile...");

            // Step 2: Read embedded Dockerfile from assembly resources
            var assembly = typeof(DevcontainerSpawnerService).Assembly;
            var resourceName = "PKS.Infrastructure.Resources.bootstrap.Dockerfile";

            string dockerfileContent;
            using (var stream = assembly.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                {
                    _logger.LogError("Embedded Dockerfile not found: {ResourceName}", resourceName);
                    return new BootstrapImageResult
                    {
                        Success = false,
                        Message = $"Embedded Dockerfile not found: {resourceName}"
                    };
                }

                using var reader = new StreamReader(stream);
                dockerfileContent = await reader.ReadToEndAsync();
            }

            _logger.LogDebug("Successfully read embedded Dockerfile ({Length} bytes)", dockerfileContent.Length);

            // Step 3: Create temporary build context directory
            var tempBuildContext = Path.Combine(
                Path.GetTempPath(),
                $"pks-bootstrap-build-{Guid.NewGuid().ToString("N")[..8]}");

            Directory.CreateDirectory(tempBuildContext);
            _logger.LogDebug("Created temporary build context: {TempPath}", tempBuildContext);

            try
            {
                // Step 4: Write Dockerfile to temp directory
                var dockerfilePath = Path.Combine(tempBuildContext, "Dockerfile");
                await File.WriteAllTextAsync(dockerfilePath, dockerfileContent);
                _logger.LogDebug("Wrote Dockerfile to: {DockerfilePath}", dockerfilePath);

                // Step 5: Build the image using docker build
                _logger.LogInformation("Building bootstrap image: {ImageName}", fullImageName);

                var buildArgs = $"build -t {fullImageName} \"{tempBuildContext}\"";
                onProgress?.Invoke(
                    "First job on this machine: building the bootstrap image. It downloads several hundred MB and can take 10 minutes or more.");
                var buildOutput = await WithStillWorkingAsync(
                    RunDockerCommandAsync(buildArgs, DownloadTimeoutSeconds), "building the bootstrap image", onProgress);

                _logger.LogDebug("Docker build output: {Output}", buildOutput);

                // Step 6: Get the image ID using docker inspect
                var inspectOutput = await RunDockerCommandAsync($"inspect --format={{{{.Id}}}} {fullImageName}");
                var imageId = inspectOutput.Trim();

                _logger.LogInformation("Bootstrap image built successfully: {ImageId}", imageId);

                var duration = DateTime.UtcNow - startTime;

                return new BootstrapImageResult
                {
                    Success = true,
                    ImageId = imageId,
                    ImageName = fullImageName,
                    WasBuilt = true,
                    BuildDuration = duration,
                    Message = $"Bootstrap image built successfully in {duration.TotalSeconds:F1}s"
                };
            }
            finally
            {
                // Step 7: Cleanup temp directory
                try
                {
                    if (Directory.Exists(tempBuildContext))
                    {
                        Directory.Delete(tempBuildContext, recursive: true);
                        _logger.LogDebug("Cleaned up temporary build context: {TempPath}", tempBuildContext);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to cleanup temporary build context: {TempPath}", tempBuildContext);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to ensure bootstrap image: {ImageName}", fullImageName);

            return new BootstrapImageResult
            {
                Success = false,
                Message = $"Failed to ensure bootstrap image: {ex.Message}"
            };
        }
    }

    /// <inheritdoc/>
    public async Task<ExistingDevcontainerInfo?> FindExistingContainerAsync(string projectPath)
    {
        try
        {
            // Extract project name from path for label matching
            // Labels are set with just the project name, not the full path
            var projectName = Path.GetFileName(projectPath);

            _logger.LogDebug("Searching for existing container for project: {ProjectPath} (name: {ProjectName})",
                projectPath, projectName);

            var containers = await _dockerClient.Containers.ListContainersAsync(
                new ContainersListParameters
                {
                    All = true,
                    Filters = new Dictionary<string, IDictionary<string, bool>>
                    {
                        ["label"] = new Dictionary<string, bool>
                        {
                            // Fixed: Use dot not underscore, and projectName not projectPath
                            [$"devcontainer.local.folder={projectName}"] = true
                        }
                    }
                });

            var container = containers.FirstOrDefault();
            if (container == null)
            {
                _logger.LogDebug("No existing container found for project: {ProjectPath}", projectPath);
                return null;
            }

            var volumeName = container.Labels.TryGetValue("devcontainer.local.volume", out var vol)
                ? vol
                : string.Empty;

            // container.Created is DateTime type in Docker.DotNet
            var createdDate = container.Created;

            var info = new ExistingDevcontainerInfo
            {
                ContainerId = container.ID,
                VolumeName = volumeName,
                Created = createdDate,
                IsRunning = container.State == "running"
            };

            _logger.LogInformation("Found existing container: {ContainerId} (running: {IsRunning})",
                info.ContainerId, info.IsRunning);

            return info;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error finding existing container");
            return null;
        }
    }

    /// <summary>
    /// Gets a specific label value from a container
    /// </summary>
    /// <param name="containerId">Container ID</param>
    /// <param name="labelKey">Label key to retrieve</param>
    /// <returns>Label value if found, null otherwise</returns>
    public async Task<string?> GetContainerLabelAsync(string containerId, string labelKey)
    {
        try
        {
            _logger.LogDebug("Reading label {LabelKey} from container {ContainerId}", labelKey, containerId);

            var container = await _dockerClient.Containers.InspectContainerAsync(containerId);

            if (container.Config.Labels != null &&
                container.Config.Labels.TryGetValue(labelKey, out var value))
            {
                _logger.LogDebug("Label {LabelKey} found: {Value}", labelKey, value);
                return value;
            }

            _logger.LogDebug("Label {LabelKey} not found in container {ContainerId}", labelKey, containerId);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading container label {LabelKey} from {ContainerId}", labelKey, containerId);
            return null;
        }
    }

    /// <summary>
    /// Gets all labels from a container
    /// </summary>
    /// <param name="containerId">Container ID</param>
    /// <returns>Dictionary of labels, or empty dictionary if none found</returns>
    public async Task<IDictionary<string, string>> GetContainerLabelsAsync(string containerId)
    {
        try
        {
            _logger.LogDebug("Reading all labels from container {ContainerId}", containerId);

            var container = await _dockerClient.Containers.InspectContainerAsync(containerId);

            if (container.Config.Labels != null)
            {
                _logger.LogDebug("Found {Count} labels in container {ContainerId}",
                    container.Config.Labels.Count, containerId);
                return container.Config.Labels;
            }

            return new Dictionary<string, string>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading container labels from {ContainerId}", containerId);
            return new Dictionary<string, string>();
        }
    }

    /// <inheritdoc/>
    public async Task<List<DevcontainerVolumeInfo>> ListManagedVolumesAsync()
    {
        try
        {
            _logger.LogDebug("Listing managed devcontainer volumes...");

            var volumes = await _dockerClient.Volumes.ListAsync(new VolumesListParameters());

            var managedVolumes = volumes.Volumes
                .Where(v => v.Labels != null &&
                           v.Labels.ContainsKey("pks.managed") &&
                           v.Labels["pks.managed"] == "true")
                .Select(v => new DevcontainerVolumeInfo
                {
                    Name = v.Name,
                    ProjectName = v.Labels.TryGetValue("devcontainer.project", out var proj) ? proj : "unknown",
                    Created = v.Labels.TryGetValue("devcontainer.created", out var created) &&
                              DateTime.TryParse(created, out var createdDate)
                        ? createdDate
                        : DateTime.MinValue,
                    Labels = v.Labels != null ? new Dictionary<string, string>(v.Labels) : new Dictionary<string, string>()
                })
                .ToList();

            _logger.LogInformation("Found {Count} managed volumes", managedVolumes.Count);

            return managedVolumes;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error listing managed volumes");
            return new List<DevcontainerVolumeInfo>();
        }
    }

    /// <inheritdoc/>
    public async Task<List<DevcontainerContainerInfo>> ListManagedContainersAsync()
    {
        try
        {
            _logger.LogDebug("Listing managed devcontainer containers...");

            // List all containers - we'll filter by checking for devcontainer labels
            var containers = await _dockerClient.Containers.ListContainersAsync(
                new ContainersListParameters
                {
                    All = true
                });

            // Filter containers that have devcontainer.local.folder label (PKS-managed containers)
            var managedContainers = containers
                .Where(c => c.Labels?.ContainsKey("devcontainer.local.folder") == true)
                .Select(c => new DevcontainerContainerInfo
                {
                    ContainerId = c.ID,
                    ContainerName = c.Names?.FirstOrDefault()?.TrimStart('/') ?? string.Empty,
                    ProjectName = c.Labels?.TryGetValue("devcontainer.local.folder", out var proj) == true ? proj : "unknown",
                    VolumeName = c.Labels?.TryGetValue("devcontainer.local.volume", out var vol) == true ? vol : string.Empty,
                    Status = c.State,
                    CreatedDate = c.Created,
                    Labels = c.Labels != null ? new Dictionary<string, string>(c.Labels) : new Dictionary<string, string>(),
                    WorkspaceFolder = c.Labels?.TryGetValue("devcontainer.workspace_folder", out var ws) == true ? ws : string.Empty
                })
                .ToList();

            _logger.LogInformation("Found {Count} managed containers", managedContainers.Count);

            return managedContainers;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error listing managed containers");
            return new List<DevcontainerContainerInfo>();
        }
    }

    /// <inheritdoc/>
    public async Task<string> GetContainerVsCodeUriAsync(string containerId, string workspaceFolder)
    {
        try
        {
            _logger.LogDebug("Constructing VS Code URI for container {ContainerId}", containerId);

            // Hex encode the container ID for VS Code remote URI
            var hexEncodedContainerId = Convert.ToHexString(Encoding.UTF8.GetBytes(containerId)).ToLowerInvariant();

            // Format: vscode-remote://attached-container+{hexEncodedContainerId}/{workspaceFolder}
            var uri = $"vscode-remote://attached-container+{hexEncodedContainerId}{workspaceFolder}";

            _logger.LogDebug("Constructed VS Code URI: {Uri}", uri);

            await Task.CompletedTask;
            return uri;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error constructing VS Code URI for container {ContainerId}", containerId);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<DevcontainerSpawnResult> SpawnRemoteAsync(
        DevcontainerSpawnOptions options,
        RemoteHostConfig remoteHost)
    {
        var result = new DevcontainerSpawnResult();
        var startTime = DateTime.UtcNow;
        string? bootstrapContainerId = null;
        var volumeName = options.VolumeName ?? GenerateVolumeName(options.ProjectName);
        var remoteUploadPath = $"/tmp/pks-devcontainer-upload/{options.ProjectName}";
        // Build log lives in the volume (accessible from both bootstrap container and host via docker cp)
        var remoteLogFile = $"/workspaces/{options.ProjectName}/.devcontainer/build.log";

        if (_sshCommandRunner == null)
        {
            result.Errors.Add("SSH command runner not available. Remote spawning requires SSH support.");
            return result;
        }

        // Set up local log file for streaming
        var logFile = options.BuildLogPath
            ?? Path.Combine(Path.GetTempPath(), "pks-cli", "logs", $"spawn-{options.ProjectName}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");
        result.BuildLogPath = logFile;

        try
        {
            // ── Step 1: Pre-flight checks ──
            _logger.LogInformation("Testing SSH connectivity to {User}@{Host}:{Port}",
                remoteHost.Username, remoteHost.Host, remoteHost.Port);
            result.CompletedStep = DevcontainerSpawnStep.DockerCheck;

            var connected = await _sshCommandRunner.TestConnectivityAsync(remoteHost);
            if (!connected)
            {
                result.Errors.Add($"Cannot connect to {remoteHost.Username}@{remoteHost.Host}:{remoteHost.Port}");
                return result;
            }

            var dockerCheck = await _sshCommandRunner.RunAsync(remoteHost, "docker info --format '{{.ServerVersion}}'");
            if (!dockerCheck.Success)
            {
                result.Errors.Add($"Docker not available on remote host: {dockerCheck.StdErr}");
                return result;
            }
            _logger.LogInformation("Remote Docker version: {Version}", dockerCheck.StdOut.Trim());

            result.CompletedStep = DevcontainerSpawnStep.DevcontainerCliCheck;
            var cliCheck = await _sshCommandRunner.RunAsync(remoteHost, "devcontainer --version");
            if (!cliCheck.Success)
            {
                result.Errors.Add("devcontainer CLI not installed on remote host. Install with: npm install -g @devcontainers/cli");
                return result;
            }
            _logger.LogInformation("Remote devcontainer CLI: {Version}", cliCheck.StdOut.Trim());

            // ── Step 2: Create Docker volume on remote (matches local pattern) ──
            _logger.LogInformation("Creating Docker volume on remote: {Volume}", volumeName);
            result.CompletedStep = DevcontainerSpawnStep.VolumeCreation;
            result.VolumeName = volumeName;

            var createVolumeCmd = $"docker volume create " +
                $"--label devcontainer.project={options.ProjectName} " +
                $"--label pks.managed=true " +
                $"--label devcontainer.created={DateTime.UtcNow:o} " +
                $"--label vsch.local.repository.volume={volumeName} " +
                volumeName;
            var volResult = await _sshCommandRunner.RunAsync(remoteHost, createVolumeCmd);
            if (!volResult.Success)
            {
                result.Errors.Add($"Failed to create Docker volume: {volResult.StdErr}");
                return result;
            }

            // ── Step 3: Ensure bootstrap image exists on remote, then start bootstrap container ──
            _logger.LogInformation("Ensuring bootstrap image on remote...");
            result.CompletedStep = DevcontainerSpawnStep.BootstrapImageCheck;

            var bootstrapImageName = "pks-devcontainer-bootstrap:latest";
            var imageCheck = await _sshCommandRunner.RunAsync(remoteHost,
                $"docker image inspect {bootstrapImageName} --format ok 2>/dev/null || echo missing");
            if (imageCheck.StdOut.Trim() != "ok")
            {
                _logger.LogInformation("Building bootstrap image on remote...");

                // Read the embedded Dockerfile and SCP it to remote
                var assembly = typeof(DevcontainerSpawnerService).Assembly;
                var resourceName = "PKS.Infrastructure.Resources.bootstrap.Dockerfile";
                string dockerfileContent;
                using (var stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                    {
                        result.Errors.Add("Embedded bootstrap Dockerfile not found");
                        return result;
                    }
                    using var reader = new StreamReader(stream);
                    dockerfileContent = await reader.ReadToEndAsync();
                }

                var remoteBuildDir = "/tmp/pks-bootstrap-build";
                await _sshCommandRunner.RunAsync(remoteHost, $"mkdir -p {remoteBuildDir}");

                // Write Dockerfile via base64 to avoid escaping issues
                var base64Dockerfile = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(dockerfileContent));
                await _sshCommandRunner.RunAsync(remoteHost,
                    $"echo {base64Dockerfile} | base64 -d > {remoteBuildDir}/Dockerfile");

                var buildResult = await _sshCommandRunner.RunAsync(remoteHost,
                    $"docker build -t {bootstrapImageName} {remoteBuildDir}");
                if (!buildResult.Success)
                {
                    result.Errors.Add($"Failed to build bootstrap image on remote: {buildResult.StdErr}");
                    return result;
                }
                await _sshCommandRunner.RunAsync(remoteHost, $"rm -rf {remoteBuildDir}");
                _logger.LogInformation("Bootstrap image built on remote");
            }

            _logger.LogInformation("Starting bootstrap container on remote...");
            result.CompletedStep = DevcontainerSpawnStep.BootstrapContainerStart;

            var bootstrapName = $"pks-bootstrap-{options.ProjectName}-{Guid.NewGuid().ToString("N")[..8]}";
            var runBootstrapCmd = $"docker run -d " +
                $"--name {bootstrapName} " +
                $"--label pks.managed=true " +
                $"--label pks.bootstrap=true " +
                $"--label devcontainer.project={options.ProjectName} " +
                $"--label devcontainer.volume={volumeName} " +
                $"-v {volumeName}:/workspaces " +
                $"-v /var/run/docker.sock:/var/run/docker.sock " +
                $"-w /workspaces " +
                $"{bootstrapImageName} sleep infinity";

            var bootstrapResult = await _sshCommandRunner.RunAsync(remoteHost, runBootstrapCmd);
            if (!bootstrapResult.Success)
            {
                result.Errors.Add($"Failed to start bootstrap container: {bootstrapResult.StdErr}");
                return result;
            }
            bootstrapContainerId = bootstrapResult.StdOut.Trim();
            _logger.LogInformation("Bootstrap container started: {Id}", bootstrapContainerId[..12]);

            // ── Step 4: Copy .devcontainer into volume via bootstrap ──
            _logger.LogInformation("Copying .devcontainer into volume...");
            result.CompletedStep = DevcontainerSpawnStep.FileCopyToBootstrap;

            // Create project dir inside volume via bootstrap
            await _sshCommandRunner.RunAsync(remoteHost,
                $"docker exec {bootstrapContainerId} mkdir -p /workspaces/{options.ProjectName}");

            // SCP .devcontainer to a temp upload dir on remote host
            await _sshCommandRunner.RunAsync(remoteHost, $"mkdir -p {remoteUploadPath}");
            var scpResult = await _sshCommandRunner.ScpAsync(
                remoteHost,
                Path.Combine(options.ProjectPath, ".devcontainer"),
                $"{remoteUploadPath}/",
                recursive: true);
            if (!scpResult.Success)
            {
                result.Errors.Add($"Failed to SCP .devcontainer to remote: {scpResult.StdErr}");
                return result;
            }

            // docker cp from host temp dir into bootstrap container (which writes to volume)
            var cpResult = await _sshCommandRunner.RunAsync(remoteHost,
                $"docker cp {remoteUploadPath}/.devcontainer/. {bootstrapContainerId}:/workspaces/{options.ProjectName}/.devcontainer/");
            if (!cpResult.Success)
            {
                result.Errors.Add($"Failed to docker cp into volume: {cpResult.StdErr}");
                return result;
            }

            // Fix file ownership (matches local pattern — default to 1000:1000 for node/vscode users)
            var remoteUser = "node"; // default
            var catResult = await _sshCommandRunner.RunAsync(remoteHost,
                $"docker exec {bootstrapContainerId} cat /workspaces/{options.ProjectName}/.devcontainer/devcontainer.json");
            if (catResult.Success)
            {
                try
                {
                    using var jsonDoc = JsonDocument.Parse(catResult.StdOut);
                    if (jsonDoc.RootElement.TryGetProperty("remoteUser", out var ruProp))
                        remoteUser = ruProp.GetString() ?? "node";
                }
                catch { }
            }

            var uidGid = remoteUser.ToLower() switch
            {
                "root" => "0:0",
                _ => "1000:1000"
            };
            _logger.LogInformation("Fixing ownership to {User} ({UidGid})", remoteUser, uidGid);
            await _sshCommandRunner.RunAsync(remoteHost,
                $"docker exec {bootstrapContainerId} chown -R {uidGid} /workspaces/{options.ProjectName}");

            // Verify
            var lsResult = await _sshCommandRunner.RunAsync(remoteHost,
                $"docker exec {bootstrapContainerId} ls -la /workspaces/{options.ProjectName}/.devcontainer/");
            _logger.LogInformation("Volume contents: {Output}", lsResult.StdOut.Trim());

            // ── Step 5: Create override config inside bootstrap using jq (matches local pattern) ──
            // Override config: remove workspaceMount (we use --mount), set workspaceFolder to resolved path
            _logger.LogInformation("Creating override config inside bootstrap...");
            var workspaceFolder = $"/workspaces/{options.ProjectName}";
            var overrideConfigPath = $"{workspaceFolder}/.devcontainer/override-config-{volumeName}.json";

            // Ensure jq is available in bootstrap for reliable JSON manipulation
            await _sshCommandRunner.RunAsync(remoteHost,
                $"docker exec {bootstrapContainerId} apk add --no-cache jq 2>/dev/null || true");

            // Write a script into bootstrap to avoid nested shell escaping issues
            var scriptContent = $"#!/bin/sh\ncat {workspaceFolder}/.devcontainer/devcontainer.json | jq 'del(.workspaceMount) | .workspaceFolder = \"{workspaceFolder}\"' > {overrideConfigPath}\n";
            var scriptBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(scriptContent));
            await _sshCommandRunner.RunAsync(remoteHost,
                $"echo {scriptBase64} | docker exec -i {bootstrapContainerId} sh -c 'base64 -d > /tmp/create-override.sh && chmod +x /tmp/create-override.sh'");

            var overrideResult = await _sshCommandRunner.RunAsync(remoteHost,
                $"docker exec {bootstrapContainerId} /tmp/create-override.sh");
            if (!overrideResult.Success)
            {
                result.Errors.Add($"Failed to create override config: {overrideResult.StdErr}");
                return result;
            }
            _logger.LogInformation("Override config created at {Path}", overrideConfigPath);

            // ── Step 6: Run devcontainer up INSIDE bootstrap container (matches local flow exactly) ──
            _logger.LogInformation("Running devcontainer up inside bootstrap container...");
            result.CompletedStep = DevcontainerSpawnStep.DevcontainerUp;

            var buildArgStr = "";
            if (options.BuildArgs != null)
            {
                foreach (var kvp in options.BuildArgs)
                    buildArgStr += $" --build-arg {kvp.Key}={kvp.Value}";
            }

            // Command matches local RunDevcontainerUpInBootstrapAsync exactly:
            // --config + --override-config (NO --workspace-folder)
            // --mount volume at /workspaces
            // --id-labels for container identification
            var devcontainerUpCmd = $"devcontainer up" +
                $" --config {workspaceFolder}/.devcontainer/devcontainer.json" +
                $" --override-config {overrideConfigPath}" +
                $" --id-label devcontainer.local.folder={options.ProjectName}" +
                $" --id-label devcontainer.local.volume={volumeName}" +
                $" --id-label pks.managed=true" +
                $" --id-label pks.project={options.ProjectName}" +
                $" --mount type=volume,source={volumeName},target=/workspaces,external=true" +
                $" --update-remote-user-uid-default off" +
                $" --remove-existing-container" +
                $" --include-configuration" +
                $" --include-merged-configuration" +
                buildArgStr;

            // Execute inside bootstrap via docker exec (matching local ExecuteInBootstrapAsync)
            // Working dir = workspace folder so initializeCommand relative paths work
            // Do NOT redirect stderr to file — let RunWithOutputAsync capture both streams to local log
            var upCommand = $"docker exec -w {workspaceFolder} {bootstrapContainerId} {devcontainerUpCmd}";

            // Use RunWithOutputAsync which streams output to local log file and handles process lifecycle
            var upResult = await _sshCommandRunner.RunWithOutputAsync(
                remoteHost,
                upCommand,
                logFile,
                statusLine => _logger.LogInformation("Remote: {Status}", statusLine));

            result.DevcontainerCliOutput = upResult.StdOut;
            result.DevcontainerCliStderr = upResult.StdErr;

            if (!upResult.Success)
            {
                // Error details are in stderr (captured by RunWithOutputAsync and written to local log)
                var errorDetail = upResult.StdErr;
                var errorLines = errorDetail?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
                var errorSummary = errorLines.LastOrDefault(l =>
                    l.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                    l.Contains("failed", StringComparison.OrdinalIgnoreCase))
                    ?? errorLines.LastOrDefault()
                    ?? "Unknown error (check build log)";

                result.Errors.Add($"devcontainer up failed: {errorSummary.Trim()}");
                return result;
            }

            // ── Step 7: Parse container ID from devcontainer up output ──
            try
            {
                var stdout = upResult.StdOut.Trim();
                var lastBrace = stdout.LastIndexOf('{');
                if (lastBrace >= 0)
                {
                    var jsonStr = stdout[lastBrace..];
                    var upOutput = JsonSerializer.Deserialize<JsonElement>(jsonStr);
                    if (upOutput.TryGetProperty("containerId", out var cid))
                    {
                        result.ContainerId = cid.GetString();
                        _logger.LogInformation("Remote container ID: {ContainerId}", result.ContainerId);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not parse devcontainer up JSON output");
            }

            // Fallback: docker ps
            if (string.IsNullOrEmpty(result.ContainerId))
            {
                var psResult = await _sshCommandRunner.RunAsync(remoteHost,
                    $"docker ps -q --filter label=devcontainer.local.folder={options.ProjectName} --latest");
                if (psResult.Success && !string.IsNullOrWhiteSpace(psResult.StdOut))
                {
                    result.ContainerId = psResult.StdOut.Trim().Split('\n').First();
                    _logger.LogInformation("Got container ID from docker ps: {ContainerId}", result.ContainerId);
                }
            }

            // ── Step 8: Launch VS Code ──
            if (options.LaunchVsCode && !string.IsNullOrEmpty(result.ContainerId))
            {
                _logger.LogInformation("Launching VS Code attached to remote devcontainer...");
                result.CompletedStep = DevcontainerSpawnStep.VsCodeLaunch;

                var containerConfig = JsonSerializer.Serialize(new
                {
                    containerName = $"/{result.ContainerId[..12]}",
                    settings = new
                    {
                        host = $"ssh://{remoteHost.Username}@{remoteHost.Host}:{remoteHost.Port}"
                    }
                });
                var hexConfig = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(containerConfig)).ToLowerInvariant();
                var vsCodeUri = $"vscode-remote://attached-container+{hexConfig}/workspaces/{options.ProjectName}";
                result.VsCodeUri = vsCodeUri;

                var vsCodeInfo = await CheckVsCodeInstallationAsync();
                if (vsCodeInfo.IsInstalled && vsCodeInfo.ExecutablePath != null)
                {
                    await LaunchVsCodeAsync(vsCodeUri, vsCodeInfo.ExecutablePath);
                    _logger.LogInformation("VS Code launched with attached container URI");
                }
                else
                {
                    result.Warnings.Add("VS Code not found locally");
                }
            }
            else if (options.LaunchVsCode)
            {
                result.CompletedStep = DevcontainerSpawnStep.VsCodeLaunch;
                var vsCodeUri = $"vscode-remote://ssh-remote+{remoteHost.Username}@{remoteHost.Host}/workspaces/{options.ProjectName}";
                result.VsCodeUri = vsCodeUri;
                result.Warnings.Add("Could not get container ID. VS Code opened via SSH — attach to container manually.");

                var vsCodeInfo = await CheckVsCodeInstallationAsync();
                if (vsCodeInfo.IsInstalled && vsCodeInfo.ExecutablePath != null)
                    await LaunchVsCodeAsync(vsCodeUri, vsCodeInfo.ExecutablePath);
            }

            result.Success = true;
            result.CompletedStep = DevcontainerSpawnStep.Completed;
            result.Duration = DateTime.UtcNow - startTime;

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Remote spawn failed");
            result.Errors.Add($"Remote spawn error: {ex.Message}");
            return result;
        }
        finally
        {
            // ── Step 9: Cleanup bootstrap container + temp upload dir ──
            if (bootstrapContainerId != null)
            {
                _logger.LogInformation("Cleaning up bootstrap container...");
                try
                {
                    await _sshCommandRunner!.RunAsync(remoteHost, $"docker rm -f {bootstrapContainerId}");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to remove bootstrap container");
                }
            }
            try
            {
                await _sshCommandRunner!.RunAsync(remoteHost, $"rm -rf {remoteUploadPath}");
            }
            catch { }
        }
    }

    #region Private Helper Methods

    /// <summary>
    /// Creates a Docker volume with specified labels
    /// </summary>
    private async Task<string> CreateVolumeAsync(string volumeName, Dictionary<string, string> labels)
    {
        _logger.LogDebug("Creating Docker volume: {VolumeName}", volumeName);

        var volumeResponse = await _dockerClient.Volumes.CreateAsync(new VolumesCreateParameters
        {
            Name = volumeName,
            Labels = labels
        });

        return volumeResponse.Name;
    }

    /// <summary>
    /// Copies files from local path to Docker volume using a temporary container
    /// </summary>
    private async Task CopyToVolumeAsync(string localPath, string volumeName, string containerPath)
    {
        var tempContainerName = $"devcontainer-copy-{Guid.NewGuid().ToString("N")[..8]}";

        try
        {
            _logger.LogDebug("Creating temporary container for file copy: {TempContainer}", tempContainerName);

            // Create and start container with volume mounted (use tail -f to keep it running)
            var volumeMountPath = "/workspaces";
            var containerId = await RunDockerCommandAsync(
                $"run -d --name {tempContainerName} -v {volumeName}:{volumeMountPath} alpine:latest tail -f /dev/null",
                DownloadTimeoutSeconds);

            _logger.LogDebug("Started temporary container: {ContainerId}", containerId.Trim());

            // Create the target directory structure
            _logger.LogDebug("Creating directory structure: {ContainerPath}", containerPath);
            await RunDockerCommandAsync($"exec {tempContainerName} mkdir -p {containerPath}");

            // Copy files using tar (more reliable than docker cp for directory contents)
            _logger.LogDebug("Copying files from {LocalPath} to {ContainerPath} in volume {VolumeName}",
                localPath, containerPath, volumeName);

            // Use tar to copy files: tar creates archive from source, pipes to docker exec tar to extract at destination
            // Escape quotes in paths to avoid nested quote issues when passing to bash -c
            var escapedLocalPath = localPath.Replace("\"", "\\\"");
            var tarCommand = $"tar -C \"{escapedLocalPath}\" -cf - . | docker exec -i {tempContainerName} tar -C {containerPath} -xf -";
            _logger.LogDebug("Executing tar command: {TarCommand}", tarCommand);
            await RunCommandAsync("/bin/bash", $"-c \"{tarCommand}\"", timeoutSeconds: DownloadTimeoutSeconds);

            // Stop the container
            await RunDockerCommandAsync($"container stop {tempContainerName}");

            _logger.LogInformation("Files copied to volume successfully at {ContainerPath}", containerPath);
        }
        finally
        {
            // Clean up temporary container
            try
            {
                await RunDockerCommandAsync($"container rm {tempContainerName}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to remove temporary container: {TempContainer}", tempContainerName);
            }
        }
    }

    /// <summary>
    /// Creates a bootstrap workspace directory with volume-aware devcontainer.json
    /// </summary>
    private async Task<string> CreateBootstrapWorkspaceAsync(
        string projectName,
        string volumeName,
        string originalDevcontainerPath)
    {
        var bootstrapPath = Path.Combine(
            Path.GetTempPath(),
            $"devcontainer-bootstrap-{projectName}-{Guid.NewGuid().ToString("N")[..8]}");

        _logger.LogDebug("Creating bootstrap workspace at: {BootstrapPath}", bootstrapPath);

        var devcontainerDir = Path.Combine(bootstrapPath, ".devcontainer");
        Directory.CreateDirectory(devcontainerDir);

        // Copy all files from original .devcontainer folder
        _logger.LogDebug("Copying all files from {Original} to {Bootstrap}", originalDevcontainerPath, devcontainerDir);
        foreach (var file in Directory.GetFiles(originalDevcontainerPath))
        {
            var fileName = Path.GetFileName(file);
            var destFile = Path.Combine(devcontainerDir, fileName);
            File.Copy(file, destFile, overwrite: true);
            _logger.LogDebug("Copied file: {FileName}", fileName);
        }

        // Now read and modify the devcontainer.json
        var originalConfigPath = Path.Combine(devcontainerDir, "devcontainer.json");
        if (!File.Exists(originalConfigPath))
        {
            throw new FileNotFoundException($"devcontainer.json not found at: {originalConfigPath}");
        }

        var originalContent = await File.ReadAllTextAsync(originalConfigPath);
        var originalConfig = JsonSerializer.Deserialize<Dictionary<string, object>>(originalContent)
            ?? new Dictionary<string, object>();

        // Merge with volume-aware configuration
        originalConfig["workspaceMount"] = $"source={volumeName},target=/workspaces/{projectName},type=volume";
        originalConfig["workspaceFolder"] = $"/workspaces/{projectName}";

        // Add post-create command to fix permissions
        if (!originalConfig.ContainsKey("postCreateCommand"))
        {
            originalConfig["postCreateCommand"] = $"sudo chown -R vscode:vscode /workspaces/{projectName}";
        }

        // Write merged configuration back
        var options = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        var mergedContent = JsonSerializer.Serialize(originalConfig, options);
        await File.WriteAllTextAsync(originalConfigPath, mergedContent);

        _logger.LogInformation("Bootstrap workspace created at: {BootstrapPath}", bootstrapPath);

        return bootstrapPath;
    }

    /// <summary>
    /// Runs devcontainer up command and parses JSON output
    /// </summary>
    private async Task<DevcontainerUpResult> RunDevcontainerUpAsync(string workspaceFolder)
    {
        _logger.LogDebug("Running devcontainer up for workspace: {WorkspaceFolder}", workspaceFolder);

        // Run devcontainer up from the workspace directory to ensure proper path resolution
        var output = await RunCommandAsync(
            "devcontainer",
            $"up --workspace-folder \"{workspaceFolder}\"",
            timeoutSeconds: DevcontainerUpTimeoutSeconds,
            workingDirectory: workspaceFolder);

        // Parse JSON output
        try
        {
            var result = JsonSerializer.Deserialize<DevcontainerUpResult>(output);
            if (result == null)
            {
                throw new InvalidOperationException("Failed to parse devcontainer up output");
            }

            _logger.LogInformation("devcontainer up completed with outcome: {Outcome}", result.Outcome);

            return result;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse devcontainer up output: {Output}", output);
            throw new InvalidOperationException($"Failed to parse devcontainer up output: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Constructs VS Code URI for remote connection
    /// </summary>
    private string ConstructVsCodeUri(string bootstrapPath, string remoteWorkspaceFolder)
    {
        // Hex encode bootstrap path
        var hexEncodedPath = Convert.ToHexString(Encoding.UTF8.GetBytes(bootstrapPath)).ToLowerInvariant();

        // Format: vscode-remote://dev-container+{hexEncodedPath}{remoteWorkspaceFolder}
        var uri = $"vscode-remote://dev-container+{hexEncodedPath}{remoteWorkspaceFolder}";

        _logger.LogDebug("Constructed VS Code URI: {Uri}", uri);

        return uri;
    }

    /// <summary>
    /// Launches VS Code with the specified remote container URI
    /// </summary>
    /// <param name="vsCodeUri">VS Code remote container URI</param>
    public async Task LaunchVsCodeAsync(string vsCodeUri)
    {
        var vsCodeInfo = await CheckVsCodeInstallationAsync();
        if (vsCodeInfo == null || !vsCodeInfo.IsInstalled)
        {
            throw new InvalidOperationException("VS Code is not installed");
        }

        await LaunchVsCodeAsync(vsCodeUri, vsCodeInfo.ExecutablePath!);
    }

    private async Task<bool> LaunchVsCodeAsync(string uri, string vsCodePath)
    {
        try
        {
            _logger.LogDebug("Launching VS Code: {VsCodePath} --folder-uri \"{Uri}\"", vsCodePath, uri);

            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = vsCodePath,
                    Arguments = $"--folder-uri \"{uri}\"",
                    UseShellExecute = true,
                    CreateNoWindow = false
                }
            };

            process.Start();

            _logger.LogInformation("VS Code launched successfully");

            await Task.CompletedTask;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to launch VS Code");
            return false;
        }
    }

    /// <summary>
    /// Runs a docker CLI command
    /// </summary>
    private async Task<string> RunDockerCommandAsync(string arguments, int timeoutSeconds = 120)
    {
        return await RunCommandAsync("docker", arguments, timeoutSeconds);
    }

    /// <summary>
    /// Awaits <paramref name="work"/> and says once a minute that it is still going. These steps
    /// print nothing for many minutes on a first job, which looks the same as a hang.
    /// </summary>
    internal static async Task<T> WithStillWorkingAsync<T>(
        Task<T> work, string what, Action<string>? onProgress, TimeSpan? interval = null)
    {
        var started = Stopwatch.StartNew();
        while (onProgress != null && await Task.WhenAny(work, Task.Delay(interval ?? TimeSpan.FromMinutes(1))) != work)
            onProgress($"Still working: {what} ({started.Elapsed.TotalMinutes:F0} min)");

        return await work;
    }

    /// <summary>
    /// Runs a command and returns its output
    /// </summary>
    internal virtual async Task<string> RunCommandAsync(string fileName, string arguments, int timeoutSeconds = 120, string? workingDirectory = null)
    {
        // On Windows, we need different handling for different commands:
        // - devcontainer: Run directly - its .cmd wrapper handles bash/Git Bash
        // - code/code-insiders: Wrap in cmd.exe for PATH resolution
        string actualFileName = fileName;
        string actualArguments = arguments;

        if (OperatingSystem.IsWindows())
        {
            // For VS Code, wrap in cmd.exe
            if (fileName.Equals("code", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("code-insiders", StringComparison.OrdinalIgnoreCase))
            {
                actualFileName = "cmd.exe";
                actualArguments = $"/c {fileName} {arguments}";
                _logger.LogDebug("Windows: Wrapping VS Code command in cmd.exe: {Command}", actualArguments);
            }
            // For devcontainer, run directly - the .cmd wrapper handles shell resolution
            // This allows initializeCommand to use Git Bash or WSL for bash scripts
            else if (fileName.Equals("devcontainer", StringComparison.OrdinalIgnoreCase))
            {
                // Add .cmd extension if not present for direct execution
                actualFileName = fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                    ? fileName
                    : $"{fileName}.cmd";
                actualArguments = arguments;
                _logger.LogDebug("Windows: Running devcontainer directly: {Command} {Args}", actualFileName, actualArguments);
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = actualFileName,
            Arguments = actualArguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Set working directory if specified
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
            _logger.LogDebug("Setting working directory: {WorkingDirectory}", workingDirectory);
        }

        using var process = new Process
        {
            StartInfo = startInfo
        };

        var outputBuilder = new StringBuilder();
        var errorBuilder = new StringBuilder();

        process.OutputDataReceived += (sender, e) =>
        {
            if (e.Data != null)
            {
                outputBuilder.AppendLine(e.Data);
            }
        };

        process.ErrorDataReceived += (sender, e) =>
        {
            if (e.Data != null)
            {
                errorBuilder.AppendLine(e.Data);
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var completed = await process.WaitForExitAsync(TimeSpan.FromSeconds(timeoutSeconds));

        if (!completed)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore kill errors
            }

            throw new TimeoutException($"Command timed out after {timeoutSeconds} seconds: {fileName} {arguments}");
        }

        var output = outputBuilder.ToString().Trim();
        var error = errorBuilder.ToString().Trim();

        if (process.ExitCode != 0)
        {
            throw new Exception($"Command failed with exit code {process.ExitCode}: {error}");
        }

        return output;
    }

    /// <summary>
    /// Starts a bootstrap container with volume mount and Docker socket access
    /// </summary>
    /// <param name="config">Bootstrap container configuration</param>
    /// <returns>Information about the started bootstrap container</returns>
    private async Task<BootstrapContainerInfo> StartBootstrapContainerAsync(BootstrapContainerConfig config)
    {
        _logger.LogDebug("Starting bootstrap container for project: {ProjectName}", config.ProjectName);

        var containerName = $"{config.ContainerNamePrefix}-{config.ProjectName}-{Guid.NewGuid().ToString("N")[..8]}";
        var imageName = $"{config.ImageName}:{config.ImageTag}";

        // Determine Docker socket mount based on Docker backend, not just host OS
        // Linux containers always need /var/run/docker.sock, even on Windows with WSL2 backend
        string dockerSocketMount;

        // Check Docker info to determine backend
        var dockerInfo = await _dockerClient.System.GetSystemInfoAsync();
        var isLinuxContainers = dockerInfo.OSType?.Equals("linux", StringComparison.OrdinalIgnoreCase) == true;

        _logger.LogDebug("Docker backend - OS: {OS}, OSType: {OSType}",
            dockerInfo.OperatingSystem, dockerInfo.OSType);

        if (OperatingSystem.IsWindows() && !isLinuxContainers)
        {
            // Windows native containers (Hyper-V) use named pipe
            dockerSocketMount = "//./pipe/docker_engine://./pipe/docker_engine";
            _logger.LogDebug("Using Windows named pipe for native Windows containers");
        }
        else
        {
            // Linux containers (native Linux or Docker Desktop with WSL2) use Unix socket
            dockerSocketMount = "/var/run/docker.sock:/var/run/docker.sock";
            _logger.LogDebug("Using Unix socket for Linux containers (WSL2 or native Linux)");
        }

        _logger.LogInformation("Docker socket mount: {SocketMount}", dockerSocketMount);

        // Build labels dictionary
        var labels = new Dictionary<string, string>(config.Labels)
        {
            ["devcontainer.project"] = config.ProjectName,
            ["devcontainer.volume"] = config.VolumeName
        };

        // Create container configuration
        var createParams = new CreateContainerParameters
        {
            Image = imageName,
            Name = containerName,
            Labels = labels,
            WorkingDir = config.WorkspacePath,
            Cmd = new[] { "sleep", "infinity" },
            HostConfig = new HostConfig
            {
                Binds = new List<string>
                {
                    $"{config.VolumeName}:{config.WorkspacePath}"
                }
            }
        };

        // Add Docker socket mount if enabled
        if (config.MountDockerSocket)
        {
            createParams.HostConfig.Binds.Add(dockerSocketMount);
            _logger.LogDebug("Docker socket mounted in bootstrap container");
        }

        _logger.LogDebug("Creating bootstrap container: {ContainerName}", containerName);

        // Create the container
        var response = await _dockerClient.Containers.CreateContainerAsync(createParams);

        _logger.LogDebug("Starting bootstrap container: {ContainerId}", response.ID);

        // Start the container
        await _dockerClient.Containers.StartContainerAsync(
            response.ID,
            new ContainerStartParameters());

        _logger.LogInformation("Bootstrap container started: {ContainerId}", response.ID);

        return new BootstrapContainerInfo
        {
            ContainerId = response.ID,
            ContainerName = containerName,
            StartedAt = DateTime.UtcNow,
            VolumeName = config.VolumeName,
            ProjectName = config.ProjectName
        };
    }

    /// <summary>
    /// Executes a command inside the bootstrap container
    /// </summary>
    /// <param name="containerId">ID of the bootstrap container</param>
    /// <param name="command">Command to execute</param>
    /// <param name="workingDir">Working directory for command execution</param>
    /// <param name="timeoutSeconds">Timeout in seconds (default: 120)</param>
    /// <param name="user">
    /// User to run as, e.g. the <c>remoteUser</c> the devcontainer CLI resolved. When null the
    /// Docker daemon uses the image's <c>USER</c>, which is root for stock devcontainer images —
    /// fine for bootstrap plumbing, wrong for anything that should run as the workspace owner.
    /// </param>
    /// <param name="ct">Stops waiting and throws. The command itself ends with the container</param>
    /// <returns>Result of the command execution including output and exit code</returns>
    internal async Task<BootstrapExecutionResult> ExecuteInBootstrapAsync(
        string containerId,
        string command,
        string? workingDir = null,
        int timeoutSeconds = 120,
        Action<string>? onOutput = null,
        string? user = null,
        CancellationToken ct = default)
    {
        var startTime = DateTime.UtcNow;
        _logger.LogDebug("Executing command in bootstrap container {ContainerId} as {User}: {Command}",
            containerId, user ?? "<image default>", command);

        try
        {
            // Create exec instance
            var execCreateParams = new ContainerExecCreateParameters
            {
                Cmd = new[] { "/bin/sh", "-c", command },
                AttachStdout = true,
                AttachStderr = true,
                WorkingDir = workingDir,
                User = string.IsNullOrWhiteSpace(user) ? null : user
            };

            var execCreateResponse = await _dockerClient.Exec.ExecCreateContainerAsync(containerId, execCreateParams);
            _logger.LogDebug("Exec created: {ExecId}", execCreateResponse.ID);

            // Start exec and attach to streams
            var stream = await _dockerClient.Exec.StartAndAttachContainerExecAsync(
                execCreateResponse.ID,
                tty: false);

            // Read output with timeout
            var outputBuilder = new StringBuilder();
            var errorBuilder = new StringBuilder();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            try
            {
                await ReadOutputToEndAsync(stream, outputBuilder, errorBuilder, cts.Token, onOutput);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("Command execution timed out after {Timeout} seconds", timeoutSeconds);
                return new BootstrapExecutionResult
                {
                    Success = false,
                    Output = outputBuilder.ToString(),
                    Error = $"Command timed out after {timeoutSeconds} seconds",
                    ExitCode = -1,
                    Duration = DateTime.UtcNow - startTime
                };
            }

            // Inspect exec to get exit code
            var execInspect = await _dockerClient.Exec.InspectContainerExecAsync(execCreateResponse.ID);

            var output = outputBuilder.ToString();
            var error = errorBuilder.ToString();
            var exitCode = (int)execInspect.ExitCode;

            _logger.LogDebug("Command completed with exit code: {ExitCode}", exitCode);

            return new BootstrapExecutionResult
            {
                Success = exitCode == 0,
                Output = output,
                Error = error,
                ExitCode = exitCode,
                Duration = DateTime.UtcNow - startTime
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Error executing command in bootstrap container");
            return new BootstrapExecutionResult
            {
                Success = false,
                Output = string.Empty,
                Error = $"Execution failed: {ex.Message}",
                ExitCode = -1,
                Duration = DateTime.UtcNow - startTime
            };
        }
    }

    /// <summary>
    /// Reads multiplexed stream output to completion
    /// </summary>
    private async Task ReadOutputToEndAsync(
        MultiplexedStream stream,
        StringBuilder outputBuilder,
        StringBuilder errorBuilder,
        CancellationToken cancellationToken,
        Action<string>? onChunk = null)
    {
        var buffer = new byte[4096];
        // One decoder per stream: a read can end in the middle of a multi-byte UTF-8 character
        // (æ, ø, å, emoji), and decoding each read on its own turns both halves into U+FFFD.
        // A Decoder keeps the trailing bytes until the next read completes the character.
        var stdoutDecoder = Encoding.UTF8.GetDecoder();
        var stderrDecoder = Encoding.UTF8.GetDecoder();

        while (!cancellationToken.IsCancellationRequested)
        {
            var result = await stream.ReadOutputAsync(buffer, 0, buffer.Length, cancellationToken);

            if (result.EOF)
            {
                break;
            }

            if (result.Count > 0)
            {
                if (result.Target == MultiplexedStream.TargetStream.StandardOut)
                {
                    var text = DecodeChunk(stdoutDecoder, buffer, result.Count, flush: false);
                    outputBuilder.Append(text);
                    if (text.Length > 0) onChunk?.Invoke(text);
                }
                else if (result.Target == MultiplexedStream.TargetStream.StandardError)
                {
                    var text = DecodeChunk(stderrDecoder, buffer, result.Count, flush: false);
                    errorBuilder.Append(text);
                    if (text.Length > 0) onChunk?.Invoke(text);
                }
            }
        }

        // Whatever is still held is an incomplete character at the very end of the output.
        var outTail = DecodeChunk(stdoutDecoder, buffer, 0, flush: true);
        if (outTail.Length > 0) { outputBuilder.Append(outTail); onChunk?.Invoke(outTail); }
        var errTail = DecodeChunk(stderrDecoder, buffer, 0, flush: true);
        if (errTail.Length > 0) { errorBuilder.Append(errTail); onChunk?.Invoke(errTail); }
    }

    /// <summary>
    /// Decodes one read with a stateful decoder, so a UTF-8 character split across two reads
    /// comes out whole. <paramref name="flush"/> releases any bytes still held.
    /// </summary>
    internal static string DecodeChunk(Decoder decoder, byte[] bytes, int count, bool flush)
    {
        var chars = new char[decoder.GetCharCount(bytes, 0, count, flush)];
        var n = decoder.GetChars(bytes, 0, count, chars, 0, flush);
        return new string(chars, 0, n);
    }

    /// <summary>
    /// Copies files to volume via bootstrap container
    /// </summary>
    /// <param name="bootstrapContainerId">ID of the bootstrap container</param>
    /// <param name="sourcePath">Source path on host machine</param>
    /// <param name="destPath">Destination path in volume (mounted in bootstrap)</param>
    private async Task CopyFilesToBootstrapVolumeAsync(string bootstrapContainerId, string sourcePath, string destPath)
    {
        _logger.LogDebug("Copying files to bootstrap volume: {SourcePath} -> {DestPath}", sourcePath, destPath);

        // Create destination directory in bootstrap container
        var mkdirCommand = $"mkdir -p {destPath}";
        var mkdirResult = await ExecuteInBootstrapAsync(bootstrapContainerId, mkdirCommand);

        if (!mkdirResult.Success)
        {
            throw new InvalidOperationException(
                $"Failed to create destination directory in bootstrap container: {mkdirResult.Error}");
        }

        _logger.LogDebug("Created destination directory: {DestPath}", destPath);

        // Use docker cp to copy files to bootstrap container
        await RunDockerCommandAsync($"cp \"{sourcePath}/.\" {bootstrapContainerId}:{destPath}", DownloadTimeoutSeconds);

        _logger.LogDebug("Files copied to bootstrap container");

        // Fix file ownership to match remoteUser from devcontainer.json
        // Files copied by docker cp are owned by root, but devcontainer runs as remoteUser
        await FixFileOwnershipAsync(bootstrapContainerId, destPath);

        // Verify copy with ls -la
        var verifyCommand = $"ls -la {destPath}";
        var verifyResult = await ExecuteInBootstrapAsync(bootstrapContainerId, verifyCommand);

        if (verifyResult.Success)
        {
            _logger.LogInformation("Files copied successfully to bootstrap volume. Contents: {Output}",
                verifyResult.Output);
        }
        else
        {
            _logger.LogWarning("Could not verify file copy: {Error}", verifyResult.Error);
        }
    }

    /// <summary>
    /// Makes the Claude credentials mount writable by the user the agent will run as.
    ///
    /// Docker creates the mount point, and the root of a brand-new volume, owned by root — measured:
    /// a fresh volume mounted at <see cref="ClaudeCredentialVolumes.MountTarget"/> is <c>0:0 755</c>,
    /// and a uid-1000 process gets <c>Permission denied</c> on it. That is not a read-only problem:
    /// claude rewrites <c>.credentials.json</c> whenever the OAuth token refreshes, and writes
    /// session state beside it. A non-writable mount therefore surfaces as an expired login rather
    /// than as a permission error, which is one of the silent job deaths this whole change exists to
    /// remove.
    ///
    /// The uid is read from the container itself rather than guessed from the username, because the
    /// guess is only right for the images that already work.
    /// </summary>
    private Task EnsureClaudeCredentialsWritableAsync(
        string containerId, string? remoteUser, string? claudeCredentialVolumeName) =>
        EnsureMountedVolumeWritableAsync(containerId, remoteUser, claudeCredentialVolumeName,
            ClaudeCredentialVolumes.MountTarget,
            "The agent may not be able to refresh its OAuth token.");

    /// <summary>
    /// Same treatment for the station's vault identity volume (ADR 0011). It matters more here
    /// than for the Claude volume: a fresh volume starts root-owned, and `vault agent enrol` writes
    /// the identity file on the station's very first run. Without this the first run fails to write
    /// and the station looks like it has no vault access rather than like it could not create one.
    /// </summary>
    private Task EnsureVaultIdentityWritableAsync(
        string containerId, string? remoteUser, string? vaultIdentityVolumeName) =>
        EnsureMountedVolumeWritableAsync(containerId, remoteUser, vaultIdentityVolumeName,
            VaultIdentityVolumes.MountTarget,
            "`vault agent enrol` will not be able to write this station's identity.");

    private async Task EnsureMountedVolumeWritableAsync(
        string containerId, string? remoteUser, string? volumeName, string target, string consequence)
    {
        if (string.IsNullOrEmpty(containerId) ||
            string.IsNullOrWhiteSpace(remoteUser) ||
            string.IsNullOrWhiteSpace(volumeName))
        {
            return;
        }

        try
        {
            // Runs as root explicitly: on the house images `docker exec` without -u lands on `node`,
            // so a default-user chown would fail on exactly the images that otherwise work.
            var result = await ExecInContainerAsync(
                containerId,
                $"id -u {remoteUser} >/dev/null 2>&1 && chown -R \"$(id -u {remoteUser}):$(id -g {remoteUser})\" {target}",
                timeoutSeconds: 60,
                user: "root");

            if (result.Success)
            {
                _logger.LogInformation("{Target} is writable by '{User}'", target, remoteUser);
            }
            else
            {
                // A warning, not a failure: the volume may already carry the right ownership (the
                // common case for a reused volume), and the preflight in the runner is where an
                // unusable agent environment is meant to stop the job.
                _logger.LogWarning(
                    "Could not chown {Target} to '{User}' (exit {Exit}): {Error}. {Consequence}",
                    target, remoteUser, result.ExitCode, result.Error, consequence);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to make {Target} writable; continuing", target);
        }
    }

    /// <summary>
    /// Fixes file ownership in the volume to match the remoteUser from devcontainer.json
    /// </summary>
    /// <param name="bootstrapContainerId">ID of the bootstrap container</param>
    /// <param name="workspacePath">Path to workspace in bootstrap container</param>
    private async Task FixFileOwnershipAsync(string bootstrapContainerId, string workspacePath)
    {
        try
        {
            // Read remoteUser from devcontainer.json
            var devcontainerJsonPath = $"{workspacePath}/.devcontainer/devcontainer.json";
            var readResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                $"cat {devcontainerJsonPath}",
                workingDir: null,
                timeoutSeconds: 10);

            if (!readResult.Success)
            {
                _logger.LogWarning("Could not read devcontainer.json to determine remoteUser, skipping ownership fix");
                return;
            }

            // Parse JSON and get remoteUser
            using var jsonDoc = JsonDocument.Parse(readResult.Output);
            var remoteUser = "node"; // Default
            if (jsonDoc.RootElement.TryGetProperty("remoteUser", out var remoteUserProp))
            {
                remoteUser = remoteUserProp.GetString() ?? "node";
            }

            // Map common usernames to UID:GID
            // Most devcontainer images use uid=1000 for non-root users
            var uidGid = remoteUser.ToLower() switch
            {
                "root" => "0:0",
                "node" => "1000:1000",
                "vscode" => "1000:1000",
                "devcontainer" => "1000:1000",
                _ => "1000:1000" // Default to 1000:1000 for unknown users
            };

            _logger.LogInformation("Fixing file ownership for remoteUser '{RemoteUser}' (UID:GID {UidGid})",
                remoteUser, uidGid);

            // Chown all files in workspace to the correct user
            var chownCommand = $"chown -R {uidGid} {workspacePath}";
            var chownResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                chownCommand,
                workingDir: null,
                timeoutSeconds: 30);

            if (!chownResult.Success)
            {
                _logger.LogWarning("Failed to fix file ownership: {Error}", chownResult.Error);
            }
            else
            {
                _logger.LogInformation("File ownership fixed successfully");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fix file ownership, files may have permission issues");
        }
    }

    /// <summary>
    /// Merges build arguments into the devcontainer.json file
    /// </summary>
    /// <param name="bootstrapContainerId">ID of the bootstrap container</param>
    /// <param name="workspaceFolder">Workspace folder path inside bootstrap container</param>
    /// <param name="buildArgs">Build arguments to merge</param>
    private async Task MergeBuildArgsIntoDevcontainerJsonAsync(
        string bootstrapContainerId,
        string workspaceFolder,
        Dictionary<string, string> buildArgs)
    {
        _logger.LogDebug("Merging {Count} build arguments into devcontainer.json", buildArgs.Count);

        var devcontainerJsonPath = $"{workspaceFolder}/.devcontainer/devcontainer.json";

        // Read the existing devcontainer.json
        var readResult = await ExecuteInBootstrapAsync(
            bootstrapContainerId,
            $"cat {devcontainerJsonPath}",
            workingDir: null,
            timeoutSeconds: 10);

        if (!readResult.Success)
        {
            _logger.LogWarning("Could not read devcontainer.json, build args will not be merged: {Error}",
                readResult.Error);
            return;
        }

        try
        {
            // Parse JSON
            var jsonDoc = JsonDocument.Parse(readResult.Output);
            var root = jsonDoc.RootElement;

            // Create a mutable dictionary to build the new JSON
            var newJson = new Dictionary<string, object>();

            // Copy all existing properties
            foreach (var property in root.EnumerateObject())
            {
                newJson[property.Name] = JsonSerializer.Deserialize<object>(property.Value.GetRawText())!;
            }

            // Merge build args into build.args section
            if (newJson.TryGetValue("build", out var buildObj) && buildObj is JsonElement buildElement)
            {
                var buildDict = JsonSerializer.Deserialize<Dictionary<string, object>>(buildElement.GetRawText())!;

                // Get or create args section
                Dictionary<string, object> argsDict;
                if (buildDict.TryGetValue("args", out var argsObj) && argsObj is JsonElement argsElement)
                {
                    argsDict = JsonSerializer.Deserialize<Dictionary<string, object>>(argsElement.GetRawText())!;
                }
                else
                {
                    argsDict = new Dictionary<string, object>();
                }

                // Merge in the build args
                foreach (var kvp in buildArgs)
                {
                    argsDict[kvp.Key] = kvp.Value;
                    _logger.LogDebug("Merged build arg: {Key}={Value}", kvp.Key, kvp.Value);
                }

                buildDict["args"] = argsDict;
                newJson["build"] = buildDict;
            }
            else
            {
                // Create build section if it doesn't exist
                newJson["build"] = new Dictionary<string, object>
                {
                    ["args"] = buildArgs.ToDictionary(kvp => kvp.Key, kvp => (object)kvp.Value)
                };
            }

            // Serialize back to JSON
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            var modifiedJson = JsonSerializer.Serialize(newJson, options);

            // Write back to file using a heredoc to avoid escaping issues
            var writeCommand = $@"cat > {devcontainerJsonPath} <<'DEVCONTAINER_EOF'
{modifiedJson}
DEVCONTAINER_EOF";

            var writeResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                writeCommand,
                workingDir: null,
                timeoutSeconds: 10);

            if (!writeResult.Success)
            {
                _logger.LogWarning("Failed to write modified devcontainer.json: {Error}", writeResult.Error);
            }
            else
            {
                _logger.LogDebug("Successfully merged build args into devcontainer.json");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to merge build args into devcontainer.json");
        }
    }

    /// <summary>
    /// Why the project's devcontainer.json may not be started for a job, or null when it may. Looks at
    /// the file as it lies in the volume, before the runner's own mounts are added to it.
    /// </summary>
    internal async Task<string?> RefuseHostAccessAsync(string bootstrapContainerId, string workspaceFolder, List<string> warnings)
    {
        var read = await ExecuteInBootstrapAsync(
            bootstrapContainerId, $"cat '{workspaceFolder}/.devcontainer/devcontainer.json'", timeoutSeconds: 10);
        if (!read.Success)
        {
            warnings.Add("devcontainer.json could not be read, so it was not checked");
            return null;
        }

        var verdict = Runner.DevcontainerHostAccess.Check(read.Output);
        warnings.AddRange(verdict.Noted.Select(note => $"devcontainer.json: {note}"));
        return verdict.Refused.Count > 0 ? Runner.DevcontainerHostAccess.Explain(verdict.Refused) : null;
    }

    /// <summary>
    /// Removes workspaceMount and workspaceFolder properties from devcontainer.json in place
    /// These properties cause bind mount issues in volume-based workflows
    /// The --mount CLI flag handles the volume mounting instead
    /// </summary>
    /// <param name="bootstrapContainerId">ID of the bootstrap container</param>
    /// <param name="workspaceFolder">Workspace folder path</param>
    /// <summary>
    /// Creates an override config file using JsonElement to preserve JSON structure
    /// This approach aims to preserve feature metadata processing while overriding workspace properties
    /// </summary>
    /// <param name="bootstrapContainerId">Bootstrap container ID</param>
    /// <param name="workspaceFolder">Workspace folder path inside bootstrap</param>
    /// <param name="volumeName">Volume name (used for unique filename)</param>
    private async Task<string?> CreateOverrideConfigWithJsonElementAsync(
        string bootstrapContainerId,
        string workspaceFolder,
        string volumeName,
        long? memoryBytes = null)
    {
        _logger.LogDebug("Creating override config using JsonElement approach");

        var devcontainerJsonPath = $"{workspaceFolder}/.devcontainer/devcontainer.json";

        // Extract project name from workspace folder for use in workspaceFolder property
        var projectName = Path.GetFileName(workspaceFolder);

        try
        {
            // Read the original devcontainer.json
            var readResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                $"cat {devcontainerJsonPath}",
                workingDir: null,
                timeoutSeconds: 10);

            if (!readResult.Success)
            {
                _logger.LogWarning("Could not read devcontainer.json: {Error}", readResult.Error);
                return null;
            }

            // Parse the JSON
            using var jsonDoc = JsonDocument.Parse(readResult.Output);
            var root = jsonDoc.RootElement;

            // Use Utf8JsonWriter to construct JSON preserving element structure
            using var stream = new MemoryStream();
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
            {
                Indented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            writer.WriteStartObject();

            var existingRunArgs = new List<string>();
            var hadRunArgs = false;
            foreach (var property in root.EnumerateObject())
            {
                // Skip workspaceMount - we use --mount flag instead
                // Keep workspaceFolder but replace variable with actual project name
                if (property.Name == "workspaceMount")
                {
                    _logger.LogDebug("Skipping workspaceMount in override config (using --mount flag instead)");
                    continue;
                }

                // Replace workspaceFolder with actual value (resolve ${localWorkspaceFolderBasename})
                if (property.Name == "workspaceFolder")
                {
                    var actualWorkspaceFolder = $"/workspaces/{projectName}";
                    _logger.LogDebug("Setting workspaceFolder to: {WorkspaceFolder}", actualWorkspaceFolder);
                    writer.WritePropertyName(property.Name);
                    writer.WriteStringValue(actualWorkspaceFolder);
                    continue;
                }

                // Capture existing runArgs so we can merge in our memory cap below.
                if (property.Name == "runArgs" && property.Value.ValueKind == JsonValueKind.Array)
                {
                    hadRunArgs = true;
                    foreach (var el in property.Value.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String)
                        {
                            var s = el.GetString();
                            if (!string.IsNullOrEmpty(s)) existingRunArgs.Add(s);
                        }
                    }
                    continue;
                }

                // Write property name and value using JsonElement (preserves structure)
                writer.WritePropertyName(property.Name);
                property.Value.WriteTo(writer);
            }

            // Inject memory cap into runArgs as a hard cap (Memory == MemorySwap).
            // Honors any --memory/--memory-swap that already existed in devcontainer.json.
            if (memoryBytes is long mem && mem > 0)
            {
                var hasMem = existingRunArgs.Any(a => a.StartsWith("--memory=", StringComparison.Ordinal) || a == "--memory" || a.StartsWith("-m=", StringComparison.Ordinal) || a == "-m");
                var hasSwap = existingRunArgs.Any(a => a.StartsWith("--memory-swap=", StringComparison.Ordinal) || a == "--memory-swap");
                if (!hasMem) existingRunArgs.Add($"--memory={mem}b");
                if (!hasSwap) existingRunArgs.Add($"--memory-swap={mem}b");
                _logger.LogInformation("Applying devcontainer memory cap: {Bytes} bytes (hard cap, Memory == MemorySwap)", mem);
            }

            if (hadRunArgs || existingRunArgs.Count > 0)
            {
                writer.WritePropertyName("runArgs");
                writer.WriteStartArray();
                foreach (var a in existingRunArgs) writer.WriteStringValue(a);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
            await writer.FlushAsync();

            var overrideJson = System.Text.Encoding.UTF8.GetString(stream.ToArray());

            // Log the override config for debugging
            _logger.LogInformation("=== OVERRIDE CONFIG CONTENTS ===");
            _logger.LogInformation(overrideJson);
            _logger.LogInformation("=== END OVERRIDE CONFIG ===");

            // Write override config to a temporary file in the bootstrap container
            // Use volumeName in filename to avoid conflicts when running multiple projects concurrently
            var overrideConfigPath = $"{workspaceFolder}/.devcontainer/override-config-{volumeName}.json";
            var writeCommand = $@"cat > {overrideConfigPath} <<'OVERRIDE_EOF'
{overrideJson}
OVERRIDE_EOF";

            var writeResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                writeCommand,
                workingDir: null,
                timeoutSeconds: 10);

            if (!writeResult.Success)
            {
                _logger.LogWarning("Failed to write override config: {Error}", writeResult.Error);
                return null;
            }

            _logger.LogInformation("Created override config at: {Path}", overrideConfigPath);

            // Also copy to host for inspection (cross-platform temp directory)
            // Use volumeName in filename for easy identification during debugging
            var hostCopyPath = Path.Combine(Path.GetTempPath(), $"pks-override-config-{volumeName}.json");
            try
            {
                File.WriteAllText(hostCopyPath, overrideJson);
                _logger.LogInformation("Override config also saved to host at: {HostPath}", hostCopyPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to copy override config to host");
            }

            return overrideConfigPath;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create override config");
            return null;
        }
    }

    /// <summary>
    /// Patches an existing override config JSON file inside the bootstrap container to add or merge
    /// a key/value pair into its <c>remoteEnv</c> section.
    /// </summary>
    private async Task InjectRemoteEnvIntoOverrideConfigAsync(
        string bootstrapContainerId,
        string overrideConfigPath,
        string envKey,
        string envValue)
    {
        _logger.LogDebug("Injecting remoteEnv[{Key}] into override config: {Path}", envKey, overrideConfigPath);

        try
        {
            var readResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                $"cat {overrideConfigPath}",
                workingDir: null,
                timeoutSeconds: 10);

            if (!readResult.Success)
            {
                _logger.LogWarning("Could not read override config for remoteEnv injection: {Error}", readResult.Error);
                return;
            }

            using var jsonDoc = JsonDocument.Parse(readResult.Output);
            var root = jsonDoc.RootElement;

            using var stream = new MemoryStream();
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
            {
                Indented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            writer.WriteStartObject();

            var remoteEnvWritten = false;

            foreach (var property in root.EnumerateObject())
            {
                if (property.Name == "remoteEnv")
                {
                    writer.WritePropertyName("remoteEnv");
                    writer.WriteStartObject();

                    // Copy existing remoteEnv entries
                    foreach (var env in property.Value.EnumerateObject())
                    {
                        writer.WritePropertyName(env.Name);
                        env.Value.WriteTo(writer);
                    }

                    // Inject new key (overwrite if exists)
                    writer.WriteString(envKey, envValue);
                    writer.WriteEndObject();
                    remoteEnvWritten = true;
                }
                else
                {
                    writer.WritePropertyName(property.Name);
                    property.Value.WriteTo(writer);
                }
            }

            // If remoteEnv was not present, add it now
            if (!remoteEnvWritten)
            {
                writer.WritePropertyName("remoteEnv");
                writer.WriteStartObject();
                writer.WriteString(envKey, envValue);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            await writer.FlushAsync();

            var updatedJson = System.Text.Encoding.UTF8.GetString(stream.ToArray());

            var writeCommand = $@"cat > {overrideConfigPath} <<'OVERRIDE_EOF'
{updatedJson}
OVERRIDE_EOF";

            var writeResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                writeCommand,
                workingDir: null,
                timeoutSeconds: 10);

            if (!writeResult.Success)
            {
                _logger.LogWarning("Failed to write updated override config: {Error}", writeResult.Error);
            }
            else
            {
                _logger.LogDebug("Successfully injected remoteEnv[{Key}] into override config", envKey);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inject remoteEnv into override config");
        }
    }

    private async Task RemoveWorkspaceMountPropertiesAsync(
        string bootstrapContainerId,
        string workspaceFolder)
    {
        _logger.LogDebug("Removing workspaceMount and workspaceFolder from devcontainer.json");

        var devcontainerJsonPath = $"{workspaceFolder}/.devcontainer/devcontainer.json";

        try
        {
            // Read the original devcontainer.json
            var readResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                $"cat {devcontainerJsonPath}",
                workingDir: null,
                timeoutSeconds: 10);

            if (!readResult.Success)
            {
                _logger.LogWarning("Could not read devcontainer.json: {Error}", readResult.Error);
                return;
            }

            // Parse the JSON
            var jsonDoc = JsonDocument.Parse(readResult.Output);
            var root = jsonDoc.RootElement;

            // Create a mutable dictionary with all properties except workspaceMount/workspaceFolder
            var modifiedConfig = new Dictionary<string, object>();

            foreach (var property in root.EnumerateObject())
            {
                // Skip properties that cause bind mount issues
                if (property.Name == "workspaceMount" || property.Name == "workspaceFolder")
                {
                    _logger.LogDebug("Removing property: {PropertyName}", property.Name);
                    continue;
                }

                modifiedConfig[property.Name] = JsonSerializer.Deserialize<object>(property.Value.GetRawText())!;
            }

            // Serialize back to JSON
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            var modifiedJson = JsonSerializer.Serialize(modifiedConfig, options);

            // Write back to devcontainer.json
            var writeCommand = $@"cat > {devcontainerJsonPath} <<'DEVCONTAINER_EOF'
{modifiedJson}
DEVCONTAINER_EOF";

            var writeResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                writeCommand,
                workingDir: null,
                timeoutSeconds: 10);

            if (!writeResult.Success)
            {
                _logger.LogWarning("Failed to write modified devcontainer.json: {Error}", writeResult.Error);
            }
            else
            {
                _logger.LogDebug("Modified devcontainer.json to remove workspace mount properties");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to modify devcontainer.json");
        }
    }

    /// <summary>
    /// Creates a default empty Docker configuration in the bootstrap container
    /// This prevents Docker authentication errors while not requiring credentials
    /// The config will be inherited by the devcontainer when it starts
    /// </summary>
    /// <param name="bootstrapContainerId">ID of the bootstrap container</param>
    /// <param name="workspaceFolder">Workspace folder path for determining the target user</param>
    private async Task CreateDefaultDockerConfigAsync(
        string bootstrapContainerId,
        string workspaceFolder)
    {
        // NOTE: Docker config creation has been moved to postStartCommand in override config
        // The postStartCommand automatically creates ~/.docker directory before writing config.json
        // This ensures the directory is created in the correct location (user's home directory)
        // and avoids creating leftover /workspaces/workspace/.docker directories

        _logger.LogDebug("Docker config will be created by postStartCommand in user's home directory (~/.docker)");

        await Task.CompletedTask;
    }

    /// <summary>
    /// Forwards Docker credentials from host to devcontainer
    /// Supports multiple strategies for credential forwarding
    /// </summary>
    /// <param name="bootstrapContainerId">ID of the bootstrap container</param>
    /// <param name="workspaceFolder">Workspace folder path</param>
    /// <param name="customConfigPath">Optional custom config path</param>
    private async Task ForwardDockerCredentialsAsync(
        string bootstrapContainerId,
        string workspaceFolder,
        string? customConfigPath = null)
    {
        // NOTE: Docker credential forwarding has been simplified
        // The postStartCommand in the override config creates ~/.docker/config.json
        // This ensures the directory is created in the correct location (user's home directory)
        //
        // Full Docker credential forwarding (copying host credentials) is not currently implemented
        // because it requires writing to the devcontainer's user home directory which doesn't exist
        // at bootstrap time. This can be added in a future enhancement.
        //
        // For now, users can:
        // 1. Use mounted volumes in their devcontainer.json to mount host .docker config
        // 2. Run 'docker login' inside the devcontainer after it starts
        // 3. Add custom postStartCommand logic to copy credentials from a mounted location

        _logger.LogDebug("Docker config will be created by postStartCommand in user's home directory (~/.docker)");
        _logger.LogInformation(
            "Note: Docker credential forwarding is not fully implemented yet. " +
            "The ~/.docker directory will be created with an empty config.json. " +
            "Use mounted volumes or run 'docker login' inside the container for authenticated registry access.");

        await Task.CompletedTask;
    }

    /// <summary>
    /// Gets the default Docker config path based on platform
    /// </summary>
    private string GetDefaultDockerConfigPath()
    {
        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(homeDir, ".docker", "config.json");
    }

    /// <summary>
    /// Runs devcontainer up command inside bootstrap container
    /// </summary>
    /// <param name="bootstrapContainerId">ID of the bootstrap container</param>
    /// <param name="workspaceFolder">Workspace folder path inside bootstrap container</param>
    /// <param name="volumeName">Docker volume name containing the workspace</param>
    /// <param name="buildArgs">Docker build arguments</param>
    /// <param name="buildLogPath">Path to write build output (optional)</param>
    /// <param name="forwardDockerConfig">Whether to forward Docker credentials</param>
    /// <param name="dockerConfigPath">Custom Docker config path</param>
    /// <param name="configHash">Configuration hash to label the container with (optional)</param>
    /// <param name="claudeCredentialVolumeName">
    /// Stable Claude credentials volume, already resolved by the caller from the platform's scope
    /// setting. Always mounted at <see cref="ClaudeCredentialVolumes.MountTarget"/>, including when
    /// the devcontainer.json declares its own mount of the same volume — see the call site for why
    /// one guaranteed path beats one fewer mount.
    /// </param>
    /// <returns>Parsed result from devcontainer CLI</returns>
    private async Task<DevcontainerUpResult> RunDevcontainerUpInBootstrapAsync(
        string bootstrapContainerId,
        string workspaceFolder,
        string volumeName,
        Dictionary<string, string>? buildArgs = null,
        string? buildLogPath = null,
        bool forwardDockerConfig = false,
        string? dockerConfigPath = null,
        string? configHash = null,
        string? credentialSocketPath = null,
        string? agenticsProxySocketDir = null,
        string? otlpProxySocketDir = null,
        Dictionary<string, string>? remoteEnv = null,
        Dictionary<string, string>? idLabels = null,
        bool removeExistingContainer = false,
        string? pluginVolumeName = null,
        long? memoryBytes = null,
        string? claudeCredentialVolumeName = null,
        string? vaultIdentityVolumeName = null,
        string? jobToken = null,
        CancellationToken ct = default)
    {
        _logger.LogDebug("Running devcontainer up in bootstrap container: {WorkspaceFolder}", workspaceFolder);

        // Inform user about log file if specified
        if (!string.IsNullOrEmpty(buildLogPath))
        {
            var absoluteLogPath = Path.GetFullPath(buildLogPath);
            _logger.LogInformation("Build output will be written to: {LogPath}", absoluteLogPath);
            Console.WriteLine($"📝 Build log: {absoluteLogPath}");
            Console.WriteLine("   You can monitor progress with: tail -f " + absoluteLogPath);
            Console.WriteLine();
        }

        // Modify devcontainer.json to include build args if provided
        if (buildArgs != null && buildArgs.Count > 0)
        {
            await MergeBuildArgsIntoDevcontainerJsonAsync(bootstrapContainerId, workspaceFolder, buildArgs);
        }

        // Create override config using JsonElement to preserve structure
        // This approach aims to preserve feature metadata processing while overriding workspace properties
        var overrideConfigPath = await CreateOverrideConfigWithJsonElementAsync(bootstrapContainerId, workspaceFolder, volumeName, memoryBytes);

        if (overrideConfigPath == null)
        {
            _logger.LogWarning("Failed to create override config, falling back to in-place modification");
            await RemoveWorkspaceMountPropertiesAsync(bootstrapContainerId, workspaceFolder);
        }

        // Ensure Docker config exists before devcontainer up
        // This prevents postStartCommand errors and enables private registry access when requested
        if (forwardDockerConfig)
        {
            _logger.LogInformation("Forwarding Docker credentials...");
            await ForwardDockerCredentialsAsync(bootstrapContainerId, workspaceFolder, dockerConfigPath);
        }
        else
        {
            _logger.LogDebug("Creating default empty Docker config...");
            await CreateDefaultDockerConfigAsync(bootstrapContainerId, workspaceFolder);
        }

        // If credential socket is provided, inject askpass script and add it to override config remoteEnv
        string? pluginVolumeMountArg = null;
        if (!string.IsNullOrEmpty(pluginVolumeName))
        {
            pluginVolumeMountArg = $" --mount type=volume,source={pluginVolumeName},target=/run/alp/plugins";
            _logger.LogInformation("Mounting ALP plugin volume '{Volume}' at /run/alp/plugins", pluginVolumeName);
        }

        // Claude credentials volume (ADR 0004). Mounting it here — rather than relying on the
        // devcontainer.json carrying a `mounts` entry — is what makes credentials work for all four
        // devcontainer routes: inline operator files, a curated template, the repo's own
        // .devcontainer, and the built-in fallback. Only the first of those ever gets its `mounts`
        // array rewritten, so the other three had no credentials at all.
        //
        // The name is resolved by the caller from the platform's scope setting; we never derive it.
        // Mounted unconditionally, even when the devcontainer.json declares its own ~/.claude mount
        // of the same volume. Two paths onto one volume is legal and shows identical bytes, and the
        // alternative — skipping this when a declaration exists — would leave CLAUDE_CONFIG_DIR
        // pointing at a directory that does not exist. One invariant is worth more here than one
        // fewer mount: MountTarget always exists and always holds the credentials.
        var claudeVolumeMountArg = ClaudeCredentialVolumes.BuildMountArg(claudeCredentialVolumeName);
        if (claudeVolumeMountArg.Length > 0)
        {
            _logger.LogInformation("Mounting Claude credentials volume '{Volume}' at {Target}",
                claudeCredentialVolumeName, ClaudeCredentialVolumes.MountTarget);
        }

        // The station's vault identity (ADR 0011). Mounted only when the platform said this
        // station has vault access; every other station gets nothing here, which is the whole
        // point — an identity it never receives is one it cannot leak.
        var vaultVolumeMountArg = VaultIdentityVolumes.BuildMountArg(vaultIdentityVolumeName);
        if (vaultVolumeMountArg.Length > 0)
        {
            _logger.LogInformation("Mounting vault identity volume '{Volume}' at {Target}",
                vaultIdentityVolumeName, VaultIdentityVolumes.MountTarget);
        }

        string? credentialMountArg = null;
        if (!string.IsNullOrEmpty(credentialSocketPath))
        {
            _logger.LogInformation("Injecting git credential helper (socket: {SocketPath})", credentialSocketPath);
            // Normalize Windows backslashes to forward slashes so the path survives the Linux shell
            // inside the bootstrap container (backslashes are treated as escape characters otherwise).
            var normalizedSocketPath = credentialSocketPath.Replace('\\', '/');
            // Mount the socket's directory (not the file) so the bind mount survives
            // socket recreation across runner restarts. The target path must match what
            // RunnerContainerService.WriteAskpassScriptAsync and PKS_TOKEN_URL expect.
            // credentialSocketPath may be either the directory or the socket file itself.
            var socketDir = Directory.Exists(normalizedSocketPath)
                ? normalizedSocketPath
                : Path.GetDirectoryName(normalizedSocketPath) ?? normalizedSocketPath;
            credentialMountArg = $" --mount type=bind,source={socketDir},target=/var/run/pks-creds";

            // Write the askpass script inside the bootstrap container. Base64 rather than a quoted
            // printf: the scripts contain both single quotes and backslashes, and the shared
            // definitions in GitCredentialHelperScript should not have to be written around this
            // call site's escaping.
            var askpassB64 = GitCredentialHelperScript.Encode(GitCredentialHelperScript.AskpassFor(jobToken));
            var writeAskpassCmd =
                $"echo {askpassB64} | base64 -d > {GitCredentialHelperScript.AskpassPath} && chmod +x {GitCredentialHelperScript.AskpassPath}";
            var askpassResult = await ExecuteInBootstrapAsync(bootstrapContainerId, writeAskpassCmd, workingDir: null, timeoutSeconds: 10);
            if (!askpassResult.Success)
            {
                _logger.LogWarning("Failed to write askpass script: {Error}", askpassResult.Error);
            }

            // A real credential helper alongside it. Askpass is handed only a prompt string, so it
            // can never say which repository it wants; the helper reads git's stdin and forwards
            // the path. That is what lets the credential server mint a token scoped to one repo
            // rather than one that works everywhere.
            var helperB64 = GitCredentialHelperScript.Encode(GitCredentialHelperScript.CredentialHelperFor(jobToken));
            var writeHelperCmd =
                $"echo {helperB64} | base64 -d > {GitCredentialHelperScript.HelperPath} && chmod +x {GitCredentialHelperScript.HelperPath} && " +
                $"git config --global credential.helper {GitCredentialHelperScript.HelperPath} && " +
                $"git {GitCredentialHelperScript.UseHttpPathConfigArgs}";
            var helperResult = await ExecuteInBootstrapAsync(bootstrapContainerId, writeHelperCmd, workingDir: null, timeoutSeconds: 10);
            if (!helperResult.Success)
            {
                // Not fatal: askpass above still serves credentials, just without repository scope.
                _logger.LogWarning("Failed to write git credential helper: {Error}", helperResult.Error);
            }

            // Patch override config to include GIT_ASKPASS in remoteEnv
            if (overrideConfigPath != null)
            {
                await InjectRemoteEnvIntoOverrideConfigAsync(bootstrapContainerId, overrideConfigPath, "GIT_ASKPASS", GitCredentialHelperScript.AskpassPath);
            }
        }

        string? proxyMountArg = null;
        if (!string.IsNullOrEmpty(agenticsProxySocketDir))
        {
            _logger.LogInformation("Mounting AgenticsProxy socket dir at /var/run/pks-agentics");
            var normalizedDir = agenticsProxySocketDir.Replace('\\', '/');
            proxyMountArg = $" --mount type=bind,source={normalizedDir},target=/var/run/pks-agentics";
        }

        string? otlpMountArg = null;
        if (!string.IsNullOrEmpty(otlpProxySocketDir))
        {
            _logger.LogInformation("Mounting OtlpProxy socket dir at /var/run/pks-otlp");
            var normalizedDir = otlpProxySocketDir.Replace('\\', '/');
            otlpMountArg = $" --mount type=bind,source={normalizedDir},target=/var/run/pks-otlp";
        }

        // Build command using --override-config (if successfully created)
        // Based on source code analysis: override config completely replaces base config
        // Must contain ALL properties including features for feature metadata processing to work
        // VS Code pattern: passes --workspace-folder, --config, AND --override-config together
        var projectName = Path.GetFileName(workspaceFolder);

        // Build hash label if hash was computed
        var hashLabel = !string.IsNullOrEmpty(configHash)
            ? $" --id-label devcontainer.config.hash={configHash}"
            : string.Empty;

        string devcontainerCommand;
        if (overrideConfigPath != null)
        {
            // Use override config approach WITHOUT --workspace-folder
            // The override config has workspaceMount/workspaceFolder removed, and we use --mount for the volume
            // This avoids the bind mount issue while preserving feature metadata processing
            _logger.LogInformation("Using override config approach with file: {OverrideConfig}", overrideConfigPath);
            devcontainerCommand = $"devcontainer up --config {workspaceFolder}/.devcontainer/devcontainer.json --override-config {overrideConfigPath} --id-label devcontainer.local.folder={projectName} --id-label devcontainer.local.volume={volumeName}{hashLabel} --mount type=volume,source={volumeName},target=/workspaces,external=true{credentialMountArg}{proxyMountArg}{otlpMountArg}{pluginVolumeMountArg}{claudeVolumeMountArg}{vaultVolumeMountArg} --update-remote-user-uid-default off --include-configuration --include-merged-configuration";
        }
        else
        {
            // Fallback: use workspace-folder without override-config
            _logger.LogWarning("Using fallback approach without override config");
            devcontainerCommand = $"devcontainer up --workspace-folder {workspaceFolder} --config {workspaceFolder}/.devcontainer/devcontainer.json --id-label devcontainer.local.folder={projectName} --id-label devcontainer.local.volume={volumeName}{hashLabel} --mount type=volume,source={volumeName},target=/workspaces,external=true{credentialMountArg}{proxyMountArg}{otlpMountArg}{pluginVolumeMountArg}{claudeVolumeMountArg}{vaultVolumeMountArg} --update-remote-user-uid-default off --mount-workspace-git-root false --include-configuration --include-merged-configuration";
        }

        // Append extra remote-env, id-labels, and ephemeral flag if provided
        if (remoteEnv != null)
            foreach (var (k, v) in remoteEnv)
                devcontainerCommand += $" --remote-env {k}={v}";

        if (idLabels != null)
            foreach (var (k, v) in idLabels)
                devcontainerCommand += $" --id-label {k}={v}";

        if (removeExistingContainer)
            devcontainerCommand += " --remove-existing-container";

        // Execute using ExecuteInBootstrapAsync with a timeout that leaves room for pulling a
        // multi-GB image or a full Dockerfile build from scratch.
        // Set working directory so initializeCommand can access relative paths
        //
        // If buildLogPath is set, stream output to the log file in real-time so the user can
        // tail it while the build is running (e.g. Get-Content -Wait on Windows).
        BootstrapExecutionResult result;
        if (!string.IsNullOrEmpty(buildLogPath))
        {
            StreamWriter? logWriter = null;
            try
            {
                var absoluteLogPath = Path.GetFullPath(buildLogPath);
                var logDir = Path.GetDirectoryName(absoluteLogPath);
                if (!string.IsNullOrEmpty(logDir))
                    Directory.CreateDirectory(logDir);

                logWriter = new StreamWriter(absoluteLogPath, append: false, System.Text.Encoding.UTF8) { AutoFlush = true };
                logWriter.WriteLine("=== Devcontainer Build Log ===");
                logWriter.WriteLine($"Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                logWriter.WriteLine($"Workspace: {workspaceFolder}");
                logWriter.WriteLine($"Volume: {volumeName}");
                logWriter.WriteLine();
                _logger.LogInformation("Streaming build log to: {LogPath}", absoluteLogPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to open build log for streaming: {LogPath}", buildLogPath);
                logWriter?.Dispose();
                logWriter = null;
            }

            result = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                devcontainerCommand,
                workingDir: workspaceFolder,
                timeoutSeconds: DevcontainerUpTimeoutSeconds,
                onOutput: logWriter != null ? chunk => logWriter.Write(chunk) : null,
                ct: ct);

            if (logWriter != null)
            {
                logWriter.WriteLine();
                logWriter.WriteLine($"=== Exit Code: {result.ExitCode} ===");
                logWriter.Dispose();
            }
        }
        else
        {
            result = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                devcontainerCommand,
                workingDir: workspaceFolder,
                timeoutSeconds: DevcontainerUpTimeoutSeconds,
                ct: ct);
        }

        if (!result.Success)
        {
            // Log full diagnostics before throwing
            _logger.LogError("devcontainer up failed. Full diagnostics:{NewLine}{Diagnostics}",
                Environment.NewLine, result.FormattedDiagnostics());

            // Include both stdout and stderr in exception message for better debugging
            var errorMessage = new StringBuilder();
            errorMessage.AppendLine("devcontainer up failed in bootstrap container");
            errorMessage.AppendLine();

            if (!string.IsNullOrWhiteSpace(result.Output))
            {
                errorMessage.AppendLine("STDOUT:");
                errorMessage.AppendLine(result.Output);
                errorMessage.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                errorMessage.AppendLine("STDERR:");
                errorMessage.AppendLine(result.Error);
            }

            throw new InvalidOperationException(errorMessage.ToString().TrimEnd());
        }

        _logger.LogDebug("devcontainer up output: {Output}", result.Output);

        // Fix workspace ownership: devcontainer up clones the repo as root (bootstrap container),
        // but the devcontainer runs as remoteUser (typically node/vscode, uid 1000).
        // Without this chown the devcontainer user cannot write to /workspaces/{project}.
        await FixFileOwnershipAsync(bootstrapContainerId, workspaceFolder);

        // Parse JSON output from last line that starts with {
        var lines = result.Output!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var jsonLine = lines.LastOrDefault(line => line.TrimStart().StartsWith("{"));

        if (string.IsNullOrEmpty(jsonLine))
        {
            throw new InvalidOperationException(
                "Could not find JSON output from devcontainer up command");
        }

        _logger.LogDebug("Parsing JSON line: {JsonLine}", jsonLine);

        // Deserialize to DevcontainerUpResult
        try
        {
            var upResult = JsonSerializer.Deserialize<DevcontainerUpResult>(jsonLine);

            if (upResult == null)
            {
                throw new InvalidOperationException("Failed to deserialize devcontainer up result");
            }

            _logger.LogInformation("devcontainer up completed with outcome: {Outcome}, containerId: {ContainerId}",
                upResult.Outcome, upResult.ContainerId);

            return upResult;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse devcontainer up JSON output: {JsonLine}", jsonLine);
            throw new InvalidOperationException(
                $"Failed to parse devcontainer up output: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Ensures <c>.devcontainer</c> files exist inside the project folder in the volume.
    /// If <paramref name="inlineFiles"/> is provided, those files are written unconditionally (overriding any
    /// existing .devcontainer from the cloned repo). Otherwise, falls back to a minimal default
    /// <c>devcontainer.json</c> only when the repo has none.
    /// </summary>
    private async Task EnsureDevcontainerConfigAsync(
        string bootstrapContainerId,
        string workspaceFolder,
        Dictionary<string, string>? inlineFiles,
        DevcontainerTemplateRef? template,
        string projectName,
        Action<string>? onProgress)
    {
        // Resolution order:
        //   1. inlineFiles (explicit operator override) — write as-is.
        //   2. template (server picked a curated one) — render via NuGet, write result.
        //   3. repo already has .devcontainer/devcontainer.json — leave it alone.
        //   4. fall back to the minimal default below (includes tmux for vibecast).
        if ((inlineFiles is null || inlineFiles.Count == 0) && template is not null && _templateRenderer is not null
            && !string.IsNullOrWhiteSpace(template.Id))
        {
            onProgress?.Invoke($"Resolving devcontainer template '{template.Id}'...");
            var rendered = await _templateRenderer.RenderAsync(
                template,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    { "ProjectName", projectName ?? string.Empty },
                    { "Template", template.Id },
                });
            if (rendered is { Count: > 0 })
            {
                inlineFiles = rendered;
            }
            else
            {
                onProgress?.Invoke($"Template '{template.Id}' could not be resolved — falling back to default.");
            }
        }

        if (inlineFiles is { Count: > 0 })
        {
            _logger.LogInformation(
                "Writing {Count} inline devcontainer files to {WorkspaceFolder}", inlineFiles.Count, workspaceFolder);
            onProgress?.Invoke($"Applying stage devcontainer ({inlineFiles.Count} files)...");

            // Ensure the .devcontainer directory exists
            var mkdirResult = await ExecuteInBootstrapAsync(
                bootstrapContainerId,
                $"mkdir -p {workspaceFolder}/.devcontainer",
                timeoutSeconds: 10);
            if (!mkdirResult.Success)
                _logger.LogWarning("mkdir .devcontainer failed: {Error}", mkdirResult.Error);

            foreach (var (relativePath, content) in inlineFiles)
            {
                var fullPath = $"{workspaceFolder}/{relativePath}";
                // Ensure parent directory exists (handles nested paths)
                var parentDir = System.IO.Path.GetDirectoryName(fullPath)?.Replace('\\', '/');
                if (!string.IsNullOrEmpty(parentDir))
                    await ExecuteInBootstrapAsync(bootstrapContainerId, $"mkdir -p {parentDir}", timeoutSeconds: 10);

                // Write via base64 to avoid shell escaping issues with arbitrary file content
                var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(content));
                var writeCmd = $"echo '{b64}' | base64 -d > {fullPath}";
                var writeResult = await ExecuteInBootstrapAsync(bootstrapContainerId, writeCmd, timeoutSeconds: 15);
                if (!writeResult.Success)
                    _logger.LogWarning("Failed to write {Path}: {Error}", relativePath, writeResult.Error);
                else
                    _logger.LogDebug("Wrote {Path}", relativePath);

                // Make shell scripts executable
                if (relativePath.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
                    await ExecuteInBootstrapAsync(bootstrapContainerId, $"chmod +x {fullPath}", timeoutSeconds: 5);
            }

            onProgress?.Invoke("Stage devcontainer files written.");
            return;
        }

        // Fallback: write a minimal default only if the repo has no devcontainer config
        var checkResult = await ExecuteInBootstrapAsync(
            bootstrapContainerId,
            $"test -f {workspaceFolder}/.devcontainer/devcontainer.json && echo exists || echo missing",
            timeoutSeconds: 10);

        if (checkResult.Output?.Trim() == "exists")
        {
            _logger.LogDebug("devcontainer.json found in {WorkspaceFolder}", workspaceFolder);
            return;
        }

        _logger.LogInformation(
            "No .devcontainer/devcontainer.json in {WorkspaceFolder} — generating default config", workspaceFolder);
        onProgress?.Invoke("No devcontainer.json found — creating default config...");

        // Default fallback used only when:
        //   1) the cloned repo has no .devcontainer/devcontainer.json, AND
        //   2) no template was provided via InlineDevcontainerFiles by the server.
        // Installs the three tools the runner pre-flights before starting the agent:
        // tmux, which vibecast owns the session in; ttyd, which broadcasts it; and the
        // claude CLI, which is what actually runs. A container missing any of them fails
        // the job at pre-flight, which is what a repo with no devcontainer config used to
        // do. Prefer a server-provided template via assembly-line settings for richer
        // setups — and note this covers only vibecast's default agent, so a station set
        // to codex or pi still needs its own devcontainer.
        //
        // ttyd comes from its GitHub release rather than apt: Debian bookworm has no
        // ttyd package, and the release assets are named for `uname -m` exactly
        // (ttyd.x86_64, ttyd.aarch64), so one command covers both architectures.
        //
        // claude installs without sudo on purpose. postCreateCommand runs as the remote
        // user, whose npm prefix (/usr/local/share/npm-global) is group-writable and on
        // the image's PATH; `sudo npm install -g` would put a root-owned tree under
        // root's prefix instead, which vibecast's `claude update` on every first spawn
        // then fails to write to.
        // Node 22, ikke 20: claude kræver Node 22+, og på en Node-20-base installerer
        // npm tavst den sidste Node-20-kompatible udgivelse i stedet. Det koster mere end
        // en gammel version — en gammel claude rammer ikke vibecasts auto-svar under
        // onboarding, og så står jobbet parkeret på en prompt til idle-timeouten slår til.
        // Runneren advarede allerede om det (AgenticsRunnerRunCommand.cs:2890); den
        // advarsel gjaldt sin EGEN standard. Målt 28-11-2026 på pksorensen-kartoteket,
        // hvor tre berigelseskort døde ens.
        const string defaultConfig = """
            {
              "name": "Agentics Runner",
              "image": "mcr.microsoft.com/devcontainers/typescript-node:22",
              "features": {},
              "postCreateCommand": "sudo apt-get update && sudo apt-get install -y --no-install-recommends tmux && sudo rm -rf /var/lib/apt/lists/* && sudo curl -fsSL --retry 5 --retry-all-errors --retry-delay 3 -o /usr/local/bin/ttyd https://github.com/tsl0922/ttyd/releases/download/1.7.7/ttyd.$(uname -m) && sudo chmod 755 /usr/local/bin/ttyd && (npm install -g @anthropic-ai/claude-code || (sleep 5 && npm install -g @anthropic-ai/claude-code))",
              "remoteEnv": {}
            }
            """;

        // Escape for sh -c single-quoted string
        var escaped = defaultConfig.Replace("'", "'\\''");
        var createCmd = $"mkdir -p {workspaceFolder}/.devcontainer && printf '%s' '{escaped}' > {workspaceFolder}/.devcontainer/devcontainer.json";

        var writeResult2 = await ExecuteInBootstrapAsync(bootstrapContainerId, createCmd, timeoutSeconds: 15);
        if (!writeResult2.Success)
        {
            _logger.LogWarning("Failed to write default devcontainer.json: {Error}", writeResult2.Error);
        }
        else
        {
            _logger.LogInformation("Default devcontainer.json written to {WorkspaceFolder}/.devcontainer", workspaceFolder);
            onProgress?.Invoke("Default devcontainer.json created (typescript-node:22 image)");
        }
    }

    /// <summary>
    /// The address to clone with. One on GitHub without a credential gets the one the runner serves for
    /// the job. Any other address is used as it is: the runner has nothing for it, and GitHub's credential
    /// must not be sent there.
    /// </summary>
    internal static async Task<(string Address, bool Missing)> CloneAddressAsync(string gitUrl, string? credentialSocketDir, string? jobToken)
    {
        if (string.IsNullOrEmpty(credentialSocketDir)
            || !Uri.TryCreate(gitUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return (gitUrl, false);

        var token = await FetchTokenFromCredentialSocketAsync(credentialSocketDir, uri.AbsolutePath.Trim('/'), jobToken);
        return string.IsNullOrEmpty(token)
            ? (gitUrl, true)
            : (GitCloneUrl.ForRepository(gitUrl, SecretValue.From(token)).Reveal()!, false);
    }

    /// <summary>
    /// Queries the local GitCredentialServer Unix socket to obtain the stored OAuth access token.
    /// It shows the job's token, as everything in the job's container does.
    /// Returns null if the socket is unavailable or the server returns an error.
    /// </summary>
    private static async Task<string?> FetchTokenFromCredentialSocketAsync(string socketDir, string repository, string? jobToken)
    {
        try
        {
            // Accept either the directory or the socket file path itself
            var socketPath = Directory.Exists(socketDir)
                ? Path.Combine(socketDir, "creds.sock")
                : socketDir;
            if (!File.Exists(socketPath))
                return null;

            var handler = new System.Net.Http.SocketsHttpHandler
            {
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new System.Net.Sockets.Socket(
                        System.Net.Sockets.AddressFamily.Unix,
                        System.Net.Sockets.SocketType.Stream,
                        System.Net.Sockets.ProtocolType.Unspecified);
                    await socket.ConnectAsync(
                        new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath), ct);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
            };

            using var http = new HttpClient(handler);
            if (!string.IsNullOrEmpty(jobToken))
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", jobToken);
            var json = await http.GetStringAsync($"http://localhost/git-credential?host=github.com&repo={Uri.EscapeDataString(repository)}");
            var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("password", out var pw) ? pw.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Runs in an ephemeral alpine/git container. Two paths, because a project whose
    /// repository exists but has never been pushed to is a normal state, not a fault:
    /// pks-agent-git's <c>InitBareRepo</c> points HEAD at the default branch and leaves
    /// the ref itself to be created by the first push, so <c>--branch main</c> against a
    /// brand-new project fails with "Remote branch main not found in upstream origin".
    ///
    /// The fallback tolerates exactly one cause — a remote advertising no heads at all.
    /// A non-empty repository that genuinely lacks the branch still fails, because
    /// inventing the branch there would silently start the job from the wrong history.
    ///
    /// No --depth=1: pks-agent-git's Smart-HTTP server never advertises the "shallow"
    /// capability and explicitly rejects shallow requests (see upload_pack.go), so a
    /// shallow clone fails outright rather than falling back to a full one.
    /// </summary>
    private const string CloneScript = """
        export GIT_TERMINAL_PROMPT=0
        url=$1; branch=$2; dest=$3; clean=${4:-}

        # $url may carry credentials (x-access-token:<token>@...). git writes whatever URL it
        # was handed straight into .git/config, which is wrong twice over: it leaves a live
        # credential on disk inside the volume, and it PINS the checkout to that one token --
        # git does not consult a credential helper while the remote URL already supplies a
        # password. A GitHub App token lasts one hour, so without this reset the first push
        # after the hour mark fails with a 403 on a job that was otherwise healthy.
        scrub() { [ -n "$clean" ] && git -C "$dest" remote set-url origin "$clean"; return 0; }

        if git clone --branch "$branch" "$url" "$dest"; then
          scrub
          exec git -C "$dest" rev-parse HEAD
        fi

        # The clone was refused. A failed clone removes $dest itself, so there is
        # nothing to clean up before trying again.
        refs=$(git ls-remote --heads "$url") || exit 128
        [ -z "$refs" ] || exit 128

        git clone "$url" "$dest" || exit 128
        scrub
        # Do not trust the server to advertise symref=HEAD: on an empty repository —
        # name the branch here so the first push creates the one the job asked for.
        git -C "$dest" symbolic-ref HEAD "refs/heads/$branch" || exit 128
        echo "empty repository - first push will create $branch"
        """;

    /// <summary>
    /// Clones a Git repository directly into a Docker named volume using a short-lived alpine/git container.
    /// No host-side git installation required; works cross-platform (Windows/Linux/macOS).
    /// Credentials must be embedded in <paramref name="gitUrl"/> (e.g. https://x-access-token:{token}@github.com/...).
    /// </summary>
    private async Task CloneIntoVolumeAsync(
        string volumeName,
        string gitUrl,
        string branch,
        string projectName,
        Action<string>? onProgress,
        string? credentialSocketDir = null,
        string? jobToken = null,
        CancellationToken ct = default)
    {
        // The URL `origin` is reset to once the clone succeeds, so the credential never lands in
        // the volume's .git/config and later fetches go back through the credential helper. It is
        // stripped rather than merely captured here because the caller may ALREADY have embedded a
        // token (RunnerContainerService builds its GitUrl with GitCloneUrl.ForRepository), so a
        // plain copy of the incoming value would carry the credential straight back in. See
        // CloneScript's scrub().
        var cleanUrl = PKS.Infrastructure.Services.Runner.GitCloneUrl.WithoutCredentials(gitUrl);

        (gitUrl, var missing) = await CloneAddressAsync(gitUrl, credentialSocketDir, jobToken);
        if (missing)
            _logger.LogWarning("The runner gave no credential for {GitUrl}. The clone fails if the repository is private", cleanUrl);

        // Redact credentials from log/progress messages
        var safeUrl = System.Text.RegularExpressions.Regex.Replace(gitUrl, @"(https?://)([^@]+)@", "$1***@");
        _logger.LogInformation("Cloning {GitUrl} branch {Branch} into volume {VolumeName}/{ProjectName}",
            safeUrl, branch, volumeName, projectName);

        // Pull alpine/git so the clone works on first run
        try
        {
            await _dockerClient.Images.CreateImageAsync(
                new Docker.DotNet.Models.ImagesCreateParameters { FromImage = "alpine/git", Tag = "latest" },
                null,
                new Progress<Docker.DotNet.Models.JSONMessage>(),
                ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Failed to pull alpine/git, attempting to use cached image");
        }

        var createParams = new CreateContainerParameters
        {
            Image = "alpine/git",
            Entrypoint = new[] { "/bin/sh" },
            Cmd = new[]
            {
                "-c",
                CloneScript,
                // $0 is a label only; the four that follow are $1..$4, passed as
                // arguments rather than interpolated so a token or a branch name
                // with shell metacharacters cannot escape into the command line.
                "pks-clone",
                gitUrl,
                branch,
                $"/workspace/{projectName}",
                cleanUrl
            },
            HostConfig = new HostConfig
            {
                AutoRemove = false,
                Binds = new List<string> { $"{volumeName}:/workspace" }
            }
        };

        var response = await _dockerClient.Containers.CreateContainerAsync(createParams);
        var containerId = response.ID;

        try
        {
            await _dockerClient.Containers.StartContainerAsync(containerId, new ContainerStartParameters());

            // A big repository on a slow connection takes a while, and a first job is often both.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(DownloadTimeoutSeconds));
            var waitResponse = await _dockerClient.Containers.WaitContainerAsync(containerId, cts.Token);

            if (waitResponse.StatusCode != 0)
            {
                // Capture container logs for a useful error message
                string logText = string.Empty;
                try
                {
                    var logStream = await _dockerClient.Containers.GetContainerLogsAsync(
                        containerId,
                        tty: false,
                        new Docker.DotNet.Models.ContainerLogsParameters
                        {
                            ShowStdout = true,
                            ShowStderr = true,
                            Tail = "20"
                        });
                    var outputBuilder = new StringBuilder();
                    var errorBuilder = new StringBuilder();
                    await ReadOutputToEndAsync(logStream, outputBuilder, errorBuilder, CancellationToken.None);
                    // Git may repeat the address, and the message ends in the job's log.
                    logText = System.Text.RegularExpressions.Regex.Replace(
                        (outputBuilder + "\n" + errorBuilder).Trim(), @"(https?://)[^/@\s]+@", "$1***@");
                }
                catch { /* log capture is best-effort */ }

                throw new InvalidOperationException(
                    $"git clone failed (exit {waitResponse.StatusCode}) — URL: {safeUrl}, branch: {branch}" +
                    (string.IsNullOrEmpty(logText) ? string.Empty : $"\n{logText}"));
            }

            // Capture the SHA printed by rev-parse HEAD
            string commitSha = string.Empty;
            try
            {
                var logStream = await _dockerClient.Containers.GetContainerLogsAsync(
                    containerId, tty: false,
                    new Docker.DotNet.Models.ContainerLogsParameters { ShowStdout = true, ShowStderr = false });
                var sb = new StringBuilder();
                await ReadOutputToEndAsync(logStream, sb, new StringBuilder(), CancellationToken.None);
                var sha = sb.ToString().Trim().Split('\n').LastOrDefault(l => l.Trim().Length == 40)?.Trim();
                if (!string.IsNullOrEmpty(sha)) commitSha = sha[..7];
            }
            catch { /* best-effort */ }

            var shaLabel = string.IsNullOrEmpty(commitSha) ? string.Empty : $" @ {commitSha}";
            onProgress?.Invoke($"Repository cloned into volume ({projectName}{shaLabel})");
            _logger.LogInformation("git clone into volume complete: {VolumeName}/{ProjectName}{Sha}", volumeName, projectName, shaLabel);
        }
        finally
        {
            // Always clean up the ephemeral clone container
            try
            {
                await _dockerClient.Containers.RemoveContainerAsync(
                    containerId,
                    new ContainerRemoveParameters { Force = true });
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to remove git clone container {ContainerId}", containerId);
            }
        }
    }

    /// <summary>
    /// Stops and optionally removes the bootstrap container
    /// </summary>
    /// <param name="containerId">ID of the bootstrap container to stop</param>
    /// <param name="remove">Whether to remove the container after stopping (default: true)</param>
    /// <param name="stopFirst">False kills it at once. It never reacts to a stop, so stopping takes the full 10 seconds</param>
    private async Task StopBootstrapContainerAsync(string containerId, bool remove = true, bool stopFirst = true)
    {
        try
        {
            _logger.LogDebug("Stopping bootstrap container: {ContainerId}", containerId);

            // Stop container with timeout
            if (stopFirst)
                await _dockerClient.Containers.StopContainerAsync(
                    containerId,
                    new ContainerStopParameters
                    {
                        WaitBeforeKillSeconds = 10
                    });

            if (remove)
            {
                _logger.LogDebug("Removing bootstrap container: {ContainerId}", containerId);

                // Remove container
                await _dockerClient.Containers.RemoveContainerAsync(
                    containerId,
                    new ContainerRemoveParameters
                    {
                        Force = true
                    });

                _logger.LogInformation("Bootstrap container stopped and removed: {ContainerId}", containerId);
            }
            else
            {
                _logger.LogInformation("Bootstrap container stopped: {ContainerId}", containerId);
            }
        }
        catch (Exception ex)
        {
            // Best-effort cleanup - don't throw exceptions
            _logger.LogWarning(ex, "Failed to stop/remove bootstrap container: {ContainerId}", containerId);
        }
    }

    #endregion

    #region Rebuild and Container Management

    /// <summary>
    /// Starts a stopped devcontainer
    /// </summary>
    /// <param name="containerId">Container ID to start</param>
    /// <returns>True if started successfully</returns>
    public async Task<bool> StartContainerAsync(string containerId)
    {
        try
        {
            _logger.LogInformation("Starting container: {ContainerId}", containerId);

            await _dockerClient.Containers.StartContainerAsync(
                containerId,
                new ContainerStartParameters());

            _logger.LogInformation("Container started successfully: {ContainerId}", containerId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start container: {ContainerId}", containerId);
            return false;
        }
    }

    /// <summary>
    /// Stops a running devcontainer
    /// </summary>
    /// <param name="containerId">Container ID to stop</param>
    /// <returns>True if stopped successfully</returns>
    public async Task<bool> StopContainerAsync(string containerId)
    {
        try
        {
            _logger.LogInformation("Stopping container: {ContainerId}", containerId);

            await _dockerClient.Containers.StopContainerAsync(
                containerId,
                new ContainerStopParameters
                {
                    WaitBeforeKillSeconds = 10
                });

            _logger.LogInformation("Container stopped successfully: {ContainerId}", containerId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop container: {ContainerId}", containerId);
            return false;
        }
    }

    /// <summary>
    /// Removes a devcontainer (must be stopped first)
    /// </summary>
    /// <param name="containerId">Container ID to remove</param>
    /// <param name="removeVolumes">Whether to remove associated volumes</param>
    /// <returns>True if removed successfully</returns>
    public async Task<bool> RemoveContainerAsync(string containerId, bool removeVolumes = false)
    {
        try
        {
            _logger.LogInformation("Removing container: {ContainerId}", containerId);

            await _dockerClient.Containers.RemoveContainerAsync(
                containerId,
                new ContainerRemoveParameters
                {
                    RemoveVolumes = removeVolumes,
                    Force = true
                });

            _logger.LogInformation("Container removed successfully: {ContainerId}", containerId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove container: {ContainerId}", containerId);
            return false;
        }
    }

    /// <summary>
    /// Rebuilds a devcontainer by stopping, removing, and recreating it
    /// </summary>
    /// <param name="options">Spawn options for the rebuild</param>
    /// <param name="existingContainerId">ID of existing container to replace</param>
    /// <param name="onProgress">Progress callback</param>
    /// <returns>Spawn result</returns>
    public async Task<DevcontainerSpawnResult> RebuildDevcontainerAsync(
        DevcontainerSpawnOptions options,
        string existingContainerId,
        Action<string>? onProgress = null)
    {
        _logger.LogInformation("Rebuilding devcontainer: {ContainerId}", existingContainerId);

        try
        {
            // Step 1: Stop the existing container
            onProgress?.Invoke("Stopping existing container...");
            var stopped = await StopContainerAsync(existingContainerId);
            if (!stopped)
            {
                return new DevcontainerSpawnResult
                {
                    Success = false,
                    Message = "Failed to stop existing container",
                    CompletedStep = DevcontainerSpawnStep.None
                };
            }

            // Step 2: Remove the existing container (preserve volume)
            onProgress?.Invoke("Removing existing container...");
            var removed = await RemoveContainerAsync(existingContainerId, removeVolumes: false);
            if (!removed)
            {
                return new DevcontainerSpawnResult
                {
                    Success = false,
                    Message = "Failed to remove existing container",
                    CompletedStep = DevcontainerSpawnStep.None
                };
            }

            // Step 3: Spawn new container with same configuration
            // Disable ReuseExisting to force creation of new container
            var rebuildOptions = new DevcontainerSpawnOptions
            {
                ProjectName = options.ProjectName,
                ProjectPath = options.ProjectPath,
                DevcontainerPath = options.DevcontainerPath,
                VolumeName = options.VolumeName,
                CopySourceFiles = options.CopySourceFiles,
                LaunchVsCode = options.LaunchVsCode,
                ReuseExisting = false, // Force new container creation
                Mode = options.Mode,
                UseBootstrapContainer = options.UseBootstrapContainer,
                BootstrapConfig = options.BootstrapConfig,
                BuildArgs = options.BuildArgs,
                BuildLogPath = options.BuildLogPath,
                ForwardDockerConfig = options.ForwardDockerConfig,
                DockerConfigPath = options.DockerConfigPath,
                RebuildBehavior = RebuildBehavior.Never, // Prevent rebuild loop
                SkipRebuild = false
            };

            onProgress?.Invoke("Creating new container...");
            var result = await SpawnLocalAsync(rebuildOptions, onProgress);

            if (result.Success)
            {
                _logger.LogInformation("Devcontainer rebuilt successfully: {ContainerId}", result.ContainerId);
                result.Message = "Devcontainer rebuilt successfully";
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rebuild devcontainer");
            return new DevcontainerSpawnResult
            {
                Success = false,
                Message = $"Rebuild failed: {ex.Message}",
                CompletedStep = DevcontainerSpawnStep.None
            };
        }
    }

    /// <summary>
    /// Computes configuration hash from host files (wrapper for IConfigurationHashService)
    /// </summary>
    /// <param name="projectPath">Project path</param>
    /// <param name="devcontainerPath">Path to .devcontainer directory</param>
    /// <returns>Configuration hash</returns>
    public async Task<string> ComputeConfigurationHashAsync(string projectPath, string devcontainerPath)
    {
        return await _configHashService.ComputeConfigurationHashAsync(projectPath, devcontainerPath);
    }

    /// <inheritdoc/>
    public async Task<(bool Success, string Output, string Error, int ExitCode)> ExecInContainerAsync(
        string containerId,
        string command,
        string? workingDir = null,
        int timeoutSeconds = 3600,
        Action<string>? onOutput = null,
        string? user = null)
    {
        var result = await ExecuteInBootstrapAsync(containerId, command, workingDir, timeoutSeconds, onOutput, user);
        return (result.Success, result.Output ?? string.Empty, result.Error ?? string.Empty, result.ExitCode);
    }

    public async Task CopyFileToContainerAsync(
        string containerId,
        string remotePath,
        byte[] content,
        int mode = 420,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(remotePath) || !remotePath.StartsWith('/'))
            throw new ArgumentException($"remotePath must be an absolute Linux path, got: {remotePath}", nameof(remotePath));

        // Split into directory + file name. Use Linux-only conventions; the host might be
        // Windows but the container target is always Linux.
        var lastSlash = remotePath.LastIndexOf('/');
        var dir = lastSlash == 0 ? "/" : remotePath.Substring(0, lastSlash);
        var fileName = remotePath.Substring(lastSlash + 1);
        if (string.IsNullOrEmpty(fileName))
            throw new ArgumentException($"remotePath must include a file name: {remotePath}", nameof(remotePath));

        _logger.LogDebug("CopyFileToContainerAsync: container={ContainerId} path={Path} size={Size}",
            containerId, remotePath, content.Length);

        // Ensure the destination directory exists. ExtractArchive does NOT create parents.
        var mkdir = await ExecuteInBootstrapAsync(containerId, $"mkdir -p '{dir}'", timeoutSeconds: 30);
        if (!mkdir.Success)
        {
            throw new InvalidOperationException(
                $"mkdir -p '{dir}' failed in container {containerId}: " +
                $"exit={mkdir.ExitCode} stderr={(mkdir.Error ?? string.Empty).TrimEnd()}");
        }

        // Build an uncompressed TAR archive in memory with a single regular-file entry.
        // The Docker daemon's extract endpoint unpacks it at `dir` so the file lands at
        // `dir/fileName` = remotePath. No argv ever carries the content.
        using var tarStream = new MemoryStream();
        using (var writer = new TarWriter(tarStream, TarEntryFormat.Ustar, leaveOpen: true))
        {
            var entry = new UstarTarEntry(TarEntryType.RegularFile, fileName)
            {
                DataStream = new MemoryStream(content),
                Mode = (UnixFileMode)mode,
                ModificationTime = DateTimeOffset.UtcNow,
            };
            writer.WriteEntry(entry);
        }
        tarStream.Position = 0;

        await _dockerClient.Containers.ExtractArchiveToContainerAsync(
            containerId,
            new ContainerPathStatParameters { Path = dir, AllowOverwriteDirWithFile = false },
            tarStream,
            ct);

        _logger.LogDebug("CopyFileToContainerAsync: wrote {Size} bytes to {Path}", content.Length, remotePath);
    }

    /// <summary>
    /// Computes configuration hash from files inside a Docker volume
    /// </summary>
    /// <param name="volumeName">Volume name to read from</param>
    /// <param name="projectName">Project name (determines path inside volume)</param>
    /// <returns>Configuration hash computed from volume files, or null if error</returns>
    public async Task<string?> ComputeVolumeHashAsync(string volumeName, string projectName)
    {
        string? tempDir = null;
        string? tempContainerId = null;

        try
        {
            _logger.LogDebug("Computing configuration hash from volume: {VolumeName}", volumeName);

            // 1. Create temp directory
            tempDir = Path.Combine(Path.GetTempPath(), $"pks-volume-hash-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            _logger.LogDebug("Created temp directory: {TempDir}", tempDir);

            // 2. Create temporary container with volume mounted (don't start it)
            var containerConfig = new CreateContainerParameters
            {
                Image = "alpine:latest",
                Cmd = new[] { "true" }, // No-op command
                HostConfig = new HostConfig
                {
                    Binds = new[] { $"{volumeName}:/workspaces:ro" }
                }
            };

            var container = await _dockerClient.Containers.CreateContainerAsync(containerConfig);
            tempContainerId = container.ID;
            _logger.LogDebug("Created temporary container: {ContainerId}", tempContainerId[..12]);

            // 3. Copy .devcontainer using docker cp
            var sourcePath = $"/workspaces/{projectName}/.devcontainer";
            var destPath = Path.Combine(tempDir, ".devcontainer");

            _logger.LogDebug("Copying {SourcePath} from container to {DestPath}", sourcePath, destPath);
            await RunDockerCommandAsync($"cp {tempContainerId}:{sourcePath} \"{destPath}\"");

            // 4. Compute hash using same service as host
            if (!Directory.Exists(destPath))
            {
                _logger.LogWarning("No .devcontainer found in volume {VolumeName}", volumeName);
                return null;
            }

            var hashResult = await _configHashService.ComputeConfigurationHashWithDetailsAsync(
                tempDir,
                destPath);

            _logger.LogInformation("Volume configuration hash computed: {Hash} (from {FileCount} files)",
                hashResult.Hash.Substring(0, 16) + "...",
                hashResult.IncludedFiles.Count);

            return hashResult.Hash;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to compute volume hash for {VolumeName}", volumeName);
            return null;
        }
        finally
        {
            // 5. Cleanup
            if (tempContainerId != null)
            {
                try
                {
                    await _dockerClient.Containers.RemoveContainerAsync(
                        tempContainerId,
                        new ContainerRemoveParameters { Force = true });
                    _logger.LogDebug("Removed temporary container: {ContainerId}", tempContainerId[..12]);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to cleanup temporary container: {ContainerId}", tempContainerId[..12]);
                }
            }

            if (tempDir != null && Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                    _logger.LogDebug("Cleaned up temp directory: {TempDir}", tempDir);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to cleanup temp directory: {TempDir}", tempDir);
                }
            }
        }
    }

    /// <summary>
    /// Syncs .devcontainer files from volume to host
    /// </summary>
    /// <param name="volumeName">Volume name to sync from</param>
    /// <param name="projectName">Project name (determines path inside volume)</param>
    /// <param name="hostProjectPath">Host project path to sync to</param>
    /// <returns>True if sync successful</returns>
    public async Task<bool> SyncVolumeToHostAsync(
        string volumeName,
        string projectName,
        string hostProjectPath)
    {
        string? tempContainerId = null;

        try
        {
            _logger.LogInformation("Syncing .devcontainer from volume {VolumeName} to host {HostPath}",
                volumeName, hostProjectPath);

            // 1. Create temporary container with volume mounted (don't start it)
            var containerConfig = new CreateContainerParameters
            {
                Image = "alpine:latest",
                Cmd = new[] { "true" },
                HostConfig = new HostConfig
                {
                    Binds = new[] { $"{volumeName}:/workspaces:ro" }
                }
            };

            var container = await _dockerClient.Containers.CreateContainerAsync(containerConfig);
            tempContainerId = container.ID;
            _logger.LogDebug("Created temporary container: {ContainerId}", tempContainerId[..12]);

            // 2. Copy .devcontainer directory from volume to host
            var sourcePath = $"/workspaces/{projectName}/.devcontainer";
            var destPath = Path.Combine(hostProjectPath, ".devcontainer");

            // Backup existing .devcontainer on host
            if (Directory.Exists(destPath))
            {
                var backupPath = $"{destPath}.backup-{DateTime.UtcNow:yyyyMMddHHmmss}";
                _logger.LogInformation("Backing up existing .devcontainer to: {BackupPath}", backupPath);
                Directory.Move(destPath, backupPath);
            }

            // Copy from volume
            _logger.LogDebug("Copying {SourcePath} from container to {DestPath}", sourcePath, destPath);
            await RunDockerCommandAsync($"cp {tempContainerId}:{sourcePath} \"{hostProjectPath}\"");

            _logger.LogInformation("Successfully synced .devcontainer from volume to host");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to sync volume to host");
            return false;
        }
        finally
        {
            // Cleanup
            if (tempContainerId != null)
            {
                try
                {
                    await _dockerClient.Containers.RemoveContainerAsync(
                        tempContainerId,
                        new ContainerRemoveParameters { Force = true });
                    _logger.LogDebug("Removed temporary container: {ContainerId}", tempContainerId[..12]);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to cleanup temporary container: {ContainerId}", tempContainerId[..12]);
                }
            }
        }
    }

    #endregion
}

/// <summary>
/// Extension methods for process timeout
/// </summary>
internal static class ProcessExtensions
{
    public static async Task<bool> WaitForExitAsync(this Process process, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<bool>();

        void ProcessExited(object? sender, EventArgs e)
        {
            tcs.TrySetResult(true);
        }

        process.Exited += ProcessExited;
        process.EnableRaisingEvents = true;

        if (process.HasExited)
        {
            return true;
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var registration = timeoutCts.Token.Register(() => tcs.TrySetResult(false));

        var exited = await tcs.Task;
        if (exited)
        {
            // `Exited` fires when the process ends, not when its redirected output
            // has been read. A caller that reads stdout through BeginOutputReadLine
            // could see an empty string from a command that printed fine — under
            // load `devcontainer --version` and `which devcontainer` both came back
            // empty and a sponsor job failed with "devcontainer CLI is not
            // installed" (16/12-2026). The BCL overload waits for EOF on both
            // streams; the process has already exited, so this returns promptly.
            await process.WaitForExitAsync();
        }
        return exited;
    }
}

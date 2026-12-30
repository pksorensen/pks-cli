using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PKS.Infrastructure.Services.AgenticsProxy;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;

namespace PKS.Commands.Agentics.Runner;

/// <summary>
/// code_step jobs: the deterministic counterpart of an agent job, like a GitHub Actions
/// <c>run:</c> step. The job gets the same devcontainer an agent job gets (same proxies, claim,
/// credentials, warm-container reuse and checkout, via <see cref="ProvisionJobContainerAsync"/>),
/// then runs ONE shell command in the checkout -- no vibecast, no Claude -- and reports the exit
/// code as the job's conclusion.
///
/// Wire contract: <c>agentDefinition.jobType == "code_step"</c>,
/// <c>agentDefinition.codeStepPayload = { command, timeoutMs?, models? }</c>, <c>needs: ["code-step:v1"]</c>.
/// Completion is a single PATCH <c>{status:"completed", conclusion:"success"|"failure", logs}</c>.
/// </summary>
public partial class AgenticsRunnerRunCommand
{
    /// <summary>Capability string a runner advertises when it can run code_step jobs.</summary>
    internal const string CodeStepCapability = "code-step:v1";

    /// <summary>Default wall-clock budget for one code step.</summary>
    internal const int CodeStepDefaultTimeoutMs = 10 * 60 * 1000;

    internal const string MaxCodeStepsVariable = "PKS_CODE_STEPS_MAX";

    internal const int DefaultMaxCodeSteps = 1;

    /// <summary>How many code steps run side by side. Each has a container of its own, so the number is capped.</summary>
    internal static int MaxCodeSteps(string? value) =>
        int.TryParse(value, out var max) && max > 0 ? Math.Min(max, 8) : DefaultMaxCodeSteps;

    internal const string CodeStepModelsVariable = "PKS_CODE_STEP_MODELS";

    /// <summary>Model calls one code step can make. The largest step in use makes about 25, before retries.</summary>
    internal const int MaxCodeStepModelCalls = 200;

    /// <summary>The projects whose code steps may call models on this runner's Foundry login: <c>owner/project</c>,
    /// separated by commas, or <c>*</c>. The line asks with <c>models: true</c>, but its editors do not pay for the
    /// calls, so the runner's owner has the last word. None by default.</summary>
    internal string? CodeStepModelProjects { get; init; } = Environment.GetEnvironmentVariable(CodeStepModelsVariable);

    internal static bool MayUseModels(string? projects, string owner, string project) =>
        (projects ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(p => p == "*" || string.Equals(p, $"{owner}/{project}", StringComparison.OrdinalIgnoreCase));

    /// <summary>The code steps running now. A job without a task uses the project's one container, and counts
    /// here as the task <c>""</c>.</summary>
    internal ThreadTurnSlots CodeSteps { get; init; } = new(MaxCodeSteps(Environment.GetEnvironmentVariable(MaxCodeStepsVariable)));

    private static string TaskKey(RunnerJob job) => job.AgentDef?.TaskId ?? "";

    /// <summary>Whether this process still works on the job, outside the loop that takes one at a time.</summary>
    internal bool IsRunningBesideTheLoop(string jobId) =>
        CodeSteps.IsRunning(jobId) || (_threadTurns?.IsRunning(jobId) ?? false);

    /// <summary>
    /// Runs a code step that already holds its slot. The slot is given back last, after the job's proxies are
    /// gone: closing them deletes the socket in the task's folder, which the task's next job would lose.
    /// </summary>
    private async Task RunCodeStepAsync(
        AgenticsRunnerRegistration registration, RunnerJob job, GitCredentialServer credentialServer, CancellationToken ct)
    {
        try
        {
            _console.MarkupLine($"[green]Job received:[/] {job.Id.EscapeMarkup()} (code step)");
            System.Diagnostics.ActivityContext parent = default;
            if (!string.IsNullOrEmpty(job.AgentDef?.Traceparent))
                System.Diagnostics.ActivityContext.TryParse(job.AgentDef.Traceparent, null, isRemote: true, out parent);
            using var activity = _activitySource.StartActivity("runner.execute_job", System.Diagnostics.ActivityKind.Consumer, parent);
            activity?.SetTag("agentics.job_id", job.Id);
            activity?.SetTag("agentics.task_id", job.AgentDef?.TaskId);
            activity?.SetTag("agentics.assembly_line_id", job.AgentDef?.AssemblyLineId);
            activity?.SetTag("agentics.mode", "code_step");
            await ExecuteCodeStepJobAsync(registration, job, credentialServer, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Its note is still there, so the next poll reports the job as ended.
            _console.MarkupLine($"[red]code_step failed:[/] {job.Id.EscapeMarkup()} {ex.Message.EscapeMarkup()}");
        }
        finally
        {
            CodeSteps.Release(job.Id);
        }
    }

    /// <summary>
    /// Upper bound on the <c>logs</c> a code_step completion carries. The server keeps the full
    /// string on the job, but the task comment it writes from a bare job's logs is the FIRST 2000
    /// characters (www-site <c>job-conclusion.ts</c>, <c>LOG_EXCERPT_MAX</c>). Capping at that size
    /// means the comment shows the <c>exit</c> line and the real end of the output rather than
    /// the middle of it.
    /// </summary>
    internal const int CodeStepLogsMaxChars = 2000;

    /// <summary><c>agentDefinition.codeStepPayload</c>.</summary>
    internal sealed class CodeStepPayloadModel
    {
        public string Command { get; set; } = "";
        public int? TimeoutMs { get; set; }

        /// <summary>The step calls a model through the runner's Foundry login. See <see cref="BuildCodeStepModelExportLines"/>.</summary>
        public bool? Models { get; set; }
    }

    /// <summary>Where the spawner mounts the job's <see cref="AgenticsProxy"/> socket.</summary>
    internal const string ContainerProxySocket = "/var/run/pks-agentics/proxy.sock";

    /// <summary>
    /// Which card and line the step works on. The ids are the server's own; one that does not look like an id is
    /// refused, because scripts put them straight into URLs. An id the job does not have is left out.
    /// </summary>
    internal static IReadOnlyList<string> BuildCodeStepIdentityExportLines(string? taskId, string? assemblyLineId)
    {
        var lines = new List<string>();
        foreach (var (name, id) in new[] { ("AGENTICS_TASK_ID", taskId), ("AGENTICS_ASSEMBLY_LINE_ID", assemblyLineId) })
        {
            if (string.IsNullOrEmpty(id)) continue;
            if (!CodeStepIdRegex().IsMatch(id))
                throw new InvalidOperationException($"{name}: the job definition has an id with characters that are not allowed");
            lines.Add($"export {name}={ShellSingleQuote(id)}");
        }
        return lines;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-][A-Za-z0-9._-]{0,199}\z")]
    private static partial Regex CodeStepIdRegex();

    /// <summary>
    /// What <c>models: true</c> adds: the proxy socket and a token that reaches only the responses endpoint of the
    /// runner's Foundry resource and dies with the job. The bootstrap token, which opens every host the proxy
    /// knows, is not handed out. Throws when the runner's owner has not opened models for the project, or the
    /// runner has no Foundry login, so the step fails instead of running without the model it asked for.
    /// </summary>
    internal static IReadOnlyList<string> BuildCodeStepModelExportLines(
        AgenticsProxy proxy, AgenticsProxyOptions options, string? allowedProjects, string owner, string project)
    {
        if (!MayUseModels(allowedProjects, owner, project))
            throw new InvalidOperationException(
                $"the step asks for models, but this runner does not allow it for {owner}/{project} (set {CodeStepModelsVariable}={owner}/{project} on the runner and start it again)");
        var host = FoundryResponsesHost(options)
            ?? throw new InvalidOperationException(
                "the step asks for models, but this runner has no Foundry login (run `pks foundry init` on the runner and start it again)");
        return
        [
            $"export AGENTICS_PROXY_SOCKET={ContainerProxySocket}",
            $"export AGENTICS_MODEL_TOKEN={ShellSingleQuote(proxy.IssueToken(host, [ResponsesPath], HttpMethod.Post.Method, MaxCodeStepModelCalls))}",
            $"export AGENTICS_MODEL_HOST={ShellSingleQuote(host)}",
        ];
    }

    private const string ResponsesPath = "/openai/v1/responses";

    private static string? FoundryResponsesHost(AgenticsProxyOptions options) =>
        options.AllowedHosts.Keys.FirstOrDefault(h => h.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Test seam: deserializes an <c>agentDefinition</c> JSON object exactly the way the poll loop
    /// does (same <see cref="JsonOptions"/>) and returns its job type and code-step payload.
    /// </summary>
    internal static (string? JobType, CodeStepPayloadModel? Payload) ParseCodeStepAgentDefinition(string agentDefinitionJson)
    {
        var def = JsonSerializer.Deserialize<RunnerAgentDefinition>(agentDefinitionJson, JsonOptions);
        return (def?.JobType, def?.CodeStepPayload);
    }

    /// <summary>The timeout to apply, in whole seconds: <c>timeoutMs</c> when positive, else 10 minutes.</summary>
    /// <summary>
    /// The line files a job writes into its worktree: paths are made relative and anything
    /// that climbs out of the workspace is dropped. Files under <c>.agentics/scripts/</c> are
    /// executable (0755) so a station can name one as its command; everything else is 0644.
    /// </summary>
    internal static IReadOnlyList<(string RelPath, string Content, int Mode)> LineFilesToMaterialize(
        IReadOnlyDictionary<string, string>? files)
    {
        var result = new List<(string, string, int)>();
        if (files is null) return result;
        foreach (var (relPath, content) in files)
        {
            var safeRel = relPath.Replace("\\", "/").TrimStart('/');
            if (safeRel.Length == 0 || safeRel.Split('/').Any(seg => seg == "..")) continue;
            var mode = safeRel.StartsWith(".agentics/scripts/", StringComparison.Ordinal) ? 493 /* 0o755 */ : 420 /* 0o644 */;
            result.Add((safeRel, content, mode));
        }
        return result;
    }

    internal static int CodeStepTimeoutSeconds(int? timeoutMs)
    {
        var ms = timeoutMs is > 0 ? timeoutMs.Value : CodeStepDefaultTimeoutMs;
        return Math.Max(1, (int)Math.Ceiling(ms / 1000.0));
    }

    /// <summary>
    /// Maps a code step's outcome to the completion PATCH's conclusion and logs. Exit 0 is
    /// success; any other exit code, a timeout, or an error before the command could run is
    /// failure. Logs start with one <c>exit &lt;code&gt;</c> line, then <c>timed out after Ns</c> /
    /// the error when there is one, then as much of the END of the combined output as fits in
    /// <see cref="CodeStepLogsMaxChars"/>.
    /// </summary>
    internal static (string Conclusion, string Logs) FormatCodeStepCompletion(
        int exitCode, string? output, bool timedOut = false, int timeoutSeconds = 0, string? error = null)
    {
        var success = exitCode == 0 && !timedOut && string.IsNullOrEmpty(error);
        var header = new StringBuilder();
        header.Append("exit ").Append(exitCode).Append('\n');
        if (timedOut)
            header.Append("timed out after ").Append(timeoutSeconds).Append("s\n");
        if (!string.IsNullOrEmpty(error))
            header.Append(error.Trim()).Append('\n');

        var head = header.ToString();
        if (head.Length > CodeStepLogsMaxChars)
            head = head[..CodeStepLogsMaxChars];
        var body = (output ?? "").TrimEnd();
        var room = CodeStepLogsMaxChars - head.Length;
        if (body.Length > room)
            body = room > 0 ? body[^room..] : "";
        return (success ? "success" : "failure", (head + body).TrimEnd('\n'));
    }

    /// <summary>
    /// Whether an exit code from the <c>timeout</c>-wrapped exec means the limit was hit: 124
    /// (timeout(1) sent TERM) or 137 (it followed up with KILL), and only when the step actually
    /// ran that long -- a command OOM-killed after two seconds also exits 137.
    /// </summary>
    internal static bool IsCodeStepTimeout(int exitCode, TimeSpan elapsed, int timeoutSeconds) =>
        exitCode is 124 or 137 && elapsed >= TimeSpan.FromSeconds(Math.Max(0, timeoutSeconds - 1));

    /// <summary>
    /// The bash script a code step runs: the job's AGENTICS_* environment (the same lines start.sh
    /// gets), cd into the checkout, then the command in a login shell. Written to a file rather
    /// than passed on the exec command line, so the tokens never appear in a logged argv.
    /// </summary>
    internal static string BuildCodeStepScript(IEnumerable<string> exportLines, string workspaceFolder, string command, string? pidFile = null)
    {
        var sb = new StringBuilder();
        sb.Append("#!/bin/bash\n");
        // `exec` below keeps this PID, so the runner can kill the command by it if timeout(1)
        // is missing from the image.
        if (pidFile != null)
            sb.Append("echo $$ > ").Append(ShellSingleQuote(pidFile)).Append('\n');
        // Same user-local bin dirs start.sh puts first, so tools like agent-share resolve.
        sb.Append("export PATH=\"$HOME/.local/bin:/home/node/.local/bin:/usr/local/bin:/usr/bin:/bin:$PATH\"\n");
        sb.Append("export LANG=${LANG:-C.UTF-8}\n");
        sb.Append("export LC_ALL=${LC_ALL:-C.UTF-8}\n");
        foreach (var line in exportLines)
            sb.Append(line).Append('\n');
        sb.Append("cd ").Append(ShellSingleQuote(workspaceFolder)).Append(" || exit 1\n");
        sb.Append("exec bash -lc ").Append(ShellSingleQuote(command)).Append('\n');
        return sb.ToString();
    }

    private async Task ExecuteCodeStepJobAsync(
        AgenticsRunnerRegistration registration,
        RunnerJob job,
        GitCredentialServer credentialServer,
        CancellationToken ct)
    {
        using var client = _httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", registration.Token);
        var baseUrl = $"{registration.ApiBase}/api/owners/{registration.Owner}/projects/{registration.Project}";

        await using var container = new JobContainerContext();
        bool claimed;
        try
        {
            claimed = await ProvisionJobContainerAsync(container, registration, job, credentialServer, client, baseUrl, ct);
        }
        catch (Exception ex) when (container.RunId is null)
        {
            // Failed before the claim -- the job is still queued, nothing to report.
            _console.MarkupLine($"[red]code_step {job.Id.EscapeMarkup()}: could not start: {ex.Message.EscapeMarkup()}[/]");
            return;
        }
        catch (Exception ex)
        {
            await ConcludeCodeStepAsync(client, baseUrl, container.RunId!, registration, job.Id,
                FormatCodeStepCompletion(-1, null, error: $"container setup failed: {ex.Message}"));
            return;
        }
        if (!claimed) return;
        var runId = container.RunId!;

        if (container.FailureMessage is { } spawnFailure)
        {
            await ConcludeCodeStepAsync(client, baseUrl, runId, registration, job.Id,
                FormatCodeStepCompletion(-1, null, error: $"devcontainer spawn failed: {spawnFailure}"));
            return;
        }

        // Like mcp_task: a poll may carry only `needs`, with agentDefinition on the claim's job.
        var definition = job.AgentDef;
        if (definition?.CodeStepPayload is null
            && container.ClaimData is { ValueKind: JsonValueKind.Object } claim
            && claim.TryGetProperty("job", out var claimedJob) && claimedJob.ValueKind == JsonValueKind.Object
            && claimedJob.TryGetProperty("agentDefinition", out var claimedDef) && claimedDef.ValueKind == JsonValueKind.Object)
        {
            definition = claimedDef.Deserialize<RunnerAgentDefinition>(JsonOptions) ?? definition;
        }
        var payload = definition?.CodeStepPayload;
        if (string.IsNullOrWhiteSpace(payload?.Command))
        {
            await ConcludeCodeStepAsync(client, baseUrl, runId, registration, job.Id,
                FormatCodeStepCompletion(-1, null, error: "codeStepPayload.command is missing"));
            return;
        }

        var containerId = container.ContainerId!;
        var timeoutSeconds = CodeStepTimeoutSeconds(payload.TimeoutMs);
        string? scriptDir = null;
        IReadOnlyList<string> stepLines;
        try
        {
            stepLines =
            [
                .. BuildCodeStepIdentityExportLines(definition!.TaskId, definition.AssemblyLineId),
                .. payload.Models == true
                    ? BuildCodeStepModelExportLines(container.AgenticsProxy!, container.AgenticsProxyOptions!,
                        CodeStepModelProjects, registration.Owner, registration.Project)
                    : [],
            ];
        }
        catch (InvalidOperationException ex)
        {
            await ConcludeCodeStepAsync(client, baseUrl, runId, registration, job.Id,
                FormatCodeStepCompletion(-1, null, error: ex.Message));
            return;
        }
        (string Conclusion, string Logs) completion;
        var stepRan = false;
        try
        {
            var workspaceFolder = $"/workspaces/{container.SpawnOptions!.ProjectName}";
            var agentUser = await ResolveAgentUserAsync(containerId, workspaceFolder, container.AgentUser);
            await InstallGitCredentialHelperAsync(containerId, agentUser, container.JobToken);

            var home = await _spawnerService.ExecInContainerAsync(containerId,
                "printf %s \"$HOME\"", timeoutSeconds: 10, user: agentUser);
            if (!home.Success || string.IsNullOrWhiteSpace(home.Output))
                throw new InvalidOperationException($"could not resolve $HOME in the container (exit {home.ExitCode})");
            // The line's own files (.agentics/specs, .agentics/scripts) are part of the line,
            // not of the project repo the job checked out — without them a station whose
            // command is `.agentics/scripts/watch.sh` finds nothing to run.
            var lineFiles = LineFilesToMaterialize(definition?.AgenticsSpecFiles);
            foreach (var (relPath, content, mode) in lineFiles)
            {
                await _spawnerService.CopyFileToContainerAsync(containerId, $"{workspaceFolder}/{relPath}",
                    Encoding.UTF8.GetBytes(content), mode: mode, ct);
            }
            if (lineFiles.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(agentUser))
                {
                    await _spawnerService.ExecInContainerAsync(containerId,
                        $"chown -R \"$(id -u {agentUser}):$(id -g {agentUser})\" {ShellSingleQuote($"{workspaceFolder}/.agentics")}",
                        timeoutSeconds: 30, user: "root");
                }
                _console.MarkupLine($"  [green]✓[/] materialized {lineFiles.Count} line file(s) → {workspaceFolder.EscapeMarkup()}/.agentics/");
            }

            scriptDir = $"{home.Output.Trim()}/.code-step-jobs/{job.Id}";
            var scriptPath = $"{scriptDir}/run.sh";
            var pidFile = $"{scriptDir}/pid";

            var (serverUri, _, _, agenticServerForContainer) = ResolveContainerServer(registration);
            var exportLines = BuildJobAgenticsExportLines(registration, job.Id, container.JobToken, container.PlatformToken,
                agenticServerForContainer, job.AgentDef?.OperatorConfig?.ServerUrl, serverUri);
            await _spawnerService.CopyFileToContainerAsync(containerId, scriptPath,
                Encoding.UTF8.GetBytes(BuildCodeStepScript([.. exportLines, .. stepLines], workspaceFolder, payload.Command, pidFile)),
                mode: 420 /* 0o644 */, ct);
            // The archive endpoint lands the file owned by root; hand it to the user that runs it
            // and close it to everyone else, since it carries the job's tokens. With no known user
            // it stays 0644 so the image's default user can still read it.
            if (!string.IsNullOrWhiteSpace(agentUser))
            {
                await _spawnerService.ExecInContainerAsync(containerId,
                    $"chown -R \"$(id -u {agentUser}):$(id -g {agentUser})\" {ShellSingleQuote(scriptDir)} && chmod 600 {ShellSingleQuote(scriptPath)}",
                    timeoutSeconds: 30, user: "root");
            }

            _console.MarkupLine($"[cyan]code_step {job.Id.EscapeMarkup()}: running in {workspaceFolder.EscapeMarkup()} (timeout {timeoutSeconds}s)[/]");
            // `timeout` kills the command inside the container; ExecInContainerAsync's own timeout
            // only stops reading, so it is set a little later as a backstop. 2>&1 keeps stdout and
            // stderr in one ordered stream.
            var quotedScript = ShellSingleQuote(scriptPath);
            await PostCodeStepProgressAsync(client, baseUrl, runId, job.Id, CodeStepStartedMessage(payload.Command));
            stepRan = true;
            // The output also goes to the job's build log while the step runs, so a long step is
            // not a silent card. Completion below is unchanged: it still carries the tail.
            var jobId = job.Id;
            await using var liveLog = new CodeStepLogStreamer(
                (chunk, postCt) => PostCodeStepLogChunkAsync(client, baseUrl, runId, jobId, chunk, postCt),
                reason => _console.MarkupLine($"[dim]code_step {jobId.EscapeMarkup()}: build log chunk dropped ({reason.EscapeMarkup()})[/]"));
            liveLog.Start();
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            (bool Success, string Output, string Error, int ExitCode) exec;
            try
            {
                exec = await _spawnerService.ExecInContainerAsync(containerId,
                    $"if command -v timeout >/dev/null 2>&1; then timeout -k 10 {timeoutSeconds} bash {quotedScript}; else bash {quotedScript}; fi 2>&1",
                    workingDir: workspaceFolder,
                    timeoutSeconds: timeoutSeconds + 30,
                    onOutput: liveLog.Append,
                    user: agentUser);
            }
            finally
            {
                stopwatch.Stop();
                await liveLog.CompleteAsync();
            }

            var output = exec.Output + (string.IsNullOrEmpty(exec.Error) ? "" : "\n" + exec.Error);
            var hostTimedOut = exec.ExitCode == -1 && exec.Error.Contains("timed out", StringComparison.OrdinalIgnoreCase);
            if (hostTimedOut)
            {
                // No `timeout` in the image, or it did not get the process down: kill it, and its
                // children, by the PID the script recorded before exec'ing the command.
                var quotedPid = ShellSingleQuote(pidFile);
                await _spawnerService.ExecInContainerAsync(containerId,
                    $"p=$(cat {quotedPid} 2>/dev/null) && [ -n \"$p\" ] && {{ pkill -KILL -P \"$p\" 2>/dev/null; kill -KILL \"$p\" 2>/dev/null; }}; true",
                    timeoutSeconds: 10, user: "root");
            }
            var timedOut = hostTimedOut || IsCodeStepTimeout(exec.ExitCode, stopwatch.Elapsed, timeoutSeconds);
            completion = timedOut
                ? FormatCodeStepCompletion(exec.ExitCode, exec.Output, timedOut: true, timeoutSeconds: timeoutSeconds)
                : exec.ExitCode == -1 && !string.IsNullOrEmpty(exec.Error)
                    ? FormatCodeStepCompletion(-1, exec.Output, error: exec.Error)
                    : FormatCodeStepCompletion(exec.ExitCode, output);
            _console.MarkupLine(completion.Conclusion == "success"
                ? $"[green]code_step {job.Id.EscapeMarkup()}: exit 0[/]"
                : $"[yellow]code_step {job.Id.EscapeMarkup()}: {completion.Logs.Split('\n')[0].EscapeMarkup()}{(timedOut ? $" (timed out after {timeoutSeconds}s)" : "")}[/]");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            completion = FormatCodeStepCompletion(-1, null, error: "runner shut down while the step was running");
        }
        catch (Exception ex)
        {
            completion = FormatCodeStepCompletion(-1, null, error: ex.Message);
        }
        finally
        {
            if (scriptDir != null)
            {
                try
                {
                    await _spawnerService.ExecInContainerAsync(containerId,
                        $"rm -rf {ShellSingleQuote(scriptDir)}", timeoutSeconds: 10, user: "root");
                }
                catch { /* best-effort: the script holds this job's tokens, which expire anyway */ }
            }
        }

        if (stepRan)
            await PostCodeStepProgressAsync(client, baseUrl, runId, job.Id, CodeStepFinishedMessage(completion.Logs));
        await ConcludeCodeStepAsync(client, baseUrl, runId, registration, job.Id, completion);
        // The container itself is left warm, exactly like an agent job's (ADR 0002/0003); the
        // reaper and `pks agentics runner cleanup` own its removal.
    }

    /// <summary>Progress stage a code step reports when it starts and when it ends.</summary>
    internal const string CodeStepProgressStage = "code_step";

    internal const int CodeStepProgressCommandChars = 120;

    /// <summary>
    /// <c>running: &lt;command&gt;</c>, the command cut to <see cref="CodeStepProgressCommandChars"/>. Only the
    /// station's own command, never the script around it, which carries the job's tokens.
    /// </summary>
    internal static string CodeStepStartedMessage(string command)
    {
        var oneLine = command.Trim().ReplaceLineEndings(" ");
        return "running: " + (oneLine.Length > CodeStepProgressCommandChars
            ? oneLine[..CodeStepProgressCommandChars] + "…"
            : oneLine);
    }

    /// <summary>The first line of the completion logs: <c>exit &lt;code&gt;</c>, plus the timeout when there was one.</summary>
    internal static string CodeStepFinishedMessage(string completionLogs)
    {
        var lines = completionLogs.Split('\n');
        return lines.Length > 1 && lines[1].StartsWith("timed out after ", StringComparison.Ordinal)
            ? $"{lines[0]} ({lines[1]})"
            : lines[0];
    }

    /// <summary>One progress entry, bounded so a slow platform cannot hold the step up.</summary>
    private async Task PostCodeStepProgressAsync(HttpClient client, string baseUrl, string runId, string jobId, string message)
    {
        using var cts = new CancellationTokenSource(CodeStepLogStreamer.DefaultPostTimeout);
        await PostJobProgressAsync(client, baseUrl, runId, jobId, CodeStepProgressStage, message, cts.Token);
    }

    /// <summary>
    /// One build-log chunk to the same endpoint the provisioning tailer uses. Throws on a non-2xx, so
    /// <see cref="CodeStepLogStreamer"/> reports the chunk as dropped.
    /// </summary>
    private static async Task PostCodeStepLogChunkAsync(
        HttpClient client, string baseUrl, string runId, string jobId, string chunk, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/runs/{runId}/jobs/{jobId}/logs")
        {
            Content = new StringContent(chunk, Encoding.UTF8, "text/plain"),
        };
        using var resp = await client.SendAsync(msg, ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"POST logs returned {(int)resp.StatusCode}");
    }

    private async Task ConcludeCodeStepAsync(
        HttpClient client, string baseUrl, string runId, AgenticsRunnerRegistration registration,
        string jobId, (string Conclusion, string Logs) completion)
    {
        // CancellationToken.None: a shutdown must still be able to conclude the job it claimed.
        await PatchJobStatusWithLogsAsync(client, baseUrl, runId, jobId,
            "completed", completion.Conclusion, completion.Logs, CancellationToken.None);
        await ReportJobResultAsync(registration,
            completion.Conclusion == "success" ? "success" : "failed",
            completion.Conclusion == "success" ? null : completion.Logs.Split('\n')[0],
            CancellationToken.None);
    }

    // ── Shared with the agent spawn path ─────────────────────────────────────────────────────

    /// <summary>
    /// The per-job resources a devcontainer job holds for its whole life, plus what
    /// <see cref="ProvisionJobContainerAsync"/> produced. Disposing it stops the proxies in the
    /// reverse order they were started (git, OTLP, Agentics) -- what the agent path's three
    /// <c>await using</c> locals did before they moved here.
    /// </summary>
    private sealed class JobContainerContext : IAsyncDisposable
    {
        public AgenticsProxy? AgenticsProxy { get; set; }
        public AgenticsProxyOptions? AgenticsProxyOptions { get; set; }
        public string? ClaudeVolumeName { get; set; }
        public OtlpProxy? OtlpProxy { get; set; }
        public PKS.Infrastructure.Services.GitProxy.GitProxyDaemon? GitProxy { get; set; }
        public bool HasMarketplaceTokens { get; set; }
        /// <summary>Set once the job is claimed.</summary>
        public string? RunId { get; set; }
        public string? ContainerId { get; set; }
        public string? AgentUser { get; set; }
        public DevcontainerSpawnOptions? SpawnOptions { get; set; }
        public string? JobToken { get; set; }
        /// <summary>The platform's token for this job; null from a platform that issues none.</summary>
        public string? PlatformToken { get; set; }
        /// <summary>The claim response (generate-jitconfig), once the job is claimed.</summary>
        public JsonElement? ClaimData { get; set; }
        /// <summary>Set when the job was claimed but the devcontainer could not be spawned.</summary>
        public string? FailureMessage { get; set; }

        /// <summary>Drops the job's repository token from the credential server.</summary>
        public Action? ForgetCredentials { get; set; }

        public async ValueTask DisposeAsync()
        {
            ForgetCredentials?.Invoke();
            if (GitProxy is not null) await GitProxy.DisposeAsync();
            if (OtlpProxy is not null) await OtlpProxy.DisposeAsync();
            if (AgenticsProxy is not null) await AgenticsProxy.DisposeAsync();
        }
    }

    /// <summary>
    /// How the container reaches the Agentics server. localhost on the host is not localhost
    /// inside the container: host.docker.internal only resolves on Docker Desktop, so plain Linux
    /// Docker uses the bridge gateway IP; AGENTICS_CONTAINER_HOST overrides for custom subnets.
    /// </summary>
    private static (Uri ServerUri, string ContainerHostIp, string HostForContainer, string AgenticServerForContainer)
        ResolveContainerServer(AgenticsRunnerRegistration registration)
    {
        var serverUri = new Uri(registration.Server);
        var containerHostIp = Environment.GetEnvironmentVariable("AGENTICS_CONTAINER_HOST")
            ?? (OperatingSystem.IsLinux() ? "172.17.0.1" : "host.docker.internal");
        var hostForContainer = serverUri.Host is "localhost" or "127.0.0.1"
            ? containerHostIp
            : serverUri.Host;
        return (serverUri, containerHostIp, hostForContainer, $"{hostForContainer}:{serverUri.Port}");
    }

    /// <summary>
    /// A warm container was not spawned this run, so there is no devcontainer CLI answer for the
    /// user. The workspace's own owner is the same thing by another route: the spawner chowns the
    /// volume to the remote user, so whoever owns the checkout is who should be running in it.
    /// </summary>
    private async Task<string?> ResolveAgentUserAsync(string containerId, string workspaceFolder, string? agentUser)
    {
        if (!string.IsNullOrWhiteSpace(agentUser)) return agentUser;
        var owner = await _spawnerService.ExecInContainerAsync(containerId,
            $"stat -c %U {workspaceFolder} 2>/dev/null", timeoutSeconds: 10);
        var resolved = owner.Output?.Trim();
        return !string.IsNullOrWhiteSpace(resolved) && resolved != "UNKNOWN" ? resolved : agentUser;
    }

    private int _saidNoPlatformToken;

    /// <summary>
    /// A job that answers a chat keeps the runner's token: vibecast opens the chat channel from inside
    /// the job, and the platform takes only a runner's token there.
    /// </summary>
    private static bool UsesPlatformToken(RunnerJob job) => !job.IsChatSession;

    /// <summary>The job's token from a claim answer. Says once per runner start that there is none.</summary>
    internal string? ReadPlatformToken(JsonElement claim)
    {
        var token = PlatformJobToken.Read(claim);
        if (token is null && Interlocked.Exchange(ref _saidNoPlatformToken, 1) == 0)
            _console.MarkupLine("[yellow]This platform does not issue a token per job yet; jobs get the runner's own token, as before.[/]");
        return token;
    }

    /// <summary>
    /// The script an in-process job is started with. The runner's registration credentials can be in
    /// the environment that tmux passes on, and are no business of the job's.
    /// </summary>
    internal static string BuildInProcessLaunchScript(string command) =>
        "#!/bin/bash\n"
        + "rm -f -- \"$0\"\n"
        + "unset AGENTICS_REGISTRATION_TOKEN AGENTICS_RUNNER_TOKEN\n"
        + command + "\n";

    /// <summary>Writes a file that nobody but this user can read at any moment.</summary>
    internal static async Task WriteOwnerOnlyFileAsync(string path, string content, CancellationToken ct)
    {
        File.Delete(path);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var writer = new StreamWriter(path, options);
        await writer.WriteAsync(content.AsMemory(), ct);
    }

    /// <summary>
    /// The AGENTICS_* environment of a container job, as shell export lines: AGENTICS_SERVER and
    /// its deprecated alias AGENTIC_SERVER, AGENTICS_PROJECT, AGENTICS_JOB_ID, PKS_TOKEN (when a job
    /// token was minted), AGENTICS_TOKEN, AGENTICS_OWNER, AGENTICS_PROJECT_NAME and
    /// AGENTICS_BASE_URL. start.sh and the code_step script both write exactly these lines.
    ///
    /// AGENTICS_TOKEN is the token the platform issued for this job. Only a platform that issues
    /// none leaves the runner's own token here, as before.
    ///
    /// PKS_TOKEN is the bearer for this job's credential socket. The helper and askpass scripts
    /// read it first and fall back to a value baked in when they were generated -- and those
    /// scripts are written by <c>devcontainer up</c>, which a warm container skips. A reused
    /// container therefore carries the previous job's baked token (and after a runner restart one
    /// nobody can verify, since the signing key is per process); exporting it per job is what
    /// makes the current job's token the one that is sent.
    /// </summary>
    internal static IReadOnlyList<string> BuildJobAgenticsExportLines(
        AgenticsRunnerRegistration registration,
        string jobId,
        string? jobToken,
        string? platformToken,
        string agenticServerForContainer,
        string? operatorServerUrl,
        Uri serverUri)
    {
        var lines = new List<string>(BuildAgenticsServerExportLines(agenticServerForContainer, operatorServerUrl))
        {
            $"export AGENTICS_PROJECT={registration.Owner}/{registration.Project}",
            $"export AGENTICS_JOB_ID={jobId}",
        };
        if (jobToken is not null)
            lines.Add($"export PKS_TOKEN='{jobToken}'");
        lines.Add($"export AGENTICS_TOKEN={ShellSingleQuote(platformToken ?? registration.Token)}");
        lines.Add($"export AGENTICS_OWNER='{registration.Owner}'");
        lines.Add($"export AGENTICS_PROJECT_NAME='{registration.Project}'");
        var agenticsBaseUrl = $"{serverUri.Scheme}://{serverUri.Host}{(serverUri.IsDefaultPort ? "" : $":{serverUri.Port}")}";
        lines.Add($"export AGENTICS_BASE_URL='{agenticsBaseUrl}'");
        return lines;
    }
}

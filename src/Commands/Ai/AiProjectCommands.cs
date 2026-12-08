using System.ComponentModel;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Oidc;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Ai;

/// <summary>
/// <c>pks ai project create "&lt;name&gt;"</c>: project (spec §8.5), app (§8.6), stage registration
/// (§8.7) and a developer key (§8.8.1), idempotently.
/// </summary>
[Description("Create (or reuse) a project, register an app in it and get a developer key")]
public sealed class AiProjectCreateCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiProjectCreateCommand.Settings>(console, oidc, device)
{
    public sealed class Settings : AiSettings
    {
        [CommandArgument(0, "[NAME]")]
        [Description("Display name of the project, e.g. \"Home\"")]
        public string? Name { get; set; }

        [CommandOption("--id <ID>")]
        [Description("Project id (default: derived from the name)")]
        public string? Id { get; set; }

        [CommandOption("--tier <TIER>")]
        [Description("Tier to ask for (default: the platform's own default tier)")]
        public string? Tier { get; set; }

        [CommandOption("--boundary <GEO>")]
        [Description("Data boundary to request; repeat for several (default: the project's policy)")]
        public string[] Boundary { get; set; } = [];

        [CommandOption("--app <APP>")]
        [Description("App to register (default: codex)")]
        public string App { get; set; } = "codex";

        [CommandOption("--role <ROLE>")]
        [Description("Model role to request; repeat for several (default: chat, plus code when the platform knows it)")]
        public string[] Roles { get; set; } = [];

        [CommandOption("--stage <STAGE>")]
        [Description("Stage (default: dev)")]
        public string Stage { get; set; } = "dev";

        [CommandOption("--department <KEY>")]
        [Description("Department the project belongs to (platforms with a directory)")]
        public string? Department { get; set; }

        [CommandOption("--purpose <TEXT>")]
        [Description("One line on what the project is for")]
        public string? Purpose { get; set; }

        [CommandOption("--member <USERNAME>")]
        [Description("Add a member; repeat for several")]
        public string[] Members { get; set; } = [];
    }

    /// <summary><c>extensions["agentics.project"]</c> from the flags, or null when none was given.</summary>
    public static JsonObject? ProjectExtension(string? department, string? purpose, IReadOnlyCollection<string> members)
    {
        if (department is null && purpose is null && members.Count == 0) return null;
        var o = new JsonObject();
        if (department is not null) o["department"] = department;
        if (purpose is not null) o["purpose"] = purpose;
        if (members.Count > 0) o["members"] = new JsonArray(members.Distinct().Select(m => (JsonNode)m).ToArray());
        return new JsonObject { ["agentics.project"] = o };
    }

    protected override async Task<int> RunAsync(Settings settings)
    {
        var displayName = settings.Name?.Trim() ?? "";
        if (displayName.Length == 0) throw new AiCliException(AiExit.Usage, "Give the project a name. Usage: pks ai project create \"<name>\"");
        var id = settings.Id ?? AiSlug.FromDisplayName(displayName)
                 ?? throw new AiCliException(AiExit.Usage, $"Cannot make a project id from '{displayName}': choose an id with --id.");
        foreach (var (what, value) in new[] { ("project id", id), ("app id", settings.App), ("stage", settings.Stage) })
            if (!AiSlug.IsValidId(value))
                throw new AiCliException(AiExit.Usage, $"'{value}' is not a valid {what} (a-z, 0-9 and '-', at most 63).");
        var session = await OpenSessionAsync(settings);
        var raw = session.Discovery.Raw;

        // §11 SHOULD: check the stage against discovery before any write, so nothing is left behind.
        if (raw["controlPlane"]?["stages"] is JsonObject offered && !offered.ContainsKey(settings.Stage))
            throw new AiCliException(AiExit.Usage,
                $"Stage '{settings.Stage}' is not offered by {session.PlatformId}. Offered: {string.Join(", ", offered.Select(kv => kv.Key))}.");

        // Default roles: chat, and code only where the platform knows that role (§10 wellKnownRoles).
        var known = (raw["models"]?["wellKnownRoles"] as JsonArray)?.Select(n => n?.ToString()).ToHashSet();
        var roles = settings.Roles.Length > 0
            ? settings.Roles.Distinct().ToArray()
            : known is null || known.Contains("code") ? ["chat", "code"] : ["chat"];

        // §8.5. A 409 is reused when the caller is a member, so the command can be re-run. Where
        // projects are not self-service, or the platform says so with 403 scope_required, the
        // project must already exist and the caller joins it by registering an app.
        var selfService = raw["controlPlane"]?["selfServiceProjects"] is not JsonValue ss || !ss.TryGetValue<bool>(out var ssv) || ssv;
        var created = false;
        if (selfService)
        {
            var body = new JsonObject { ["id"] = id, ["displayName"] = displayName };
            if (settings.Tier is not null) body["tier"] = settings.Tier;
            if (ProjectExtension(settings.Department, settings.Purpose, settings.Members) is { } ext) body["extensions"] = ext;
            var create = await session.CallAsync(HttpMethod.Post, "/projects", body, accept: [403, 409]);
            created = create.Ok;
            if (create.Code == 403 && Str((create.Body as JsonObject)?["code"]) != "scope_required")
                throw new AiCliException(AiExit.Error, $"The platform refused to create '{id}': {Str((create.Body as JsonObject)?["detail"]) ?? "403"}");
        }
        if (!created)
        {
            var existing = await session.GetAsync($"/projects/{Uri.EscapeDataString(id)}", accept: [403, 404]);
            if (!existing.Ok)
                throw new AiCliException(AiExit.Error, existing.Code == 404 && !selfService
                    ? $"Project '{id}' does not exist, and this platform does not let developers create projects. Ask a platform admin."
                    : $"The project id '{id}' is taken by a project you are not a member of. Choose another with --id.");

            // Re-run with --member on an existing project: add them through the members extension.
            if (settings.Members.Length > 0 && session.Discovery.HasExtension("projects/{p}/members/{username}"))
                foreach (var m in settings.Members.Distinct())
                {
                    var r = await session.ExtensionAsync(HttpMethod.Put,
                        $"projects/{Uri.EscapeDataString(id)}/members/{Uri.EscapeDataString(m)}",
                        new JsonObject { ["membership"] = "member" }, accept: [403, 404, 409, 422]);
                    if (!r.Ok)
                        System.Console.Error.WriteLine($"Could not add {m} to {id}: {r.Code} {Str((r.Body as JsonObject)?["code"])}".TrimEnd());
                }
        }

        // §8.6
        var appPath = $"/projects/{Uri.EscapeDataString(id)}/apps/{Uri.EscapeDataString(settings.App)}";
        await session.CallAsync(HttpMethod.Put, appPath, new JsonObject
        {
            ["displayName"] = Title(settings.App),
            ["source"] = new JsonObject { ["component"] = settings.App },
        });

        // §8.7
        var grantResp = await session.CallAsync(HttpMethod.Put, AiSession.StagePath(id, settings.App, settings.Stage),
            RegistrationRequest(roles, displayName, settings.App, settings.Boundary));
        var grant = grantResp.Body as JsonObject
                    ?? throw new AiCliException(AiExit.Error, "The platform answered the registration without a grant.");

        var project = (await session.GetAsync($"/projects/{Uri.EscapeDataString(id)}")).Body as JsonObject ?? new JsonObject();
        var status = Str(grant["status"]);

        if (status != "active")
        {
            if (settings.Json)
                PrintJson(new JsonObject
                {
                    ["project"] = project.DeepClone(),
                    ["app"] = settings.App,
                    ["grant"] = grant.DeepClone(),
                    ["credential"] = null,
                    ["created"] = created,
                    ["repo"] = RepoJson(project),
                });
            else
                PrintSummary(project, id, displayName, settings, created, grant, null, false,
                    session.Discovery.HasExtension("projects/{p}/git"));

            var reasons = grant["reasons"] is JsonArray ra
                ? string.Join("; ", ra.OfType<JsonObject>().Select(r => $"{Str(r["code"])}: {Str(r["message"])}"))
                : "";
            throw new AiCliException(AiExit.GrantNotActive,
                $"{id}/{settings.App} ({settings.Stage}) is {status}" + (reasons.Length > 0 ? $": {reasons}" : "."),
                Str(grant["approvalUrl"]) is { } url ? $"Approval: {url}" : null);
        }

        var (cred, reused) = await session.EnsureKeyAsync(id, settings.App, settings.Stage, "pks ai project create");
        session.Cache.Update(session.PlatformId, doc =>
        {
            var defaults = doc["defaults"] as JsonObject ?? new JsonObject();
            doc["defaults"] = defaults;
            defaults["project"] = id;
        });

        if (settings.Json)
        {
            // The key itself never appears here; only `pks ai env --json` prints it.
            PrintJson(new JsonObject
            {
                ["project"] = project.DeepClone(),
                ["app"] = settings.App,
                ["grant"] = grant.DeepClone(),
                ["credential"] = new JsonObject
                {
                    ["id"] = Str(cred["credentialId"]),
                    ["masked"] = AiSession.Mask(Str(cred["key"])),
                    ["expiresAt"] = Str(cred["expiresAt"]),
                },
                ["created"] = created,
                ["repo"] = RepoJson(project),
            });
        }
        else
        {
            PrintSummary(project, id, displayName, settings, created, grant, cred, reused,
                session.Discovery.HasExtension("projects/{p}/git"));
        }

        return AiExit.Ok;
    }

    /// <summary>Top-level <c>"repo": {"remote"} | null</c> of <c>--json</c>.</summary>
    public static JsonObject? RepoJson(JsonObject project)
        => AiProjectAttributes.RepoRemote(project) is { } remote ? new JsonObject { ["remote"] = remote } : null;

    public static JsonObject RegistrationRequest(IEnumerable<string> roles, string projectName, string app,
        IReadOnlyCollection<string>? boundary = null)
    {
        var list = new JsonArray();
        foreach (var r in roles)
        {
            var role = new JsonObject { ["name"] = r, ["kind"] = "chat" };
            // Codex speaks only the Responses API; asking for it makes a mismatch a denial up front
            // instead of a failure on the first prompt.
            if (r == "code") role["protocols"] = new JsonArray("openai.responses");
            list.Add(role);
        }

        var request = new JsonObject
        {
            ["roles"] = list,
            ["recording"] = false,
            ["context"] = new JsonObject { ["projectName"] = projectName },
            ["source"] = new JsonObject { ["component"] = app },
            ["extensions"] = new JsonObject(),
        };
        // Omitted by default, so the project's own policy applies (§12.1); --boundary narrows it.
        if (boundary is { Count: > 0 })
            request["dataBoundary"] = new JsonArray(boundary.Distinct().Select(b => (JsonNode)b).ToArray());
        return request;
    }

    private static void PrintSummary(JsonObject project, string id, string displayName, Settings s, bool created,
        JsonObject grant, JsonObject? cred, bool reused, bool gitListed)
    {
        var tier = Str(project["tier"]) ?? s.Tier ?? "default";
        Row("Project", $"{id}  {Str(project["displayName"]) ?? displayName}  tier {tier}  ({(created ? "created" : "exists")})");
        Row("App", $"{s.App}  stage {s.Stage}  status {Str(grant["status"])}");
        PrintRoles(grant);
        if (Tpm(grant, project) is { } tpm) Row("Limit", $"{tpm}/min");
        if (Boundary(project) is { Length: > 0 } boundary) Row("Boundary", boundary);
        if (gitListed || AiProjectAttributes.Of(project) is not null)
            Row("Repo", AiProjectAttributes.RepoRemote(project) ?? "none");
        if (cred is not null)
        {
            var expires = AiSession.ParseTime(cred["expiresAt"]);
            Row("Key", $"{AiSession.Mask(Str(cred["key"]))}  expires {expires:yyyy-MM-dd HH:mm} UTC (cached)");
            Row("Next", $"pks ai codex config --project {id}");
        }
    }

    internal static void PrintRoles(JsonObject grant, string label = "Roles")
    {
        if (grant["roles"] is not JsonObject roles) return;
        var first = true;
        foreach (var (role, node) in roles)
        {
            var r = node as JsonObject;
            var geo = r?["geography"] is JsonArray g ? string.Join(',', g.Select(x => x?.ToString())) : "";
            Row(first ? label : "", $"{role} → {Str(r?["model"])}  {geo} {Str(r?["attestation"])}".TrimEnd());
            first = false;
        }
    }

    /// <summary>Tokens per minute: the grant's, else the project policy's.</summary>
    internal static string? Tpm(JsonObject? grant, JsonObject? project)
    {
        var n = (grant?["limits"] as JsonObject)?["tokensPerMinute"] ?? ((project?["policy"] as JsonObject)?["limits"] as JsonObject)?["tokensPerMinute"];
        return n is JsonValue ? AiUsage.Long(n).ToString("N0", System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    internal static string? Boundary(JsonObject? project)
        => (project?["policy"] as JsonObject)?["dataBoundary"] is JsonArray b ? string.Join(',', b.Select(x => x?.ToString())) : null;

    private static string Title(string app) => app.Length == 0 ? app : char.ToUpperInvariant(app[0]) + app[1..];
}

/// <summary><c>pks ai project list</c>: <c>GET /projects</c>, with membership and 30-day tokens.</summary>
[Description("List the projects you can see on the platform")]
public sealed class AiProjectListCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiSettings>(console, oidc, device)
{
    protected override async Task<int> RunAsync(AiSettings settings)
    {
        var session = await OpenSessionAsync(settings);
        var body = (await session.GetAsync("/projects")).Body as JsonObject ?? new JsonObject { ["projects"] = new JsonArray() };
        var projects = (body["projects"] as JsonArray ?? []).OfType<JsonObject>().ToList();

        // Membership comes from /me; tokens from usage grouped by project. Both are best effort.
        var membership = new Dictionary<string, string>(StringComparer.Ordinal);
        var me = await session.GetAsync("/me", accept: [403, 404]);
        foreach (var p in ((me.Body as JsonObject)?["projects"] as JsonArray ?? []).OfType<JsonObject>())
            if (Str(p["id"]) is { } pid && Str(p["membership"]) is { } ms) membership[pid] = ms;
        var tokens = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            var usage = await AiUsage.FetchAsync(session, new AiUsage.Query(null, ["project"], 30, null, null));
            foreach (var r in (usage["rows"] as JsonArray ?? []).OfType<JsonObject>())
                if (Str(r["project"]) is { } pid) tokens[pid] = tokens.GetValueOrDefault(pid) + AiUsage.TotalTokens(r);
        }
        catch (AiCliException)
        {
        }

        foreach (var p in projects)
        {
            var pid = Str(p["id"]) ?? "";
            p["membership"] = membership.TryGetValue(pid, out var m) ? m : p["membership"]?.DeepClone();
            p["tokens30d"] = tokens.GetValueOrDefault(pid);
        }

        if (settings.Json)
        {
            PrintJson(body);
            return AiExit.Ok;
        }

        foreach (var line in HumanLines(projects)) Line(line);
        return AiExit.Ok;
    }

    public static IEnumerable<string> HumanLines(IReadOnlyList<JsonObject> projects)
    {
        if (projects.Count == 0)
        {
            yield return "No projects yet. Create one: pks ai project create \"<name>\"";
            yield break;
        }
        var ext = projects.Any(p => AiProjectAttributes.Of(p) is not null);
        var headers = new List<string> { "id", "displayName", "tier", "membership", "tokens(30d)" };
        if (ext) headers.AddRange(["department", "status"]);
        var rows = projects.Select(p =>
        {
            var row = new List<string>
            {
                Str(p["id"]) ?? "", Str(p["displayName"]) ?? "", Str(p["tier"]) ?? "", Str(p["membership"]) ?? "—",
                AiUsage.Long(p["tokens30d"]).ToString("N0", System.Globalization.CultureInfo.InvariantCulture),
            };
            if (ext)
            {
                var a = AiProjectAttributes.Of(p);
                row.Add(Str(a?["department"]) ?? "—");
                row.Add(Str(a?["status"]) ?? "—");
            }
            return row.ToArray();
        });
        foreach (var l in TableLines(headers, rows, new HashSet<int> { 4 })) yield return l;
    }
}

/// <summary><c>pks ai project show &lt;id&gt;</c>: project, attributes, pipeline, grants per app at <c>dev</c>, usage.</summary>
[Description("Show a project: policy, repo, pipeline, grants and usage")]
public sealed class AiProjectShowCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiProjectShowCommand.Settings>(console, oidc, device)
{
    public sealed class Settings : AiSettings
    {
        [CommandArgument(0, "[ID]")]
        [Description("Project id (default: the project you created last)")]
        public string? Id { get; set; }

        [CommandOption("--stage <STAGE>")]
        [Description("Stage whose grants to show (default: dev)")]
        public string Stage { get; set; } = "dev";
    }

    protected override async Task<int> RunAsync(Settings settings)
    {
        var session = await OpenSessionAsync(settings);
        var id = settings.Id ?? Str(session.Cache.Read(session.PlatformId)?["defaults"]?["project"])
                 ?? throw new AiCliException(AiExit.Usage, "Which project? Usage: pks ai project show <id>");
        var pid = Uri.EscapeDataString(id);

        var project = (await session.GetAsync($"/projects/{pid}")).Body as JsonObject ?? new JsonObject();

        var grants = new JsonObject();
        foreach (var app in (project["apps"] as JsonArray ?? []).Select(a => a is JsonObject o ? Str(o["id"]) : Str(a)).OfType<string>())
        {
            var g = await session.GetAsync(AiSession.StagePath(id, app, settings.Stage), accept: [404]);
            if (g.Ok && g.Body is JsonObject go) grants[app] = go.DeepClone();
        }

        var usage = (await session.GetAsync($"/usage?project={pid}&groupBy=app,platformModel", accept: [400, 403, 404, 422])).Body as JsonObject;

        JsonObject? pipeline = null;
        if (session.Discovery.HasExtension("projects/{p}/pipeline"))
        {
            try
            {
                var r = await session.ExtensionAsync(HttpMethod.Get, $"projects/{pid}/pipeline", accept: [403, 404, 500, 502, 503]);
                pipeline = r.Ok ? r.Body as JsonObject : null;
            }
            catch (AiCliException)
            {
            }
        }

        if (settings.Json)
        {
            PrintJson(new JsonObject
            {
                ["project"] = project.DeepClone(),
                ["grants"] = grants,
                ["usage"] = usage?.DeepClone(),
                ["repo"] = AiProjectCreateCommand.RepoJson(project),
                ["pipeline"] = pipeline?.DeepClone(),
            });
            return AiExit.Ok;
        }

        // Department key → name, when the platform has a directory.
        string? departmentName = null;
        var attrs = AiProjectAttributes.Of(project);
        if (Str(attrs?["department"]) is { } deptKey)
        {
            departmentName = deptKey;
            if (session.Discovery.HasExtension("directory"))
            {
                try
                {
                    var d = await session.ExtensionAsync(HttpMethod.Get, "directory", accept: [403, 404]);
                    var match = ((d.Body as JsonObject)?["departments"] as JsonArray ?? []).OfType<JsonObject>()
                        .FirstOrDefault(x => Str(x["key"]) == deptKey);
                    if (Str(match?["name"]) is { } n) departmentName = n;
                }
                catch (AiCliException)
                {
                }
            }
        }

        Row("Project", $"{Str(project["id"])}  {Str(project["displayName"])}  tier {Str(project["tier"])}");
        foreach (var line in AttributeLines(project, departmentName, session.Discovery.HasExtension("projects/{p}/git"))) Line(line);
        if (project["policy"] is JsonObject policy)
        {
            var limits = policy["limits"] as JsonObject;
            var boundary = policy["dataBoundary"] is JsonArray b ? string.Join(',', b.Select(x => x?.ToString())) : "";
            Row("Policy", $"boundary {boundary}  floor {Str(policy["attestationFloor"])}  " +
                          $"limits {limits?["tokensPerMinute"]}/min {limits?["tokensPerMonth"]}/month");
        }
        if (project["members"] is JsonArray members)
            Row("Members", string.Join(", ", members.OfType<JsonObject>().Select(m => $"{Str(m["username"])} ({Str(m["membership"])})")));
        if (pipeline is not null)
            foreach (var line in PipelineLines(pipeline)) Line(line);

        foreach (var (app, node) in grants)
        {
            var g = (JsonObject)node!;
            Line();
            Row("App", $"{app}  stage {settings.Stage}  status {Str(g["status"])}" + (g["suspended"]?.GetValue<bool>() == true ? "  SUSPENDED" : ""));
            AiProjectCreateCommand.PrintRoles(g);
        }

        Line();
        var rows = (usage?["rows"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (rows.Count == 0)
        {
            Line("No usage yet.");
            return AiExit.Ok;
        }

        Line("Usage");
        foreach (var l in TableLines(["app", "platformModel", "requests", "inputTokens", "outputTokens"],
                     rows.Select(r => new[]
                     {
                         Str(r["app"]) ?? "—", Str(r["platformModel"]) ?? "—",
                         r["requests"]?.ToString() ?? "0", r["inputTokens"]?.ToString() ?? "0", r["outputTokens"]?.ToString() ?? "0",
                     }), new HashSet<int> { 2, 3, 4 }))
            Line(l);
        return AiExit.Ok;
    }

    /// <summary>Purpose, Department, Status · risk · human approval, Owner, Limit, Repo (P§11).</summary>
    public static IEnumerable<string> AttributeLines(JsonObject project, string? departmentName, bool gitListed)
    {
        var a = AiProjectAttributes.Of(project);
        if (Str(a?["purpose"]) is { } purpose) yield return RowText("Purpose", purpose);
        if ((departmentName ?? Str(a?["department"])) is { } dept) yield return RowText("Department", dept);
        var status = new List<string>();
        if (Str(a?["status"]) is { } st) status.Add(st);
        if (Str(a?["riskLevel"]) is { } risk) status.Add($"risk {risk}");
        if (a?["humanApproval"] is JsonValue ha && ha.TryGetValue<bool>(out var hav)) status.Add($"human approval {(hav ? "yes" : "no")}");
        if (status.Count > 0) yield return RowText("Status", string.Join(" · ", status));
        if (Str(a?["owner"]) is { } owner) yield return RowText("Owner", owner);
        if (AiProjectCreateCommand.Tpm(null, project) is { } tpm) yield return RowText("Limit", $"{tpm}/min");
        if (gitListed || a is not null) yield return RowText("Repo", AiProjectAttributes.RepoRemote(project) ?? "none");
    }

    /// <summary>The <c>Pipeline</c> block: DEMO, PROD and the newest five commits (P§4.3).</summary>
    public static IEnumerable<string> PipelineLines(JsonObject pipeline)
    {
        var envs = pipeline["environments"] as JsonObject;
        var demo = envs?["demo"] as JsonObject;
        var prod = envs?["prod"] as JsonObject;
        var pending = AiUsage.Long(pipeline["pendingChanges"]);
        const string pad = "         ";

        var demoState = Str(demo?["state"]) ?? "none";
        var demoLine = demoState == "none" || Str(demo?["commit"]) is null
            ? "DEMO  none"
            : $"DEMO  {demoState} {Short(Str(demo?["commit"]))}" + (Str(demo?["url"]) is { } du ? $"  {du}" : "");
        yield return RowText("Pipeline", demoLine);

        string prodLine;
        if (Str(prod?["commit"]) is { } pc)
        {
            prodLine = $"PROD  {Short(pc)}";
            if (Str(prod?["approvedBy"]) is { } by) prodLine += $" approved by {by}";
            if (AiSession.ParseTime(prod?["approvedOn"]) is { } on) prodLine += $" {on:yyyy-MM-dd HH:mm} UTC";
            if (pending > 0) prodLine += $"  ({pending} pending)";
        }
        else
        {
            prodLine = pending > 0 ? $"PROD  awaiting approval ({pending} pending)" : "PROD  none";
        }
        yield return pad + prodLine;

        foreach (var c in (pipeline["commits"] as JsonArray ?? []).OfType<JsonObject>().Take(5))
        {
            var when = AiSession.ParseTime(c["whenUtc"]) is { } w ? $"{w:yyyy-MM-dd HH:mm}  " : "";
            var msg = (Str(c["message"]) ?? "").Split('\n')[0];
            yield return pad + $"{Str(c["shortSha"]) ?? Short(Str(c["sha"]))}  {when}{Str(c["author"])}  {msg}".TrimEnd();
        }
    }

    private static string Short(string? sha) => sha is null ? "" : sha.Length > 7 ? sha[..7] : sha;
}

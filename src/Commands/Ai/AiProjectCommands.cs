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
                });
            else
                PrintSummary(project, id, displayName, settings, created, grant, null, false);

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
            });
        }
        else
        {
            PrintSummary(project, id, displayName, settings, created, grant, cred, reused);
        }

        return AiExit.Ok;
    }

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
        JsonObject grant, JsonObject? cred, bool reused)
    {
        var tier = Str(project["tier"]) ?? s.Tier ?? "default";
        Row("Project", $"{id}  {Str(project["displayName"]) ?? displayName}  tier {tier}  ({(created ? "created" : "exists")})");
        Row("App", $"{s.App}  stage {s.Stage}  status {Str(grant["status"])}");
        PrintRoles(grant);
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

    private static string Title(string app) => app.Length == 0 ? app : char.ToUpperInvariant(app[0]) + app[1..];
}

/// <summary><c>pks ai project list</c>: <c>GET /projects</c>.</summary>
[Description("List the projects you can see on the platform")]
public sealed class AiProjectListCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiSettings>(console, oidc, device)
{
    protected override async Task<int> RunAsync(AiSettings settings)
    {
        var session = await OpenSessionAsync(settings);
        var body = (await session.GetAsync("/projects")).Body as JsonObject ?? new JsonObject { ["projects"] = new JsonArray() };
        if (settings.Json)
        {
            PrintJson(body);
            return AiExit.Ok;
        }

        var table = new Table().Border(TableBorder.Simple);
        table.AddColumn("id");
        table.AddColumn("displayName");
        table.AddColumn("tier");
        foreach (var p in (body["projects"] as JsonArray ?? []).OfType<JsonObject>())
            table.AddRow(Markup.Escape(Str(p["id"]) ?? ""), Markup.Escape(Str(p["displayName"]) ?? ""), Markup.Escape(Str(p["tier"]) ?? ""));
        Console.Write(table);
        return AiExit.Ok;
    }
}

/// <summary><c>pks ai project show &lt;id&gt;</c>: project, grants per app at <c>dev</c>, usage.</summary>
[Description("Show a project: policy, grants and usage")]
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

        if (settings.Json)
        {
            PrintJson(new JsonObject { ["project"] = project.DeepClone(), ["grants"] = grants, ["usage"] = usage?.DeepClone() });
            return AiExit.Ok;
        }

        Row("Project", $"{Str(project["id"])}  {Str(project["displayName"])}  tier {Str(project["tier"])}");
        if (project["policy"] is JsonObject policy)
        {
            var limits = policy["limits"] as JsonObject;
            var boundary = policy["dataBoundary"] is JsonArray b ? string.Join(',', b.Select(x => x?.ToString())) : "";
            Row("Policy", $"boundary {boundary}  floor {Str(policy["attestationFloor"])}  " +
                          $"limits {limits?["tokensPerMinute"]}/min {limits?["tokensPerMonth"]}/month");
        }
        if (project["members"] is JsonArray members)
            Row("Members", string.Join(", ", members.OfType<JsonObject>().Select(m => $"{Str(m["username"])} ({Str(m["membership"])})")));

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

        var table = new Table().Border(TableBorder.Simple).Title("Usage");
        foreach (var c in new[] { "app", "platformModel", "requests", "inputTokens", "outputTokens" }) table.AddColumn(c);
        foreach (var r in rows)
            table.AddRow(Markup.Escape(Str(r["app"]) ?? "—"), Markup.Escape(Str(r["platformModel"]) ?? "—"),
                r["requests"]?.ToString() ?? "0", r["inputTokens"]?.ToString() ?? "0", r["outputTokens"]?.ToString() ?? "0");
        Console.Write(table);
        return AiExit.Ok;
    }
}

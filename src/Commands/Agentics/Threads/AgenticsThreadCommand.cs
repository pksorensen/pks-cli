using System.ComponentModel;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Agentics;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Agentics.Threads;

/// <summary>
/// <c>pks agentics thread</c>: the Threads page of a project from a terminal, as the person who is
/// signed in with <c>pks agentics init</c>. A runner's token is never used, because it is not a person.
/// Answers are printed as JSON.
/// </summary>
public class AgenticsThreadCommand(IAgenticsAuthService auth, IAnsiConsole console, HttpClient? http = null)
    : AsyncCommand<AgenticsThreadCommand.Settings>
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public class Settings : AgenticsSettings
    {
        [CommandArgument(0, "<ACTION>")]
        [Description("list, start, show, send, answer, stop, retry or archive")]
        public string Action { get; set; } = "";

        [CommandArgument(1, "<PROJECT>")]
        [Description("owner/project")]
        public string Project { get; set; } = "";

        [CommandArgument(2, "[THREAD_OR_TEXT]")]
        [Description("For start: the first message. Otherwise the id of the thread")]
        public string? First { get; set; }

        [CommandArgument(3, "[TEXT]")]
        [Description("For send: the message. For answer: what you choose, several choices as \"A, B\", and one line for each question")]
        public string? Second { get; set; }

        [CommandOption("--agent <AGENT>")]
        [Description("claude or codex")]
        [DefaultValue("claude")]
        public string Agent { get; set; } = "claude";

        [CommandOption("--model <MODEL>")]
        public string? Model { get; set; }

        [CommandOption("--effort <EFFORT>")]
        public string? Effort { get; set; }

        [CommandOption("--machine <NAME>")]
        [Description("Name or id of the runner. Not needed when the project has one that is online")]
        public string? Machine { get; set; }

        [CommandOption("--server <URL>")]
        [DefaultValue("https://agentics.dk")]
        public string Server { get; set; } = "https://agentics.dk";
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        try
        {
            console.Profile.Out.Writer.WriteLine((await RunAsync(settings)).ToJsonString(Indented));
            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException)
        {
            console.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
            return 1;
        }
    }

    internal async Task<JsonNode> RunAsync(Settings s)
    {
        if (s.Project.Split('/') is not [{ Length: > 0 } owner, { Length: > 0 } project])
            throw new InvalidOperationException("The project must be written as owner/project.");
        var server = s.Server.TrimEnd('/');
        var root = $"{server}/api/owners/{Uri.EscapeDataString(owner)}/projects/{Uri.EscapeDataString(project)}/threads";
        var token = await auth.GetUserTokenAsync(server, null)
                    ?? throw new InvalidOperationException("Not signed in. Run `pks agentics init` first.");

        string Id() => Uri.EscapeDataString(s.First ?? throw new InvalidOperationException($"{s.Action} needs the id of a thread."));

        switch (s.Action)
        {
            case "list": return await CallAsync(HttpMethod.Get, root, token);
            case "show": return await CallAsync(HttpMethod.Get, $"{root}/{Id()}", token);
            case "stop" or "retry" or "archive": return await CallAsync(HttpMethod.Post, $"{root}/{Id()}/{s.Action}", token, new JsonObject());
            case "send":
                return await CallAsync(HttpMethod.Post, $"{root}/{Id()}/messages", token, new JsonObject
                {
                    ["id"] = Guid.NewGuid().ToString(),
                    ["text"] = s.Second ?? throw new InvalidOperationException("send needs a message."),
                });
            case "answer":
                var text = s.Second ?? throw new InvalidOperationException("answer needs the answer.");
                var ask = (await CallAsync(HttpMethod.Get, $"{root}/{Id()}", token))["ask"] as JsonObject
                          ?? throw new InvalidOperationException("The agent has no open question.");
                return await CallAsync(HttpMethod.Post, $"{root}/{Id()}/answer", token, new JsonObject
                {
                    ["toolUseId"] = (string?)ask["toolUseId"],
                    ["answer"] = ComposeAnswer(ask["questions"] as JsonArray ?? [], text),
                });
            case "start":
                var machines = (await CallAsync(HttpMethod.Get, $"{root}/hosts", token))["machines"]?.AsArray() ?? [];
                return await CallAsync(HttpMethod.Post, root, token, new JsonObject
                {
                    ["id"] = Guid.NewGuid().ToString(),
                    ["text"] = s.First ?? throw new InvalidOperationException("start needs the first message."),
                    ["runnerId"] = ChooseMachine(machines, s.Machine),
                    ["agent"] = s.Agent,
                    ["model"] = s.Model ?? "",
                    ["effort"] = s.Effort ?? "",
                });
            default:
                throw new InvalidOperationException($"Unknown action '{s.Action}'. Use list, start, show, send, answer, stop, retry or archive.");
        }
    }

    /// <summary>The text the Threads page sends: with more than one question, each of them on the line above its answer.</summary>
    internal static string ComposeAnswer(JsonArray questions, string text)
    {
        if (questions.Count <= 1) return text.Trim();
        var answers = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (answers.Length != questions.Count)
            throw new InvalidOperationException($"The agent asks {questions.Count} questions. Write one line for each, in this order:\n{string.Join("\n", questions.Select(q => (string?)q?["question"]))}");

        return string.Join("\n\n", questions.Zip(answers, (q, a) => $"{(string?)q?["question"]}\n{a}"));
    }

    internal static string ChooseMachine(JsonArray machines, string? wanted)
    {
        var all = machines.OfType<JsonObject>().Select(m => (Id: (string)m["runnerId"]!, Name: (string)m["name"]!, Online: (bool)m["online"]!)).ToList();
        var fits = all.Where(m => wanted is null ? m.Online : m.Id == wanted || string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (fits.Count == 1) return fits[0].Id;
        var known = all.Count == 0 ? "none" : string.Join(", ", all.Select(m => $"{m.Name} ({m.Id}{(m.Online ? "" : ", offline")})"));

        throw new InvalidOperationException($"{(fits.Count == 0 ? "No machine fits" : "More than one machine fits, choose with --machine")}. The project's machines that can run threads: {known}.");
    }

    private async Task<JsonNode> CallAsync(HttpMethod method, string url, string token, JsonObject? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var own = http is null ? new HttpClient() : null;
        using var response = await (http ?? own!).SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"The server answered {(int)response.StatusCode}: {text}");

        return JsonNode.Parse(text) ?? new JsonObject();
    }
}

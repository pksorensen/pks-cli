using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PKS.Infrastructure.Services.Agentics;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Agentics;

/// <summary>
/// Lists the signed-in user's own projects, one <c>owner/project&lt;TAB&gt;name</c> per line.
/// Plain lines on purpose: the AgenticsRunner WSL distro reads them to let the user pick a
/// project instead of typing its address. Projects shared by somebody else are not listed,
/// because agentics.dk has no list of them yet.
/// </summary>
[Description("List your projects on agentics.dk")]
public class AgenticsProjectsCommand : AsyncCommand<AgenticsProjectsCommand.Settings>
{
    /// <summary>Nobody is signed in, or agentics.dk refused the login.</summary>
    public const int NotSignedIn = 2;

    private readonly IAgenticsAuthService _auth;
    private readonly HttpMessageHandler? _handler;
    private readonly TextWriter _out;
    private readonly TextWriter _error;

    public AgenticsProjectsCommand(IAgenticsAuthService auth) : this(auth, null, Console.Out, Console.Error) { }

    internal AgenticsProjectsCommand(IAgenticsAuthService auth, HttpMessageHandler? handler, TextWriter output, TextWriter error)
    {
        _auth = auth;
        _handler = handler;
        _out = output;
        _error = error;
    }

    public class Settings : AgenticsSettings
    {
        [CommandOption("--server <SERVER>")]
        [Description("Agentics server (falls back to AGENTIC_SERVER env, then agentics.dk)")]
        public string? Server { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var server = RunnerRegistrar.NormalizeServer(settings.Server);
        var token = await _auth.GetUserTokenAsync(server, null);
        if (token is null)
        {
            _error.WriteLine("Not signed in. Run `pks agentics init`.");

            return NotSignedIn;
        }

        try
        {
            using var http = _handler is null ? new HttpClient() : new HttpClient(_handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromSeconds(30);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{server}/api/me/projects");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _error.WriteLine("agentics.dk refused the login. Run `pks agentics init`.");

                return NotSignedIn;
            }
            response.EnsureSuccessStatusCode();

            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            foreach (var project in body.RootElement.EnumerateArray())
            {
                var id = project.GetProperty("id").GetString();
                var name = project.TryGetProperty("name", out var value) ? value.GetString() : null;
                // The name is free text: a line break or an escape code must not reach the terminal.
                var clean = string.Concat((name ?? id ?? "").Where(c => !char.IsControl(c)));
                _out.WriteLine($"{project.GetProperty("owner").GetString()}/{id}\t{clean}");
            }

            return 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or InvalidOperationException or KeyNotFoundException)
        {
            _error.WriteLine($"Could not list projects: {ex.Message}");

            return 1;
        }
    }
}

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// One attempt to make a GitHub App from a filled-in form. GitHub only takes the form as a POST from a
/// browser, so there is a small page with a button. GitHub then sends the browser back to localhost
/// with a code. With the browser on another machine that page does not open, but its address is right,
/// and <see cref="TryRead"/> takes it.
/// </summary>
public sealed partial class GitHubAppCreation : IDisposable
{
    private readonly HttpListener? _listener;
    private readonly string _state = Random(32);
    private readonly string _path;
    private readonly TaskCompletionSource<string> _code = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _form;

    /// <summary>The page with the button, for a browser on this machine. Null when no port could be opened.</summary>
    public string? LocalAddress { get; }

    /// <summary>The same page inside an address, for a browser anywhere.</summary>
    public string PortableAddress => "data:text/html;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(_form));

    /// <summary>The code, when GitHub sends the browser to this machine.</summary>
    public Task<string> Code => _code.Task;

    public GitHubAppCreation(string account, bool organization)
    {
        _path = Random(12);
        var port = 0;
        for (var attempt = 0; attempt < 10 && _listener is null; attempt++)
        {
            port = RandomNumberGenerator.GetInt32(20000, 60000);
            _listener = Listen(port);
        }
        var root = $"http://localhost:{port}/{_path}/";
        LocalAddress = _listener is null ? null : root;
        _form = Form(account, organization, root + "callback");
        if (_listener is not null) _ = Task.Run(AnswerAsync);
    }

    private HttpListener? Listen(int port)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/{_path}/");
        listener.Prefixes.Add($"http://127.0.0.1:{port}/{_path}/");
        try
        {
            listener.Start();
            return listener;
        }
        catch (HttpListenerException)
        {
            listener.Close();
            return null;
        }
    }

    /// <summary>Contents and pull requests of the repositories the App is given. No webhook, and nobody else can install it.</summary>
    internal static string Manifest(string account, string redirect)
    {
        // GitHub takes 34 characters, and no name twice in the world.
        var name = $"pks-{account[..Math.Min(account.Length, 25)].Trim('-', '_')}-{RandomNumberGenerator.GetHexString(4, lowercase: true)}";
        return JsonSerializer.Serialize(new
        {
            name,
            url = "https://agentics.dk",
            redirect_url = redirect,
            @public = false,
            default_events = Array.Empty<string>(),
            default_permissions = new { contents = "write", pull_requests = "write", metadata = "read" },
        });
    }

    private const string Style = "<style>body{font:16px system-ui;background:#0b0b0c;color:#ededef;text-align:center;padding:15vh 20px}button{font:inherit;padding:10px 18px;border:0;border-radius:6px;background:#f87f2e;color:#0b0b0c;cursor:pointer}</style>";

    private string Form(string account, bool organization, string redirect)
    {
        var target = $"https://github.com/{(organization ? $"organizations/{account}/" : "")}settings/apps/new?state={_state}";
        var owner = WebUtility.HtmlEncode(account);
        return "<!doctype html><meta charset=utf-8><meta name=referrer content=no-referrer><title>pks</title>" + Style
            + $"<p>Make a private GitHub App on <b>{owner}</b>. It may read and write code and pull requests in the repositories you give it."
            + $"<form method=post action=\"{WebUtility.HtmlEncode(target)}\"><input type=hidden name=manifest value=\"{WebUtility.HtmlEncode(Manifest(account, redirect))}\"><button>Continue to GitHub</button></form>";
    }

    private async Task AnswerAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener!.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            var path = context.Request.Url?.AbsolutePath ?? "";
            string? code = null;
            var (status, html) = path == $"/{_path}/" ? (200, _form)
                : path != $"/{_path}/callback" ? (404, Page("There is nothing here."))
                : (code = CodeFrom(context.Request.Url!.Query)) is null ? (400, Page("This does not belong to the setup in your terminal."))
                : (200, Page("The App is made. Go back to the terminal for the last step."));
            try
            {
                context.Response.StatusCode = status;
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.Headers["Cache-Control"] = "no-store";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers["Content-Security-Policy"] =
                    "default-src 'none'; style-src 'unsafe-inline'; form-action https://github.com; base-uri 'none'; frame-ancestors 'none'";
                context.Response.Close(Encoding.UTF8.GetBytes(html), willBlock: true);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException) { /* the browser left */ }
            // After the answer, because whoever waits for the code closes this.
            if (code is not null) _code.TrySetResult(code);
        }
    }

    private static string Page(string text) => $"<!doctype html><meta charset=utf-8><title>pks</title>{Style}<p>{text}";

    /// <summary>Reads the address the browser ended at.</summary>
    /// <param name="problem">What was wrong with it. Never holds any of it.</param>
    public string? TryRead(string pasted, out string? problem)
    {
        problem = null;
        if (!Uri.TryCreate(pasted.Trim().Trim('"', '\'', '<', '>'), UriKind.Absolute, out var address)
            || !address.AbsolutePath.EndsWith("/callback", StringComparison.Ordinal))
        {
            problem = "That is not the address. It starts with http://localhost and has code= in it. Copy all of it.";
            return null;
        }
        if (CodeFrom(address.Query) is { } code) return code;
        problem = "That address is not from this setup, or a part of it is missing. Use the page that came after the button above.";
        return null;
    }

    private string? CodeFrom(string query)
    {
        var fields = HttpUtility.ParseQueryString(query);
        var (state, code) = (fields["state"] ?? "", fields["code"] ?? "");
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(_state)) && CodeShape().IsMatch(code)
            ? code : null;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{8,200}\z")]
    private static partial Regex CodeShape();

    private static string Random(int bytes) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _listener?.Close();
}

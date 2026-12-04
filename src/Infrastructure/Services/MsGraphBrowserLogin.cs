using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web;

namespace PKS.Infrastructure.Services;

/// <summary>
/// PKCE (RFC 7636) for the browser sign-in. A public client has no secret, so the
/// verifier is what proves that whoever redeems the code is whoever asked for it.
/// </summary>
public static class MsGraphPkce
{
    public static string CreateVerifier() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string ChallengeFor(string verifier) =>
        Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static string CreateState() => Base64Url(RandomNumberGenerator.GetBytes(16));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// What Entra sent back to the redirect URI: a code, or an error. Parsed from the full
/// redirect URL or just its query, because the fallback path is a person pasting the
/// address bar of a "this site can't be reached" page.
/// </summary>
public sealed record MsGraphAuthorizationCallback(string? Code, string? State, string? Error, string? ErrorDescription)
{
    public static MsGraphAuthorizationCallback? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        var q = text.IndexOf('?');
        var query = q >= 0 ? text[(q + 1)..] : text;
        var hash = query.IndexOf('#');
        if (hash >= 0) query = query[..hash];

        var values = HttpUtility.ParseQueryString(query);
        var code = values["code"];
        var error = values["error"];
        if (string.IsNullOrEmpty(code) && string.IsNullOrEmpty(error)) return null;

        return new MsGraphAuthorizationCallback(
            string.IsNullOrEmpty(code) ? null : code,
            values["state"],
            string.IsNullOrEmpty(error) ? null : error,
            values["error_description"]);
    }
}

/// <summary>
/// Listens on http://localhost:{port}/ for the one redirect that carries the code. Entra
/// accepts any port on an http://localhost redirect registered under "Mobile and desktop
/// applications", so the port is picked free at runtime.
/// </summary>
public sealed class MsGraphLoopbackListener : IDisposable
{
    private readonly HttpListener _listener = new();

    public int Port { get; }
    public string RedirectUri => $"http://localhost:{Port}";

    public MsGraphLoopbackListener(int port = 0)
    {
        Port = port > 0 ? port : FreePort();
        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
    }

    /// <summary>Waits for the first request that carries a code or an error.</summary>
    public async Task<MsGraphAuthorizationCallback> WaitAsync(CancellationToken ct)
    {
        using var reg = ct.Register(() => { try { _listener.Stop(); } catch { } });
        while (true)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }

            var cb = MsGraphAuthorizationCallback.Parse(ctx.Request.Url?.Query);
            var html = cb is null
                ? "<p>Waiting for sign-in…</p>"
                : cb.Error is null
                    ? "<h2>Signed in.</h2><p>You can close this tab and return to the terminal.</p>"
                    : $"<h2>Sign-in failed</h2><p>{WebUtility.HtmlEncode(cb.Error)}: {WebUtility.HtmlEncode(cb.ErrorDescription ?? "")}</p>";
            var bytes = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>pks</title><body style=\"font-family:sans-serif\">{html}</body>");
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, ct);
            ctx.Response.Close();

            if (cb is not null) return cb;
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public void Dispose()
    {
        try { _listener.Close(); } catch { }
    }
}

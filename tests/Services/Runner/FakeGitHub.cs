using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Security;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>The part of GitHub that a machine's App needs. Tokens are named after the repository they are for.</summary>
internal sealed class FakeGitHub : HttpMessageHandler
{
    public const string Code = "manifest-code-0123456789";
    private static readonly string Pem = NewPem();

    private static string NewPem()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportRSAPrivateKeyPem();
    }

    public static string KeyBody => Pem.Split('\n')[1];

    public HashSet<string> Installed { get; } = [];
    public HashSet<string> Organizations { get; } = [];
    public List<(string Path, string? Issuer, string Body)> Requests { get; } = [];
    public int RequestCount { get { lock (Requests) return Requests.Count; } }
    public string? LastIssuer { get { lock (Requests) return Requests[^1].Issuer; } }
    public HttpStatusCode? Refuse { get; set; }
    public bool Down { get; set; }

    /// <summary>The account the next App is made on.</summary>
    public string Owner { get; set; } = "acme";
    public int NextAppId { get; set; } = 100;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("no network");
        var path = request.RequestUri!.AbsolutePath;
        var issuer = request.Headers.Authorization?.Parameter?.Split('.') is [_, var claims, _]
            ? JsonDocument.Parse(Convert.FromBase64String(claims.Replace('-', '+').Replace('_', '/').PadRight((claims.Length + 3) / 4 * 4, '='))).RootElement.GetProperty("iss").GetString()
            : null;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (Requests) Requests.Add((path, issuer, body));

        var parts = path.Trim('/').Split('/');
        return parts switch
        {
            ["users", var name] => Json(new { type = Organizations.Contains(name) ? "Organization" : "User" }),
            ["app-manifests", Code, "conversions"] => Json(new
            {
                id = NextAppId,
                slug = $"pks-app-{NextAppId}",
                pem = Pem,
                client_secret = "client-secret",
                webhook_secret = "webhook-secret",
                owner = new { login = Owner, type = Organizations.Contains(Owner) ? "Organization" : "User" },
            }, HttpStatusCode.Created),
            _ when issuer is not null && Refuse is { } refuse => Json(new { message = "no" }, refuse),
            ["repos", var owner, var repo, "installation"] when issuer is not null && Installed.Contains($"{owner}/{repo}") => Json(new { id = 7 }),
            ["app", "installations", "7", "access_tokens"] when issuer is not null => Json(new
            {
                token = $"ghs_{Owner}-{JsonDocument.Parse(body).RootElement.GetProperty("repositories")[0].GetString()}",
                expires_at = DateTimeOffset.UtcNow.AddHours(1),
            }, HttpStatusCode.Created),
            _ => Json(new { message = "Not Found" }, HttpStatusCode.NotFound),
        };
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    public MachineGitHubApps Apps(string folder)
    {
        var store = new SecretStore(folder);
        return new MachineGitHubApps(store, store, this);
    }

    public async Task<MachineGitHubApps> WithAppAsync(string account, string folder)
    {
        Owner = account;
        var apps = Apps(folder);
        await apps.CreateAsync(account, Code);
        return apps;
    }
}

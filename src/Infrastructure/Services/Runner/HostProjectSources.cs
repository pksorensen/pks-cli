using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using PKS.Infrastructure.Services.Agentics;
using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// Where a host runner (<see cref="InstallationRunnerHost"/>) learns which projects to serve and
/// gets a runner credential for each. Two exist: a self-hosted box's installation, and a sponsor —
/// an owner whose integration app provisions other owners (arvo.works creating one per customer).
/// </summary>
public interface IHostProjectSource
{
    /// <summary>One line for the log: what this host serves and from where.</summary>
    string Description { get; }

    /// <summary>The platform's public URL, written into each registration this host creates.</summary>
    string Server { get; }

    /// <summary>The runner's own route to the platform when it differs from <see cref="Server"/>.</summary>
    string? InternalServer { get; }

    Task<IReadOnlyList<ManagedRunnerProject>> ListProjectsAsync(CancellationToken ct);
    Task<AgenticsRunnerRegistration> BootstrapAsync(string owner, string project, CancellationToken ct);
}

/// <summary>A self-hosted box: every project on the platform next to it, signed with the box's key.</summary>
public sealed class InstallationProjectSource(InstallationContext installation, IManagedRunnerControlClient control) : IHostProjectSource
{
    public string Description =>
        $"installation {installation.Id}: platform {installation.Server}, runner traffic via {installation.ApiBase}";
    public string Server => installation.Server;
    public string? InternalServer => installation.InternalServer;

    public Task<IReadOnlyList<ManagedRunnerProject>> ListProjectsAsync(CancellationToken ct) =>
        control.ListProjectsAsync(installation, ct);

    public Task<AgenticsRunnerRegistration> BootstrapAsync(string owner, string project, CancellationToken ct) =>
        control.BootstrapAsync(installation, owner, project, ct);
}

/// <summary>
/// A sponsor: its own projects plus every owner its integration app provisioned, as
/// <c>/api/v1/sponsors/{sponsor}/runners</c> lists them. Authenticated as the signed-in user
/// (<c>pks agentics init</c>), who must hold the sponsor — the platform decides the set on every
/// call, so a revoked installation drops out on the next reconcile.
///
/// Every registration it creates carries <see cref="AgenticsRunnerRegistration.Sponsor"/>, which
/// points the job's Claude credentials at the sponsor's volume: a brand-new customer's project
/// would otherwise start on an empty per-project volume and park on a login prompt.
/// </summary>
public sealed class SponsorProjectSource : IHostProjectSource
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly IAgenticsAuthService _auth;
    private readonly string _sponsor;

    public SponsorProjectSource(HttpClient http, IAgenticsAuthService auth, string server, string sponsor)
    {
        _http = http;
        _auth = auth;
        Server = RunnerRegistrar.EnsureScheme(server).TrimEnd('/');
        _sponsor = sponsor;
    }

    public string Sponsor => _sponsor;
    public string Description => $"sponsor {_sponsor} on {Server}";
    public string Server { get; }
    public string? InternalServer => null;

    private string Endpoint => $"{Server}/api/v1/sponsors/{Uri.EscapeDataString(_sponsor)}/runners";

    public async Task<IReadOnlyList<ManagedRunnerProject>> ListProjectsAsync(CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, Endpoint), ct);
        await EnsureSuccessAsync(response, "listing the sponsor's projects", ct);
        var body = await response.Content.ReadFromJsonAsync<ProjectsResponse>(Json, ct);
        return body?.Projects ?? [];
    }

    public async Task<AgenticsRunnerRegistration> BootstrapAsync(string owner, string project, CancellationToken ct)
    {
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(new { owner, project }) },
            ct);
        await EnsureSuccessAsync(response, $"registering for {owner}/{project}", ct);
        var body = await response.Content.ReadFromJsonAsync<BootstrapResponse>(Json, ct)
            ?? throw new InvalidOperationException("empty answer from the sponsor runner endpoint");

        return new AgenticsRunnerRegistration
        {
            Id = body.Id ?? "",
            Name = body.Name ?? $"Sponsor-runner ({_sponsor})",
            Token = body.Token ?? "",
            Owner = owner,
            Project = project,
            Server = Server,
            Sponsor = _sponsor,
            RegisteredAt = DateTime.UtcNow,
        };
    }

    /// <summary>Sends with the user's token; on a 401 redeems the refresh token once and retries —
    /// a host runner lives for weeks, far past any one access token.</summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        var token = await _auth.GetUserTokenAsync(Endpoint, null)
            ?? throw new InvalidOperationException(
                $"not signed in — run `pks agentics init` as the {_sponsor} account first");
        var response = await SendWithAsync(build, token, ct);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;

        response.Dispose();
        var refreshed = await _auth.ForceRefreshAsync(ct)
            ?? throw new InvalidOperationException(
                $"the sign-in has expired — run `pks agentics init` as the {_sponsor} account again");
        return await SendWithAsync(build, refreshed, ct);
    }

    private async Task<HttpResponseMessage> SendWithAsync(Func<HttpRequestMessage> build, string token, CancellationToken ct)
    {
        using var request = build();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request, ct);
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(ct);
        var hint = response.StatusCode is HttpStatusCode.Forbidden
            ? $" — the signed-in account does not hold {_sponsor} (sign in as it with `pks agentics init`)"
            : "";
        throw new InvalidOperationException(
            $"{what} failed ({(int)response.StatusCode}): {(body.Length > 300 ? body[..300] : body)}{hint}");
    }

    private sealed record ProjectsResponse(List<ManagedRunnerProject>? Projects);

    private sealed record BootstrapResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("token")] string? Token);
}

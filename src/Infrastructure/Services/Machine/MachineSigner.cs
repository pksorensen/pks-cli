using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using PKS.Commands.Sql;
using PKS.Infrastructure.Services.Agentics;

namespace PKS.Infrastructure.Services.Machine;

internal sealed record MachineRegistration(string Name, string Label, string Os, string[] Profiles, string FilesForceCommand = "internal-sftp")
{
    /// <summary>The full host name (the one Tailscale shows), not Windows' 15-character NetBIOS name.</summary>
    public static string DefaultName() => Sanitize(System.Net.Dns.GetHostName());

    public static string Sanitize(string hostname)
    {
        var name = Regex.Replace(hostname.ToLowerInvariant(), "[^a-z0-9-]+", "-").Trim('-');
        return name.Length == 0 ? "machine" : name[..Math.Min(63, name.Length)].TrimEnd('-');
    }

    public static string ValidateName(string name) => Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9-]{0,62}\z")
        ? name : throw new ArgumentException("Invalid machine name. Use 1–63 lowercase letters, digits or hyphens, starting with a letter or digit.");

    public static string ValidateProfile(string profile) => profile is "files" or "command" or "shell"
        ? profile : throw new ArgumentException("Choose a profile: files, command or shell.");
}

internal sealed class MachineSigner(HttpClient http, IAgenticsAuthService auth)
{
    private sealed record Registry(MachineRegistration[] Machines);
    internal sealed record Reply(string Status, string? Certificate, string? RequestId, int PollAfterSeconds);

    public string Url { get; private set; } = "";
    public string Owner { get; private set; } = "";

    public async Task LoginAsync(string? url, string? owner)
    {
        url ??= Environment.GetEnvironmentVariable("PKS_SIGNER_URL") ?? "https://signer.agentics.dk";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo + uri.Query + uri.Fragment != "" ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback))
            throw new ArgumentException("Use an HTTPS signer URL (HTTP only on localhost).");
        Url = uri.AbsoluteUri.TrimEnd('/');
        var token = await auth.GetUserTokenAsync(Url, null);
        if (string.IsNullOrWhiteSpace(token)) token = Environment.GetEnvironmentVariable("PKS_SIGNER_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("Run 'pks agentics init' or set PKS_SIGNER_TOKEN to sign in.");
        Owner = owner ?? JwtClaims.Read(token, "preferred_username") ?? "";
        if (!Regex.IsMatch(Owner, @"\A[a-zA-Z0-9_-][a-zA-Z0-9._-]*\z"))
            throw new ArgumentException("Specify a valid --owner (no usable preferred_username).");
        http.BaseAddress = new Uri($"{Url}/api/owners/{Owner}/");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public async Task<MachineRegistration[]> ListAsync()
    {
        using var response = await http.GetAsync("machines");
        Check(response);
        return (await response.Content.ReadFromJsonAsync<Registry>())?.Machines ?? [];
    }

    public async Task RegisterAsync(MachineRegistration machine)
    {
        using var response = await http.PutAsJsonAsync($"machines/{MachineRegistration.ValidateName(machine.Name)}",
            new { machine.Label, machine.Os, machine.Profiles, machine.FilesForceCommand });
        Check(response);
    }

    public async Task DeleteAsync(string name)
    {
        using var response = await http.DeleteAsync($"machines/{MachineRegistration.ValidateName(name)}");
        if (response.StatusCode == HttpStatusCode.NotFound && !(await ListAsync()).Any(item => item.Name == name)) return;
        Check(response);
    }

    public async Task<string?> GetCaAsync()
    {
        using var response = await http.GetAsync("ca.pub");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        Check(response);
        var line = (await response.Content.ReadAsStringAsync()).TrimEnd('\r', '\n');
        if (!Regex.IsMatch(line, @"\Assh-ed25519 [A-Za-z0-9+/]+={0,2}( [^\r\n]*)?\z"))
            throw new InvalidDataException("Expected one Ed25519 CA key from the signer.");
        return line + "\n";
    }

    public async Task<Reply> SignAsync(string machine, string profile, string publicKey, string requester,
        string reason, string? requestId, CancellationToken ct)
    {
        using var response = requestId == null
            ? await http.PostAsJsonAsync("sign", new { machine, profile, publicKey, requester, reason }, ct)
            : await http.GetAsync($"sign/{Uri.EscapeDataString(requestId)}", ct);
        Check(response);
        var reply = await response.Content.ReadFromJsonAsync<Reply>(ct);
        if (response.StatusCode == HttpStatusCode.Accepted && reply is { Status: "pending", PollAfterSeconds: >= 0 } &&
            !string.IsNullOrWhiteSpace(reply.RequestId) && reply.RequestId is not ("." or "..") &&
            (requestId == null || reply.RequestId == requestId)) return reply;
        if (response.StatusCode == HttpStatusCode.OK && reply is { Status: "issued" } && !string.IsNullOrWhiteSpace(reply.Certificate)) return reply;
        throw new InvalidDataException("Invalid signing response.");
    }

    private static void Check(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw new InvalidOperationException(response.StatusCode switch
        {
            HttpStatusCode.Forbidden => "Afvist",
            HttpStatusCode.Gone => "Udløbet/allerede brugt",
            HttpStatusCode.ServiceUnavailable => "Godkendelse utilgængelig",
            HttpStatusCode.NotFound => "Signer: not found. Check the machine, --owner and login (pks agentics init).",
            _ => $"Signer: HTTP {(int)response.StatusCode} ({response.ReasonPhrase})"
        });
    }
}

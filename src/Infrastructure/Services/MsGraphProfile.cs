using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services;

/// <summary>
/// Which Microsoft Graph sign-in a command works with.
///
/// pks used to hold exactly one Graph sign-in. Signing in to a second tenant
/// (`register --force` for another organisation's mailbox) silently replaced the first,
/// and every mail export against the first tenant failed from then on. A profile is a
/// named sign-in: its own client id, tenant, token and — for an app registration that
/// Entra treats as a confidential client — its own client secret.
///
/// No profile is the sign-in pks always had, stored under the original keys, so an
/// existing setup keeps working untouched. The profile is chosen by <c>--profile</c>
/// on the command, or by <c>PKS_MSGRAPH_PROFILE</c>; it is ambient rather than injected
/// because the auth service is a transient typed HttpClient, and the command, the email
/// service and the auth service each get their own instance.
/// </summary>
public static class MsGraphProfile
{
    public const string EnvironmentVariable = "PKS_MSGRAPH_PROFILE";

    private static readonly Regex ValidName = new("^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.Compiled);
    private static string? _selected;

    /// <summary>The profile in use, or null for the default sign-in.</summary>
    public static string? Current
    {
        get
        {
            var name = _selected ?? Environment.GetEnvironmentVariable(EnvironmentVariable);
            return Normalize(name);
        }
    }

    /// <summary>Select a profile for the rest of this process. Null or empty keeps the environment's choice.</summary>
    public static void Select(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (name.Trim().Equals("default", StringComparison.OrdinalIgnoreCase)) { _selected = "default"; return; }
        _selected = Normalize(name) ?? throw new ArgumentException(
            $"'{name}' is not a profile name: use lowercase letters, digits and '-', at most 40 characters.");
    }

    /// <summary>Test hook: forget a selection made with <see cref="Select"/>.</summary>
    public static void Reset() => _selected = null;

    public static bool IsValid(string? name) => name is not null && ValidName.IsMatch(name);

    private static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim().ToLowerInvariant();
        if (n == "default") return null;
        return ValidName.IsMatch(n) ? n : null;
    }

    public static string TokenKey(string? profile) => profile is null ? "msgraph.auth.token" : $"msgraph.{profile}.auth.token";
    public static string ConfigKey(string? profile) => profile is null ? "msgraph.auth.config" : $"msgraph.{profile}.auth.config";
    public static string ClientSecretKey(string? profile) => profile is null ? "msgraph.auth.client_secret" : $"msgraph.{profile}.auth.client_secret";

    /// <summary>The register command for the profile in use, for "sign in first" messages.</summary>
    public static string RegisterHint() => Current is null ? "pks ms-graph register" : $"pks ms-graph register --profile {Current}";

    /// <summary>"default" or the profile name, for messages.</summary>
    public static string Describe(string? profile) => profile ?? "default";
}

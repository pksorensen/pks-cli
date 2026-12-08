using System.Text;
using System.Text.Json.Nodes;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>Exit codes of <c>pks ai</c> (contracts C§8).</summary>
public static class AiExit
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int Usage = 2;
    public const int NotSignedIn = 3;
    public const int GrantNotActive = 4;
}

/// <summary>A failure the command layer prints (one line on stderr) and maps to an exit code.</summary>
public sealed class AiCliException(int exitCode, string message, string? hint = null) : Exception(message)
{
    public int ExitCode { get; } = exitCode;

    /// <summary>A second line such as "Sign in: pks ai login http://…".</summary>
    public string? Hint { get; } = hint;
}

/// <summary>Reads the claims of a JWS without verifying it. The platform verifies; pks only displays.</summary>
public static class AiJwt
{
    public static JsonObject? Payload(string? jwt)
    {
        if (string.IsNullOrEmpty(jwt)) return null;
        var parts = jwt.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            var b64 = parts[1].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64))) as JsonObject;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

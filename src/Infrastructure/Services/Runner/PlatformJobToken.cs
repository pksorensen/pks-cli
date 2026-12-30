using System.Text.Json;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// The platform's own token for one job. A runner asks for it when it claims, and everything that
/// is started for the job gets it as AGENTICS_TOKEN in place of the runner's token. Not to be
/// confused with <see cref="JobTokenService"/>'s token (PKS_TOKEN), which this runner issues itself
/// for its credential socket.
/// </summary>
public static class PlatformJobToken
{
    /// <summary>Tells the platform that this runner asks for a token per job.</summary>
    public const string Capability = "job-token:v1";

    /// <summary>The token in a claim answer, or null from a platform that does not issue them.</summary>
    public static string? Read(JsonElement claim) =>
        claim.ValueKind == JsonValueKind.Object
        && claim.TryGetProperty("jobToken", out var token)
        && token.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(token.GetString())
            ? token.GetString()
            : null;
}

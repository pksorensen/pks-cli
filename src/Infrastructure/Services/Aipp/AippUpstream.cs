using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Aipp;

/// <summary>
/// One project (at Home: one customer) the person may use, and where its models are.
/// </summary>
/// <param name="BaseUrl">The OpenAI-compatible base at the platform's gateway, ending in <c>/openai/v1</c>.</param>
/// <param name="KeyHeader">The header the gateway reads the key from. Null means <c>Authorization: Bearer</c>.</param>
public sealed record AippProject(
    string Id,
    string DisplayName,
    string? Group,
    string BaseUrl,
    string? KeyHeader,
    IReadOnlyList<string> Models,
    string? DefaultModel);

/// <summary>A platform the person is signed in to.</summary>
public interface IAippUpstream
{
    string Origin { get; }
    IReadOnlyList<AippProject> Projects { get; }

    /// <summary>
    /// The project's key, for memory only. Asked again when the gateway refuses the one we have, because
    /// keys are rotated. It never opens a browser: by then somebody is waiting for an answer in an app.
    /// </summary>
    Task<SecretValue> KeyAsync(AippProject project, CancellationToken ct = default);
}

/// <summary>What a person is told when the platform cannot be used.</summary>
public sealed class AippException(string message) : Exception(message);

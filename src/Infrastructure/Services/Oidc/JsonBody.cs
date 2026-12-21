using System.Text;

namespace PKS.Infrastructure.Services.Oidc;

/// <summary>
/// Reads an HTTP body that is meant to be JSON. JSON between systems is UTF-8 (RFC 8259 §8.1), so the
/// <c>charset</c> of the answer is not asked: <c>ReadAsStringAsync</c> throws
/// <see cref="InvalidOperationException"/> for one it does not know, which no caller expects.
/// </summary>
internal static class JsonBody
{
    public static async Task<string> ReadAsync(HttpContent content, CancellationToken ct = default)
    {
        var bytes = (await content.ReadAsByteArrayAsync(ct)).AsSpan();

        return Encoding.UTF8.GetString(bytes.StartsWith(Encoding.UTF8.Preamble) ? bytes[3..] : bytes);
    }
}

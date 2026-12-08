using System.Security.Cryptography;
using System.Text;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>
/// The platform id rules of ai-platform/1 §6.4: a platform is named by its origin, and every cache
/// is keyed on the origin the client actually fetched, never on a value a document states.
/// </summary>
public static class AiPlatformUrl
{
    /// <summary>
    /// Lower-case scheme and host, default port dropped, no path, no trailing slash.
    /// Returns null when the input is not an absolute http(s) URL or carries a path, query or fragment.
    /// </summary>
    public static string? Canonicalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var s = input.Trim();
        if (!s.Contains("://", StringComparison.Ordinal)) return null;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;

        var host = uri.IdnHost.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6) host = "[" + host.Trim('[', ']') + "]";
        var port = uri.IsDefaultPort ? "" : ":" + uri.Port;

        return $"{uri.Scheme.ToLowerInvariant()}://{host}{port}";
    }

    /// <summary>Lower-case hex of the first 8 bytes of SHA-256 of the canonical platform id (C§7.1).</summary>
    public static string CacheKey(string canonicalPlatformId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPlatformId));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>True when <paramref name="url"/> is an absolute URL on exactly the platform's origin.</summary>
    public static bool IsSameOrigin(string? url, string canonicalPlatformId)
    {
        if (string.IsNullOrEmpty(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var origin = Canonicalize($"{uri.Scheme}://{uri.Authority}");
        return string.Equals(origin, canonicalPlatformId, StringComparison.Ordinal);
    }
}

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

    /// <summary>
    /// spec §5.1: a client MUST refuse <c>http</c> for any host that is not loopback (<c>localhost</c>,
    /// 127.0.0.0/8, ::1), or device-flow tokens and keys would travel in cleartext.
    /// </summary>
    public static bool IsAllowedScheme(string canonicalPlatformId)
    {
        if (!Uri.TryCreate(canonicalPlatformId, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        var host = uri.Host.Trim('[', ']');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip);
    }

    /// <summary>Canonicalizes and applies the cleartext rule; exit 2 with the reason otherwise.</summary>
    public static string RequirePlatformId(string url)
    {
        var id = Canonicalize(url)
                 ?? throw new AiCliException(AiExit.Usage,
                     $"'{url}' is not a platform URL. Use the origin only, e.g. http://localhost:7300.");
        if (!IsAllowedScheme(id))
            throw new AiCliException(AiExit.Usage, $"'{url}': http is only allowed for loopback; use https.");
        return id;
    }

    /// <summary>Lower-case hex of the first 8 bytes of SHA-256 of the canonical platform id.</summary>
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

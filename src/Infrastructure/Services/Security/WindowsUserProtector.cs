using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace PKS.Infrastructure.Services.Security;

/// <summary>Makes a secret unreadable to other users of the machine.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] secret);

    /// <exception cref="CryptographicException">It was not protected for this user on this machine.</exception>
    byte[] Unprotect(byte[] stored);
}

/// <summary>DPAPI for the current Windows user.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsUserProtector : ISecretProtector
{
    public byte[] Protect(byte[] secret) => ProtectedData.Protect(secret, optionalEntropy: null, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] stored) => ProtectedData.Unprotect(stored, optionalEntropy: null, DataProtectionScope.CurrentUser);
}

using System.Runtime.Versioning;
using System.Security.Cryptography;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.Infrastructure.Security;

/// <summary>
/// Windows DPAPI (CurrentUser scope). Ciphertext can only be decrypted by the same Windows user on the same machine.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    // Application-specific entropy: prevents other DPAPI consumers of the same user from trivially reusing our blobs.
    private static readonly byte[] Entropy = "SwiftMail.Secrets.v1"u8.ToArray();

    public byte[] Protect(byte[] plaintext) => ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] ciphertext) => ProtectedData.Unprotect(ciphertext, Entropy, DataProtectionScope.CurrentUser);
}

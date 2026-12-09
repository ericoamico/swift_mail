namespace SwiftMail.Core.Models;

public enum MailErrorKind
{
    Unknown,
    Network,
    Dns,
    Timeout,
    Certificate,
    TlsNotSupported,
    AuthenticationFailed,
    AuthorizationRevoked,
    OAuthNotConfigured,
    ServerRejected,
    Cancelled,
    InvalidInput,
}

/// <summary>Error with a user-facing (Portuguese) message that never contains secrets.</summary>
public class MailException : Exception
{
    public MailErrorKind Kind { get; }

    public MailException(MailErrorKind kind, string userMessage, Exception? inner = null) : base(userMessage, inner)
    {
        Kind = kind;
    }
}

/// <summary>A server certificate that failed validation, described so the user can decide whether to trust it.</summary>
public sealed record CertificateDetails
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required string Protocol { get; init; }
    public required string Subject { get; init; }
    public required string Issuer { get; init; }
    public required DateTimeOffset NotBefore { get; init; }
    public required DateTimeOffset NotAfter { get; init; }
    /// <summary>SHA-256 of the DER certificate, upper-case hex without separators.</summary>
    public required string Sha256 { get; init; }
    /// <summary>Portuguese descriptions of what failed (name mismatch, unknown issuer, expired…).</summary>
    public required IReadOnlyList<string> Problems { get; init; }
    /// <summary>False when the certificate must never be accepted (e.g. revoked).</summary>
    public bool CanBeTrusted { get; init; } = true;

    public string FormattedFingerprint => string.Join(':', Enumerable.Range(0, Sha256.Length / 2).Select(i => Sha256.Substring(i * 2, 2)));
}

/// <summary>Connection refused because the server certificate is invalid and was not explicitly trusted by the user.</summary>
public sealed class CertificateRejectedException(CertificateDetails details, string userMessage, Exception? inner = null)
    : MailException(MailErrorKind.Certificate, userMessage, inner)
{
    public CertificateDetails Details { get; } = details;
}

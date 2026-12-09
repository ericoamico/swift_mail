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

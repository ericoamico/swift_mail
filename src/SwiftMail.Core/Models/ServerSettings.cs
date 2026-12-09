using SwiftMail.Core.Enums;

namespace SwiftMail.Core.Models;

public sealed record ServerEndpoint(string Host, int Port, ConnectionSecurity Security)
{
    public override string ToString() => $"{Host}:{Port} ({(Security == ConnectionSecurity.SslOnConnect ? "SSL/TLS" : "STARTTLS")})";
}

/// <summary>Result of automatic configuration discovery for an e-mail address.</summary>
public sealed class DiscoveryResult
{
    public required string EmailAddress { get; init; }
    public required ServerEndpoint Imap { get; init; }
    public required ServerEndpoint Smtp { get; init; }
    /// <summary>Username to use. Usually the full address; some servers use the local part.</summary>
    public string Username { get; init; } = "";
    public DiscoverySource Source { get; init; }
    public string? ProviderId { get; init; }
    public string? ProviderName { get; init; }
    /// <summary>OAuth provider id when the provider supports OAuth2 for IMAP/SMTP.</summary>
    public string? OAuthProviderId { get; init; }
    /// <summary>True when the provider accepts password (or app password) login.</summary>
    public bool SupportsPassword { get; init; } = true;
    public bool ServerSavesSentCopy { get; init; }
    /// <summary>Hint shown to the user (e.g. "requires an app password").</summary>
    public string? Notes { get; init; }
    /// <summary>Provider page where the user creates an app password, when one is needed for password login.</summary>
    public string? AppPasswordUrl { get; init; }
}

public sealed class DiscoveryProgress
{
    public required string Step { get; init; }
}

using SwiftMail.Core.Enums;

namespace SwiftMail.Core.Entities;

public sealed class Account
{
    public long Id { get; set; }
    public string DisplayName { get; set; } = "";
    public string EmailAddress { get; set; } = "";
    /// <summary>Name shown in the From header.</summary>
    public string SenderName { get; set; } = "";
    /// <summary>Identifier of a known provider (e.g. "gmail"), or null for custom servers.</summary>
    public string? ProviderId { get; set; }

    public AuthMethod AuthMethod { get; set; }
    /// <summary>OAuth provider id (e.g. "google", "microsoft") when <see cref="AuthMethod"/> is OAuth2.</summary>
    public string? OAuthProviderId { get; set; }

    public string ImapHost { get; set; } = "";
    public int ImapPort { get; set; } = 993;
    public ConnectionSecurity ImapSecurity { get; set; } = ConnectionSecurity.SslOnConnect;
    public string ImapUsername { get; set; } = "";

    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 465;
    public ConnectionSecurity SmtpSecurity { get; set; } = ConnectionSecurity.SslOnConnect;
    public string SmtpUsername { get; set; } = "";
    /// <summary>When false, SMTP authentication is skipped (rare: IP-authorised relays).</summary>
    public bool SmtpRequiresAuth { get; set; } = true;

    /// <summary>True when the provider stores a copy of SMTP-sent mail in Sent by itself (Gmail, Outlook).</summary>
    public bool ServerSavesSentCopy { get; set; }

    public bool IsDefault { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int SyncIntervalMinutes { get; set; } = 10;
    public string Signature { get; set; } = "";
    public int SortOrder { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public override string ToString() => string.IsNullOrWhiteSpace(DisplayName) ? EmailAddress : DisplayName;
}

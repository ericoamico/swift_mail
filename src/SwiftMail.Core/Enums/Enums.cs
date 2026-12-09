namespace SwiftMail.Core.Enums;

/// <summary>How the client authenticates against IMAP/SMTP.</summary>
public enum AuthMethod
{
    /// <summary>Username + password, only ever sent over a TLS-protected channel.</summary>
    Password = 0,
    /// <summary>OAuth 2.0 bearer token (SASL XOAUTH2 / OAUTHBEARER).</summary>
    OAuth2 = 1,
}

/// <summary>
/// Transport security. There is intentionally no "None" value: SwiftMail never talks to a mail
/// server over an unencrypted channel and never silently downgrades.
/// </summary>
public enum ConnectionSecurity
{
    /// <summary>Implicit TLS: TLS handshake right after TCP connect (IMAPS 993, SMTPS 465).</summary>
    SslOnConnect = 0,
    /// <summary>STARTTLS required: plain connect then mandatory upgrade (IMAP 143, Submission 587).</summary>
    StartTls = 1,
}

/// <summary>Well-known folder roles, normally detected from IMAP SPECIAL-USE (RFC 6154).</summary>
public enum SpecialFolder
{
    None = 0,
    Inbox = 1,
    Sent = 2,
    Drafts = 3,
    Archive = 4,
    Junk = 5,
    Trash = 6,
    All = 7,
    Flagged = 8,
}

public enum AccountConnectionState
{
    Unknown = 0,
    Connecting = 1,
    Syncing = 2,
    Online = 3,
    Offline = 4,
    Error = 5,
    AuthenticationRequired = 6,
}

public enum SendState
{
    Preparing = 0,
    Connecting = 1,
    Sending = 2,
    Sent = 3,
    Failed = 4,
}

public enum DiscoverySource
{
    Manual = 0,
    KnownProvider = 1,
    Autoconfig = 2,
    Ispdb = 3,
    Autodiscover = 4,
    DnsSrv = 5,
    MxRecord = 6,
    Probe = 7,
}

public enum PendingOperationType
{
    MarkRead = 0,
    MarkUnread = 1,
    Flag = 2,
    Unflag = 3,
    Move = 4,
    Delete = 5,
}

public enum ReadingPanePosition
{
    Right = 0,
    Bottom = 1,
    Hidden = 2,
}

public enum ComposeMode
{
    New = 0,
    Reply = 1,
    ReplyAll = 2,
    Forward = 3,
    EditDraft = 4,
}

public enum ReadFilter
{
    Any = 0,
    Read = 1,
    Unread = 2,
}

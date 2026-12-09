using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;

namespace SwiftMail.Core.Models;

public sealed class OutgoingMessage
{
    public required Account Account { get; init; }
    public string To { get; init; } = "";
    public string Cc { get; init; } = "";
    public string Bcc { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Body { get; init; } = "";
    public bool IsHtml { get; init; }
    public IReadOnlyList<string> AttachmentPaths { get; init; } = Array.Empty<string>();
    public string? InReplyTo { get; init; }
    public string? References { get; init; }
    public string? DraftKey { get; init; }
    public int DraftRevision { get; init; }
}

public sealed record SendProgress(SendState State, string Message);

/// <summary>Body ready for display. <see cref="SafeHtml"/> is already sanitised.</summary>
public sealed class MessageContent
{
    public required Message Message { get; init; }
    public string? PlainText { get; init; }
    public string? SafeHtml { get; init; }
    public bool HasBlockedRemoteContent { get; init; }
    public IReadOnlyList<Attachment> Attachments { get; init; } = Array.Empty<Attachment>();
    public bool FromCache { get; init; }
}

public sealed class AccountStatus
{
    public long AccountId { get; init; }
    public AccountConnectionState State { get; init; }
    public string Message { get; init; } = "";
    public DateTimeOffset? LastSync { get; init; }
}

public sealed class NewMailEventArgs : EventArgs
{
    public required Account Account { get; init; }
    public required Folder Folder { get; init; }
    public required IReadOnlyList<Message> Messages { get; init; }
}

public sealed class FolderChangedEventArgs : EventArgs
{
    public long AccountId { get; init; }
    public long? FolderId { get; init; }
}

public sealed class TokenSet
{
    public string AccessToken { get; set; } = "";
    public string? RefreshToken { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string? Scope { get; set; }

    public bool IsExpired(TimeSpan skew, DateTimeOffset now) => string.IsNullOrEmpty(AccessToken) || now + skew >= ExpiresAt;
}

public sealed class UpdateInfo
{
    public required Version Version { get; init; }
    public required string Tag { get; init; }
    public required string DownloadUrl { get; init; }
    public string? ChecksumUrl { get; init; }
    public long Size { get; init; }
    public string? ReleaseNotes { get; init; }
    public string? HtmlUrl { get; init; }
}

/// <summary>Credentials to open an IMAP/SMTP session.</summary>
public sealed class MailCredentials
{
    public required string Username { get; init; }
    public string? Password { get; init; }
    public string? AccessToken { get; init; }
    public bool IsOAuth => AccessToken is not null;
}

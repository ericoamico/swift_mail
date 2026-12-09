namespace SwiftMail.Core.Entities;

/// <summary>Cached message metadata. Identity on the server is (FolderId, UidValidity, Uid), never the sequence number.</summary>
public sealed class Message
{
    public long Id { get; set; }
    public long AccountId { get; set; }
    public long FolderId { get; set; }
    public uint Uid { get; set; }
    public string? MessageIdHeader { get; set; }
    public string? InReplyTo { get; set; }
    public string? References { get; set; }
    public string Subject { get; set; } = "";
    public string FromName { get; set; } = "";
    public string FromAddress { get; set; } = "";
    /// <summary>RFC 5322 formatted address lists.</summary>
    public string To { get; set; } = "";
    public string Cc { get; set; } = "";
    public string Bcc { get; set; } = "";
    public string ReplyTo { get; set; } = "";
    public DateTimeOffset Date { get; set; }
    public long Size { get; set; }
    public bool IsRead { get; set; }
    public bool IsFlagged { get; set; }
    public bool IsAnswered { get; set; }
    public bool IsDraft { get; set; }
    public bool HasAttachments { get; set; }
    public string Preview { get; set; } = "";
    public bool BodyDownloaded { get; set; }

    public string SenderDisplay => string.IsNullOrWhiteSpace(FromName) ? FromAddress : FromName;
}

public sealed class MessageBody
{
    public long MessageId { get; set; }
    public string? TextBody { get; set; }
    /// <summary>Raw (unsanitised) HTML as received. Always sanitise before display.</summary>
    public string? HtmlBody { get; set; }
    public DateTimeOffset DownloadedAt { get; set; }
}

public sealed class Attachment
{
    public long Id { get; set; }
    public long MessageId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long Size { get; set; }
    /// <summary>IMAP body part specifier (e.g. "2", "1.3").</summary>
    public string PartSpecifier { get; set; } = "";
    public string? ContentId { get; set; }
    public bool IsInline { get; set; }
    /// <summary>Path in the local attachment cache once downloaded.</summary>
    public string? LocalPath { get; set; }
}

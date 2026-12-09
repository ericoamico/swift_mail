using SwiftMail.Core.Enums;

namespace SwiftMail.Core.Entities;

public sealed class Draft
{
    public long Id { get; set; }
    /// <summary>Stable identifier written as X-SwiftMail-Draft-Id; used to recognise our draft on the server.</summary>
    public string DraftKey { get; set; } = Guid.NewGuid().ToString("N");
    public long AccountId { get; set; }
    public string To { get; set; } = "";
    public string Cc { get; set; } = "";
    public string Bcc { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public bool IsHtml { get; set; }
    /// <summary>Absolute paths of local files to attach.</summary>
    public List<string> AttachmentPaths { get; set; } = new();
    public string? InReplyTo { get; set; }
    public string? References { get; set; }
    public ComposeMode Mode { get; set; }
    public long? SourceMessageId { get; set; }
    /// <summary>UID of the copy stored in the server Drafts folder, if any.</summary>
    public uint? RemoteUid { get; set; }
    public uint? RemoteUidValidity { get; set; }
    /// <summary>Incremented on every local save; written as X-SwiftMail-Draft-Revision.</summary>
    public int Revision { get; set; }
    public bool RemoteDirty { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

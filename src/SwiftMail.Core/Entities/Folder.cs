using SwiftMail.Core.Enums;

namespace SwiftMail.Core.Entities;

public sealed class Folder
{
    public long Id { get; set; }
    public long AccountId { get; set; }
    /// <summary>Full IMAP path, e.g. "INBOX/Projects".</summary>
    public string FullName { get; set; } = "";
    /// <summary>Last path segment (display name).</summary>
    public string Name { get; set; } = "";
    public string? ParentFullName { get; set; }
    public string Delimiter { get; set; } = "/";
    public SpecialFolder SpecialUse { get; set; }
    public bool IsSelectable { get; set; } = true;
    public bool IsSubscribed { get; set; } = true;
    public int UnreadCount { get; set; }
    public int TotalCount { get; set; }
}

/// <summary>Per-folder incremental sync state (RFC 3501 UIDVALIDITY/UIDNEXT, RFC 7162 MODSEQ).</summary>
public sealed class FolderSyncState
{
    public long FolderId { get; set; }
    public uint UidValidity { get; set; }
    public uint UidNext { get; set; }
    public ulong HighestModSeq { get; set; }
    /// <summary>Lowest UID already present locally (sync window grows backwards on demand).</summary>
    public uint LowestSyncedUid { get; set; }
    /// <summary>True when every message down to UID 1 has been fetched.</summary>
    public bool ReachedBeginning { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
}

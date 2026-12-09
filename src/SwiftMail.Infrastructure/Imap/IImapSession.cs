using MimeKit;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Imap;

public sealed record RemoteFolder(string FullName, string Name, string? ParentFullName, string Delimiter, SpecialFolder AttributeRole, bool IsSelectable, bool IsSubscribed);

public sealed record RemoteFolderStatus(uint UidValidity, uint UidNext, ulong HighestModSeq, int Count, bool SupportsModSeq);

public sealed class RemoteMessageSummary
{
    public uint Uid { get; init; }
    public string? MessageId { get; init; }
    public string? InReplyTo { get; init; }
    public string? References { get; init; }
    public string Subject { get; init; } = "";
    public string FromName { get; init; } = "";
    public string FromAddress { get; init; } = "";
    public string To { get; init; } = "";
    public string Cc { get; init; } = "";
    public string Bcc { get; init; } = "";
    public string ReplyTo { get; init; } = "";
    public DateTimeOffset Date { get; init; }
    public long Size { get; init; }
    public bool Seen { get; init; }
    public bool Flagged { get; init; }
    public bool Answered { get; init; }
    public bool Draft { get; init; }
    public bool Deleted { get; init; }
    public bool HasAttachments { get; init; }
}

public sealed record RemoteFlags(uint Uid, bool Seen, bool Flagged, bool Answered, bool Draft, bool Deleted);

public sealed class RemoteBody
{
    public string? Text { get; init; }
    public string? Html { get; init; }
    public IReadOnlyList<Attachment> Attachments { get; init; } = Array.Empty<Attachment>();
}

public enum FlagKind { Seen, Flagged, Deleted }

/// <summary>
/// A connected, authenticated IMAP session. Abstracts MailKit so the sync engine can be unit-tested.
/// Not thread-safe: callers serialise access (see <see cref="ImapSessionPool"/>).
/// </summary>
public interface IImapSession : IAsyncDisposable
{
    bool IsConnected { get; }
    bool SupportsIdle { get; }
    bool SupportsCondStore { get; }
    Task<IReadOnlyList<RemoteFolder>> ListFoldersAsync(CancellationToken ct);
    Task<RemoteFolderStatus> OpenFolderAsync(string fullName, bool writable, CancellationToken ct);
    /// <summary>UID SEARCH in the open folder. <paramref name="minUid"/> limits to UIDs >= value.</summary>
    Task<IReadOnlyList<uint>> SearchUidsAsync(uint minUid, CancellationToken ct);
    Task<IReadOnlyList<RemoteMessageSummary>> FetchSummariesAsync(IReadOnlyList<uint> uids, CancellationToken ct);
    /// <summary>Fetches flags for the given UIDs; with <paramref name="changedSince"/> only those changed since that MODSEQ (RFC 7162).</summary>
    Task<IReadOnlyList<RemoteFlags>> FetchFlagsAsync(IReadOnlyList<uint> uids, ulong? changedSince, CancellationToken ct);
    /// <summary>Downloads only text/html parts plus small referenced inline images; regular attachments stay on the server.</summary>
    Task<RemoteBody> FetchBodyAsync(uint uid, string inlineImageCacheDirectory, CancellationToken ct);
    Task DownloadPartAsync(uint uid, string partSpecifier, Stream destination, CancellationToken ct);
    Task SetFlagsAsync(IReadOnlyList<uint> uids, FlagKind flag, bool add, CancellationToken ct);
    /// <summary>Moves messages; returns source→destination UID map when the server reports it (UIDPLUS/MOVE).</summary>
    Task<IReadOnlyDictionary<uint, uint>> MoveAsync(IReadOnlyList<uint> uids, string destinationFullName, CancellationToken ct);
    /// <summary>Marks \Deleted and expunges only those UIDs (UID EXPUNGE when available).</summary>
    Task ExpungeAsync(IReadOnlyList<uint> uids, CancellationToken ct);
    Task<uint?> AppendAsync(string folderFullName, MimeMessage message, bool seen, bool draft, CancellationToken ct);
    Task<IReadOnlyList<uint>> SearchAsync(SearchCriteria criteria, CancellationToken ct);
    Task<IReadOnlyList<uint>> SearchHeaderAsync(string header, string value, CancellationToken ct);
    Task<MimeMessage> GetMessageAsync(uint uid, CancellationToken ct);
    /// <summary>Waits for server push (IDLE) on the open folder until <paramref name="done"/> fires or a change arrives.</summary>
    Task<bool> IdleAsync(CancellationToken done, CancellationToken ct);
    Task NoOpAsync(CancellationToken ct);
}

public interface IImapSessionFactory
{
    Task<IImapSession> ConnectAsync(Account account, CancellationToken ct);
}

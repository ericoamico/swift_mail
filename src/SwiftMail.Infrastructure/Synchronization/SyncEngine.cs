using Microsoft.Extensions.Logging;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;

namespace SwiftMail.Infrastructure.Synchronization;

public sealed class SyncOptions
{
    public int InitialSyncCount { get; init; } = 300;
    public int PrefetchBodyCount { get; init; } = 150;
    public long PrefetchMaxMessageBytes { get; init; } = 512 * 1024;
}

public sealed class FolderSyncResult
{
    public required Folder Folder { get; init; }
    public IReadOnlyList<Message> NewMessages { get; init; } = Array.Empty<Message>();
    public bool WasInitialSync { get; init; }
    public bool UidValidityChanged { get; init; }
    public int Updated { get; init; }
    public int Removed { get; init; }
}

/// <summary>
/// Stateless synchronisation steps executed on an open <see cref="IImapSession"/>. Messages are identified by
/// (folder, UIDVALIDITY, UID); sequence numbers are never stored.
/// </summary>
public sealed class SyncEngine
{
    private readonly IFolderRepository _folders;
    private readonly IMessageRepository _messages;
    private readonly IPendingOperationRepository _pending;
    private readonly IHtmlSanitizerService _html;
    private readonly AppPaths _paths;
    private readonly ILogger<SyncEngine> _log;

    public SyncEngine(IFolderRepository folders, IMessageRepository messages, IPendingOperationRepository pending, IHtmlSanitizerService html,
        AppPaths paths, ILogger<SyncEngine> log)
    {
        _folders = folders;
        _messages = messages;
        _pending = pending;
        _html = html;
        _paths = paths;
        _log = log;
    }

    /// <summary>Mirrors the server folder list locally (SPECIAL-USE first, names as fallback).</summary>
    public async Task<IReadOnlyList<Folder>> SyncFolderListAsync(Account account, IImapSession session, CancellationToken ct)
    {
        var remote = await session.ListFoldersAsync(ct).ConfigureAwait(false);
        var roles = SpecialFolderDetector.Resolve(remote.Select(r => (r.FullName, r.Name, r.AttributeRole)));
        var local = await _folders.GetByAccountAsync(account.Id, ct).ConfigureAwait(false);
        var remoteNames = new HashSet<string>(remote.Select(r => r.FullName), StringComparer.Ordinal);
        foreach (var r in remote)
        {
            await _folders.UpsertAsync(new Folder
            {
                AccountId = account.Id,
                FullName = r.FullName,
                Name = r.Name,
                ParentFullName = r.ParentFullName,
                Delimiter = r.Delimiter,
                SpecialUse = roles[r.FullName],
                IsSelectable = r.IsSelectable,
                IsSubscribed = r.IsSubscribed,
            }, ct).ConfigureAwait(false);
        }
        foreach (var gone in local.Where(l => !remoteNames.Contains(l.FullName)))
        {
            _log.LogInformation("Folder removed on server; dropping local cache (folder id {FolderId})", gone.Id);
            await _folders.DeleteAsync(gone.Id, ct).ConfigureAwait(false);
        }
        return await _folders.GetByAccountAsync(account.Id, ct).ConfigureAwait(false);
    }

    public async Task<FolderSyncResult> SyncFolderAsync(Account account, Folder folder, IImapSession session, SyncOptions options, CancellationToken ct)
    {
        var status = await session.OpenFolderAsync(folder.FullName, writable: false, ct).ConfigureAwait(false);
        var state = await _folders.GetSyncStateAsync(folder.Id, ct).ConfigureAwait(false);
        var uidValidityChanged = false;

        if (state is not null && state.UidValidity != status.UidValidity)
        {
            // RFC 3501: UIDs from the old UIDVALIDITY are meaningless. Discard the folder cache.
            _log.LogInformation("UIDVALIDITY changed for folder {FolderId}; resetting cache", folder.Id);
            await _messages.DeleteFolderMessagesAsync(folder.Id, ct).ConfigureAwait(false);
            state = null;
            uidValidityChanged = true;
        }

        var initial = state is null;
        state ??= new FolderSyncState { FolderId = folder.Id, UidValidity = status.UidValidity };
        var newMessages = new List<Message>();

        // 1. New messages.
        if (initial)
        {
            var all = status.Count == 0 ? Array.Empty<uint>() : await session.SearchUidsAsync(1, ct).ConfigureAwait(false);
            var window = all.Skip(Math.Max(0, all.Count - options.InitialSyncCount)).ToList();
            newMessages.AddRange(await FetchAndStoreAsync(account, folder, session, window, ct).ConfigureAwait(false));
            state.LowestSyncedUid = window.Count > 0 ? window[0] : status.UidNext;
            state.ReachedBeginning = window.Count == all.Count;
        }
        else if (status.UidNext > state.UidNext || status.UidNext == 0)
        {
            var fresh = await session.SearchUidsAsync(Math.Max(state.UidNext, 1), ct).ConfigureAwait(false);
            var known = (await _messages.GetUidsAsync(folder.Id, ct).ConfigureAwait(false)).ToHashSet();
            var toFetch = fresh.Where(u => u >= state.UidNext && !known.Contains(u)).ToList();
            newMessages.AddRange(await FetchAndStoreAsync(account, folder, session, toFetch, ct).ConfigureAwait(false));
        }

        // 2. Flag changes and expunges inside the local window.
        var updated = 0;
        var removed = 0;
        if (!initial)
        {
            var localUids = await _messages.GetUidsAsync(folder.Id, ct).ConfigureAwait(false);
            if (localUids.Count > 0)
            {
                var minUid = localUids[0];
                var serverUids = (await session.SearchUidsAsync(minUid, ct).ConfigureAwait(false)).ToHashSet();
                var vanished = localUids.Where(u => !serverUids.Contains(u)).ToList();
                if (vanished.Count > 0)
                {
                    await _messages.DeleteByUidsAsync(folder.Id, vanished, ct).ConfigureAwait(false);
                    removed = vanished.Count;
                }

                var stillThere = localUids.Where(serverUids.Contains).ToList();
                var canUseModSeq = status.SupportsModSeq && state.HighestModSeq > 0;
                if (!canUseModSeq || status.HighestModSeq != state.HighestModSeq)
                {
                    var flags = await session.FetchFlagsAsync(stillThere, canUseModSeq ? state.HighestModSeq : null, ct).ConfigureAwait(false);
                    var pendingUids = (await _pending.GetForAccountAsync(account.Id, ct).ConfigureAwait(false))
                        .Where(p => p.FolderId == folder.Id).Select(p => p.Uid).ToHashSet();
                    foreach (var f in flags)
                    {
                        if (pendingUids.Contains(f.Uid)) continue; // local change not yet replayed wins
                        await _messages.UpdateFlagsAsync(folder.Id, f.Uid, f.Seen, f.Flagged, f.Answered, ct).ConfigureAwait(false);
                        updated++;
                    }
                }
            }
        }

        state.UidValidity = status.UidValidity;
        state.UidNext = Math.Max(status.UidNext, newMessages.Count > 0 ? newMessages.Max(m => m.Uid) + 1 : 0);
        state.HighestModSeq = status.HighestModSeq;
        state.LastSyncAt = DateTimeOffset.UtcNow;
        await _folders.SaveSyncStateAsync(state, ct).ConfigureAwait(false);
        await _folders.RefreshCountsAsync(folder.Id, ct).ConfigureAwait(false);

        return new FolderSyncResult
        {
            Folder = folder,
            NewMessages = newMessages,
            WasInitialSync = initial,
            UidValidityChanged = uidValidityChanged,
            Updated = updated,
            Removed = removed,
        };
    }

    /// <summary>Extends the local window backwards with up to <paramref name="count"/> older messages.</summary>
    public async Task<int> LoadOlderAsync(Account account, Folder folder, IImapSession session, int count, CancellationToken ct)
    {
        var state = await _folders.GetSyncStateAsync(folder.Id, ct).ConfigureAwait(false);
        if (state is null || state.ReachedBeginning) return 0;
        var status = await session.OpenFolderAsync(folder.FullName, false, ct).ConfigureAwait(false);
        if (status.UidValidity != state.UidValidity) return 0;
        var all = await session.SearchUidsAsync(1, ct).ConfigureAwait(false);
        var older = all.Where(u => u < state.LowestSyncedUid).ToList();
        var batch = older.Skip(Math.Max(0, older.Count - count)).ToList();
        await FetchAndStoreAsync(account, folder, session, batch, ct).ConfigureAwait(false);
        if (batch.Count > 0) state.LowestSyncedUid = batch[0];
        state.ReachedBeginning = batch.Count == older.Count;
        await _folders.SaveSyncStateAsync(state, ct).ConfigureAwait(false);
        await _folders.RefreshCountsAsync(folder.Id, ct).ConfigureAwait(false);
        return batch.Count;
    }

    private async Task<IReadOnlyList<Message>> FetchAndStoreAsync(Account account, Folder folder, IImapSession session, IReadOnlyList<uint> uids, CancellationToken ct)
    {
        if (uids.Count == 0) return Array.Empty<Message>();
        var created = new List<Message>();
        foreach (var chunk in uids.Chunk(200))
        {
            var summaries = await session.FetchSummariesAsync(chunk, ct).ConfigureAwait(false);
            var messages = summaries.Where(s => !s.Deleted).Select(s => ToMessage(account, folder, s)).ToList();
            var results = await _messages.UpsertAsync(messages, ct).ConfigureAwait(false);
            var newIds = results.Where(r => r.IsNew).Select(r => r.Id).ToHashSet();
            created.AddRange(messages.Where(m => newIds.Contains(m.Id)));
        }
        return created;
    }

    public static Message ToMessage(Account account, Folder folder, RemoteMessageSummary s) => new()
    {
        AccountId = account.Id,
        FolderId = folder.Id,
        Uid = s.Uid,
        MessageIdHeader = s.MessageId,
        InReplyTo = s.InReplyTo,
        References = s.References,
        Subject = s.Subject,
        FromName = s.FromName,
        FromAddress = s.FromAddress,
        To = s.To,
        Cc = s.Cc,
        Bcc = s.Bcc,
        ReplyTo = s.ReplyTo,
        Date = s.Date,
        Size = s.Size,
        IsRead = s.Seen,
        IsFlagged = s.Flagged,
        IsAnswered = s.Answered,
        IsDraft = s.Draft,
        HasAttachments = s.HasAttachments,
    };

    /// <summary>Downloads the body (text/html only, no regular attachments) of one message and stores it in the cache.</summary>
    public async Task<MessageBody> FetchBodyAsync(Message message, Folder folder, IImapSession session, CancellationToken ct)
    {
        var status = await session.OpenFolderAsync(folder.FullName, false, ct).ConfigureAwait(false);
        var state = await _folders.GetSyncStateAsync(folder.Id, ct).ConfigureAwait(false);
        if (state is not null && state.UidValidity != status.UidValidity)
            throw new MailException(MailErrorKind.ServerRejected, "A pasta foi alterada no servidor. Sincronize novamente.");
        var inlineDir = Path.Combine(_paths.AttachmentCacheDirectory, message.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var remote = await session.FetchBodyAsync(message.Uid, inlineDir, ct).ConfigureAwait(false);
        var text = remote.Text;
        if (string.IsNullOrWhiteSpace(text) && remote.Html is not null) text = _html.HtmlToText(remote.Html);
        var body = new MessageBody { MessageId = message.Id, TextBody = text, HtmlBody = remote.Html, DownloadedAt = DateTimeOffset.UtcNow };
        await _messages.SaveBodyAsync(body, ComposeHelpers.MakePreview(text), remote.Attachments, ct).ConfigureAwait(false);
        return body;
    }

    public async Task<int> PrefetchBodiesAsync(Folder folder, IImapSession session, SyncOptions options, CancellationToken ct)
    {
        if (options.PrefetchBodyCount <= 0) return 0;
        var candidates = await _messages.GetWithoutBodyAsync(folder.Id, options.PrefetchBodyCount, ct).ConfigureAwait(false);
        var count = 0;
        foreach (var m in candidates.Where(m => m.Size <= options.PrefetchMaxMessageBytes))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await FetchBodyAsync(m, folder, session, ct).ConfigureAwait(false);
                count++;
            }
            catch (MailException ex) when (ex.Kind == MailErrorKind.ServerRejected)
            {
                // Message vanished meanwhile; next sync removes it.
            }
        }
        return count;
    }

    /// <summary>Replays queued offline changes in order. Operations whose UIDVALIDITY no longer matches are discarded.</summary>
    public async Task<int> ReplayPendingAsync(Account account, IImapSession session, CancellationToken ct)
    {
        var ops = await _pending.GetForAccountAsync(account.Id, ct).ConfigureAwait(false);
        if (ops.Count == 0) return 0;
        var done = 0;
        // Consecutive runs of the same operation are batched; order across runs is preserved
        // (e.g. read → unread → read on one message must end as read).
        foreach (var group in ConsecutiveRuns(ops))
        {
            var folder = await _folders.GetAsync(group.Key.FolderId, ct).ConfigureAwait(false);
            if (folder is null)
            {
                foreach (var op in group) await _pending.DeleteAsync(op.Id, ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                var status = await session.OpenFolderAsync(folder.FullName, writable: true, ct).ConfigureAwait(false);
                var valid = group.Where(o => o.UidValidity == status.UidValidity).ToList();
                foreach (var stale in group.Except(valid)) await _pending.DeleteAsync(stale.Id, ct).ConfigureAwait(false);
                var uids = valid.Select(o => o.Uid).Distinct().ToList();
                switch (group.Key.Type)
                {
                    case PendingOperationType.MarkRead: await session.SetFlagsAsync(uids, FlagKind.Seen, true, ct).ConfigureAwait(false); break;
                    case PendingOperationType.MarkUnread: await session.SetFlagsAsync(uids, FlagKind.Seen, false, ct).ConfigureAwait(false); break;
                    case PendingOperationType.Flag: await session.SetFlagsAsync(uids, FlagKind.Flagged, true, ct).ConfigureAwait(false); break;
                    case PendingOperationType.Unflag: await session.SetFlagsAsync(uids, FlagKind.Flagged, false, ct).ConfigureAwait(false); break;
                    case PendingOperationType.Move:
                        var target = group.Key.TargetFolderId is long tid ? await _folders.GetAsync(tid, ct).ConfigureAwait(false) : null;
                        if (target is not null) await session.MoveAsync(uids, target.FullName, ct).ConfigureAwait(false);
                        break;
                    case PendingOperationType.Delete:
                        await session.ExpungeAsync(uids, ct).ConfigureAwait(false);
                        break;
                }
                foreach (var op in valid) await _pending.DeleteAsync(op.Id, ct).ConfigureAwait(false);
                done += valid.Count;
            }
            catch (MailException ex) when (ex.Kind == MailErrorKind.ServerRejected)
            {
                foreach (var op in group)
                {
                    if (op.Attempts >= 4) await _pending.DeleteAsync(op.Id, ct).ConfigureAwait(false);
                    else await _pending.RecordFailureAsync(op.Id, ex.Message, ct).ConfigureAwait(false);
                }
                _log.LogWarning("Pending operation {Type} rejected by server: {Message}", group.Key.Type, ex.Message);
            }
        }
        return done;
    }

    private sealed class OpRun((long FolderId, PendingOperationType Type, long? TargetFolderId) key) : List<PendingOperation>
    {
        public (long FolderId, PendingOperationType Type, long? TargetFolderId) Key { get; } = key;
    }

    private static List<OpRun> ConsecutiveRuns(IEnumerable<PendingOperation> ops)
    {
        var runs = new List<OpRun>();
        foreach (var op in ops.OrderBy(o => o.Id))
        {
            var key = (op.FolderId, op.Type, op.TargetFolderId);
            if (runs.Count == 0 || runs[^1].Key != key) runs.Add(new OpRun(key));
            runs[^1].Add(op);
        }
        return runs;
    }
}

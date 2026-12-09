using Microsoft.Extensions.Logging;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Synchronization;

namespace SwiftMail.Infrastructure.Mail;

/// <summary>
/// Message reading and actions. Actions are applied locally first (works offline), queued as pending operations and
/// replayed on the server as soon as possible.
/// </summary>
public sealed class MessageService : IMessageService
{
    private readonly IMessageRepository _messages;
    private readonly IFolderRepository _folders;
    private readonly IAccountRepository _accounts;
    private readonly IPendingOperationRepository _pending;
    private readonly ImapSessionPool _pool;
    private readonly SyncEngine _engine;
    private readonly ISyncService _sync;
    private readonly IHtmlSanitizerService _html;
    private readonly IAppSettingsService _settings;
    private readonly AppPaths _paths;
    private readonly ILogger<MessageService> _log;

    public MessageService(IMessageRepository messages, IFolderRepository folders, IAccountRepository accounts, IPendingOperationRepository pending,
        ImapSessionPool pool, SyncEngine engine, ISyncService sync, IHtmlSanitizerService html, IAppSettingsService settings, AppPaths paths,
        ILogger<MessageService> log)
    {
        _messages = messages;
        _folders = folders;
        _accounts = accounts;
        _pending = pending;
        _pool = pool;
        _engine = engine;
        _sync = sync;
        _html = html;
        _settings = settings;
        _paths = paths;
        _log = log;
    }

    public Task<IReadOnlyList<Message>> GetMessagesAsync(long folderId, int offset, int limit, CancellationToken ct = default)
        => _messages.GetByFolderAsync(folderId, offset, limit, ct);

    public async Task<MessageContent> GetContentAsync(long messageId, bool allowRemoteImages, CancellationToken ct = default)
    {
        var message = await _messages.GetAsync(messageId, ct).ConfigureAwait(false)
            ?? throw new MailException(MailErrorKind.InvalidInput, "Mensagem não encontrada.");
        var body = await _messages.GetBodyAsync(messageId, ct).ConfigureAwait(false);
        var fromCache = body is not null;
        if (body is null)
        {
            var folder = await _folders.GetAsync(message.FolderId, ct).ConfigureAwait(false) ?? throw new MailException(MailErrorKind.InvalidInput, "Pasta não encontrada.");
            var account = await _accounts.GetAsync(message.AccountId, ct).ConfigureAwait(false) ?? throw new MailException(MailErrorKind.InvalidInput, "Conta não encontrada.");
            body = await _pool.RunAsync(account, SessionLane.Interactive, s => _engine.FetchBodyAsync(message, folder, s, ct), ct).ConfigureAwait(false);
            message.BodyDownloaded = true;
        }
        var attachments = await _messages.GetAttachmentsAsync(messageId, ct).ConfigureAwait(false);
        string? safeHtml = null;
        var blocked = false;
        if (!string.IsNullOrWhiteSpace(body.HtmlBody))
        {
            var allow = allowRemoteImages || _settings.Current.LoadRemoteImages
                        || _settings.Current.TrustedImageSenders.Contains(message.FromAddress, StringComparer.OrdinalIgnoreCase);
            var inline = await BuildInlineImagesAsync(attachments, ct).ConfigureAwait(false);
            (safeHtml, blocked) = _html.Sanitize(body.HtmlBody, allow, inline);
        }
        return new MessageContent
        {
            Message = message,
            PlainText = body.TextBody,
            SafeHtml = safeHtml,
            HasBlockedRemoteContent = blocked,
            Attachments = attachments.Where(a => !a.IsInline).ToList(),
            FromCache = fromCache,
        };
    }

    private static async Task<IReadOnlyDictionary<string, string>> BuildInlineImagesAsync(IReadOnlyList<Attachment> attachments, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in attachments.Where(a => a.IsInline && a.ContentId is not null && a.LocalPath is not null && File.Exists(a.LocalPath)))
        {
            var bytes = await File.ReadAllBytesAsync(a.LocalPath!, ct).ConfigureAwait(false);
            map[a.ContentId!] = $"data:{a.ContentType};base64,{Convert.ToBase64String(bytes)}";
        }
        return map;
    }

    public async Task SetReadAsync(IReadOnlyList<long> messageIds, bool isRead, CancellationToken ct = default)
    {
        var msgs = (await _messages.GetManyAsync(messageIds, ct).ConfigureAwait(false)).Where(m => m.IsRead != isRead).ToList();
        if (msgs.Count == 0) return;
        await _messages.SetReadAsync(msgs.Select(m => m.Id), isRead, ct).ConfigureAwait(false);
        await EnqueueAsync(msgs, isRead ? PendingOperationType.MarkRead : PendingOperationType.MarkUnread, null, ct).ConfigureAwait(false);
        await RefreshCountsAsync(msgs, ct).ConfigureAwait(false);
        Flush(msgs);
    }

    public async Task SetFlaggedAsync(IReadOnlyList<long> messageIds, bool isFlagged, CancellationToken ct = default)
    {
        var msgs = (await _messages.GetManyAsync(messageIds, ct).ConfigureAwait(false)).Where(m => m.IsFlagged != isFlagged).ToList();
        if (msgs.Count == 0) return;
        await _messages.SetFlaggedAsync(msgs.Select(m => m.Id), isFlagged, ct).ConfigureAwait(false);
        await EnqueueAsync(msgs, isFlagged ? PendingOperationType.Flag : PendingOperationType.Unflag, null, ct).ConfigureAwait(false);
        Flush(msgs);
    }

    public async Task DeleteAsync(IReadOnlyList<long> messageIds, CancellationToken ct = default)
    {
        var msgs = await _messages.GetManyAsync(messageIds, ct).ConfigureAwait(false);
        foreach (var byAccount in msgs.GroupBy(m => m.AccountId))
        {
            var trash = await _folders.GetSpecialAsync(byAccount.Key, SpecialFolder.Trash, ct).ConfigureAwait(false);
            var toTrash = byAccount.Where(m => trash is not null && m.FolderId != trash.Id).ToList();
            var permanent = byAccount.Except(toTrash).ToList();
            if (toTrash.Count > 0) await EnqueueAsync(toTrash, PendingOperationType.Move, trash!.Id, ct).ConfigureAwait(false);
            if (permanent.Count > 0) await EnqueueAsync(permanent, PendingOperationType.Delete, null, ct).ConfigureAwait(false);
        }
        await RemoveLocallyAsync(msgs, ct).ConfigureAwait(false);
        Flush(msgs, resyncTargets: true);
    }

    public async Task ArchiveAsync(IReadOnlyList<long> messageIds, CancellationToken ct = default)
    {
        var msgs = await _messages.GetManyAsync(messageIds, ct).ConfigureAwait(false);
        foreach (var byAccount in msgs.GroupBy(m => m.AccountId))
        {
            var archive = await _folders.GetSpecialAsync(byAccount.Key, SpecialFolder.Archive, ct).ConfigureAwait(false)
                          ?? await _folders.GetSpecialAsync(byAccount.Key, SpecialFolder.All, ct).ConfigureAwait(false)
                          ?? throw new MailException(MailErrorKind.InvalidInput, "Esta conta não possui uma pasta de arquivo. Use \"Mover para\" para escolher uma pasta.");
            var movable = byAccount.Where(m => m.FolderId != archive.Id).ToList();
            await EnqueueAsync(movable, PendingOperationType.Move, archive.Id, ct).ConfigureAwait(false);
            await RemoveLocallyAsync(movable, ct).ConfigureAwait(false);
        }
        Flush(msgs, resyncTargets: true);
    }

    public async Task MoveAsync(IReadOnlyList<long> messageIds, long targetFolderId, CancellationToken ct = default)
    {
        var target = await _folders.GetAsync(targetFolderId, ct).ConfigureAwait(false) ?? throw new MailException(MailErrorKind.InvalidInput, "Pasta de destino não encontrada.");
        var msgs = (await _messages.GetManyAsync(messageIds, ct).ConfigureAwait(false)).Where(m => m.FolderId != targetFolderId).ToList();
        if (msgs.Any(m => m.AccountId != target.AccountId))
            throw new MailException(MailErrorKind.InvalidInput, "Mensagens só podem ser movidas para pastas da mesma conta.");
        await EnqueueAsync(msgs, PendingOperationType.Move, targetFolderId, ct).ConfigureAwait(false);
        await RemoveLocallyAsync(msgs, ct).ConfigureAwait(false);
        Flush(msgs, resyncTargets: true);
    }

    private async Task RemoveLocallyAsync(IReadOnlyCollection<Message> msgs, CancellationToken ct)
    {
        if (msgs.Count == 0) return;
        await _messages.DeleteAsync(msgs.Select(m => m.Id), ct).ConfigureAwait(false);
        foreach (var m in msgs)
        {
            var dir = Path.Combine(_paths.AttachmentCacheDirectory, m.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
        }
        await RefreshCountsAsync(msgs, ct).ConfigureAwait(false);
    }

    private async Task RefreshCountsAsync(IEnumerable<Message> msgs, CancellationToken ct)
    {
        foreach (var folderId in msgs.Select(m => m.FolderId).Distinct()) await _folders.RefreshCountsAsync(folderId, ct).ConfigureAwait(false);
    }

    private async Task EnqueueAsync(IEnumerable<Message> msgs, PendingOperationType type, long? target, CancellationToken ct)
    {
        foreach (var m in msgs)
        {
            var state = await _folders.GetSyncStateAsync(m.FolderId, ct).ConfigureAwait(false);
            if (state is null) continue;
            await _pending.AddAsync(new PendingOperation
            {
                AccountId = m.AccountId,
                FolderId = m.FolderId,
                Uid = m.Uid,
                UidValidity = state.UidValidity,
                Type = type,
                TargetFolderId = target,
            }, ct).ConfigureAwait(false);
        }
    }

    private void Flush(IEnumerable<Message> msgs, bool resyncTargets = false)
    {
        foreach (var accountId in msgs.Select(m => m.AccountId).Distinct())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _sync.FlushPendingAsync(accountId).ConfigureAwait(false);
                    if (resyncTargets) await _sync.SyncAccountAsync(accountId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogInformation("Background flush for account {AccountId} deferred: {Type}", accountId, ex.GetType().Name);
                }
            });
        }
    }

    public async Task<string> GetAttachmentFileAsync(long attachmentId, CancellationToken ct = default)
    {
        var att = await _messages.GetAttachmentAsync(attachmentId, ct).ConfigureAwait(false) ?? throw new MailException(MailErrorKind.InvalidInput, "Anexo não encontrado.");
        if (att.LocalPath is not null && File.Exists(att.LocalPath)) return att.LocalPath;
        var message = await _messages.GetAsync(att.MessageId, ct).ConfigureAwait(false) ?? throw new MailException(MailErrorKind.InvalidInput, "Mensagem não encontrada.");
        var folder = await _folders.GetAsync(message.FolderId, ct).ConfigureAwait(false) ?? throw new MailException(MailErrorKind.InvalidInput, "Pasta não encontrada.");
        var account = await _accounts.GetAsync(message.AccountId, ct).ConfigureAwait(false) ?? throw new MailException(MailErrorKind.InvalidInput, "Conta não encontrada.");

        var dir = Path.Combine(_paths.AttachmentCacheDirectory, message.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, AttachmentPolicy.SafeFileName(att.FileName));
        if (!AttachmentPolicy.IsInsideDirectory(_paths.AttachmentCacheDirectory, path))
            throw new MailException(MailErrorKind.InvalidInput, "Nome de anexo inválido.");
        var temp = path + ".part";
        try
        {
            await _pool.RunAsync(account, SessionLane.Interactive, async s =>
            {
                await s.OpenFolderAsync(folder.FullName, false, ct).ConfigureAwait(false);
                await using var fs = File.Create(temp);
                await s.DownloadPartAsync(message.Uid, att.PartSpecifier, fs, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
        await _messages.SetAttachmentLocalPathAsync(att.Id, path, ct).ConfigureAwait(false);
        TrimAttachmentCache();
        return path;
    }

    public async Task SaveAttachmentAsync(long attachmentId, string destinationPath, CancellationToken ct = default)
    {
        if (!Path.IsPathFullyQualified(destinationPath)) throw new MailException(MailErrorKind.InvalidInput, "Caminho de destino inválido.");
        var source = await GetAttachmentFileAsync(attachmentId, ct).ConfigureAwait(false);
        await using var input = File.OpenRead(source);
        await using var output = File.Create(destinationPath);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
    }

    private void TrimAttachmentCache()
    {
        try
        {
            var limit = _settings.Current.MaxAttachmentCacheMb * 1024L * 1024L;
            var dir = new DirectoryInfo(_paths.AttachmentCacheDirectory);
            if (!dir.Exists) return;
            var files = dir.EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.LastAccessTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            foreach (var f in files)
            {
                if (total <= limit) break;
                total -= f.Length;
                try { f.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException ex)
        {
            _log.LogInformation("Attachment cache trim skipped: {Message}", ex.Message);
        }
    }
}

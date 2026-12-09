using Microsoft.Extensions.Logging;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Smtp;
using SwiftMail.Infrastructure.Synchronization;

namespace SwiftMail.Infrastructure.Mail;

public sealed class ComposeService : IComposeService
{
    private readonly IAccountRepository _accounts;
    private readonly IMessageRepository _messages;
    private readonly IFolderRepository _folders;
    private readonly IDraftRepository _drafts;
    private readonly IMessageService _messageService;
    private readonly MimeMessageBuilder _builder;
    private readonly SmtpMailSender _smtp;
    private readonly ImapSessionPool _pool;
    private readonly DraftSynchronizer _draftSync;
    private readonly ISyncService _sync;
    private readonly AppPaths _paths;
    private readonly ILogger<ComposeService> _log;

    public ComposeService(IAccountRepository accounts, IMessageRepository messages, IFolderRepository folders, IDraftRepository drafts,
        IMessageService messageService, MimeMessageBuilder builder, SmtpMailSender smtp, ImapSessionPool pool, DraftSynchronizer draftSync,
        ISyncService sync, AppPaths paths, ILogger<ComposeService> log)
    {
        _accounts = accounts;
        _messages = messages;
        _folders = folders;
        _drafts = drafts;
        _messageService = messageService;
        _builder = builder;
        _smtp = smtp;
        _pool = pool;
        _draftSync = draftSync;
        _sync = sync;
        _paths = paths;
        _log = log;
    }

    private string DraftAttachmentDirectory(Draft d) => Path.Combine(_paths.DataDirectory, "drafts", d.DraftKey);

    public async Task<Draft> CreateDraftAsync(ComposeMode mode, long? sourceMessageId, long? accountId, CancellationToken ct = default)
    {
        Message? source = null;
        if (mode != ComposeMode.New)
        {
            if (sourceMessageId is null) throw new ArgumentException("Source message required.", nameof(sourceMessageId));
            source = await _messages.GetAsync(sourceMessageId.Value, ct).ConfigureAwait(false) ?? throw new MailException(MailErrorKind.InvalidInput, "Mensagem original não encontrada.");
        }
        var all = await _accounts.GetAllAsync(ct).ConfigureAwait(false);
        if (all.Count == 0) throw new MailException(MailErrorKind.InvalidInput, "Adicione uma conta de e-mail antes de escrever mensagens.");
        var account = (source is not null ? all.FirstOrDefault(a => a.Id == source.AccountId) : null)
                      ?? all.FirstOrDefault(a => a.Id == accountId) ?? all.FirstOrDefault(a => a.IsDefault) ?? all[0];

        var draft = new Draft { AccountId = account.Id, Mode = mode, SourceMessageId = sourceMessageId };
        var signature = string.IsNullOrWhiteSpace(account.Signature) ? "" : "\n\n-- \n" + account.Signature;
        if (source is null)
        {
            draft.Body = signature;
            return draft;
        }

        MessageContent? content = null;
        try { content = await _messageService.GetContentAsync(source.Id, false, ct).ConfigureAwait(false); }
        catch (MailException ex) { _log.LogInformation("Original body unavailable for compose ({Kind})", ex.Kind); }
        var originalText = content?.PlainText ?? "";

        switch (mode)
        {
            case ComposeMode.Reply:
            case ComposeMode.ReplyAll:
                var (to, cc) = ComposeHelpers.ReplyRecipients(source, all.Select(a => a.EmailAddress), mode == ComposeMode.ReplyAll);
                draft.To = to;
                draft.Cc = cc;
                draft.Subject = ComposeHelpers.ReplySubject(source.Subject);
                draft.InReplyTo = ComposeHelpers.NormalizeMessageId(source.MessageIdHeader);
                draft.References = ComposeHelpers.BuildReferences(source);
                draft.Body = signature + ComposeHelpers.QuoteForReplyText(source, originalText);
                break;
            case ComposeMode.Forward:
                draft.Subject = ComposeHelpers.ForwardSubject(source.Subject);
                draft.Body = signature + ComposeHelpers.ForwardHeaderText(source) + originalText;
                await CopyAttachmentsAsync(draft, content, ct).ConfigureAwait(false);
                break;
            case ComposeMode.EditDraft:
                draft.To = source.To;
                draft.Cc = source.Cc;
                draft.Bcc = source.Bcc;
                draft.Subject = source.Subject;
                draft.Body = originalText;
                draft.InReplyTo = source.InReplyTo;
                draft.References = source.References;
                draft.RemoteUid = source.Uid;
                draft.RemoteUidValidity = (await _folders.GetSyncStateAsync(source.FolderId, ct).ConfigureAwait(false))?.UidValidity;
                draft.AccountId = source.AccountId;
                await CopyAttachmentsAsync(draft, content, ct).ConfigureAwait(false);
                var existing = (await _drafts.GetAllAsync(ct).ConfigureAwait(false))
                    .FirstOrDefault(d => d.AccountId == source.AccountId && d.RemoteUid == source.Uid && d.RemoteUidValidity == draft.RemoteUidValidity);
                if (existing is not null) return existing;
                break;
        }
        return draft;
    }

    private async Task CopyAttachmentsAsync(Draft draft, MessageContent? content, CancellationToken ct)
    {
        if (content is null) return;
        foreach (var att in content.Attachments)
        {
            try
            {
                var cached = await _messageService.GetAttachmentFileAsync(att.Id, ct).ConfigureAwait(false);
                var dir = DraftAttachmentDirectory(draft);
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, AttachmentPolicy.SafeFileName(att.FileName));
                File.Copy(cached, dest, overwrite: true);
                draft.AttachmentPaths.Add(dest);
            }
            catch (MailException ex)
            {
                _log.LogInformation("Attachment could not be copied to draft ({Kind})", ex.Kind);
            }
        }
    }

    public async Task<DraftSaveResult> SaveDraftAsync(Draft draft, bool uploadToServer, CancellationToken ct = default)
    {
        draft.Revision++;
        draft.RemoteDirty = true;
        await _drafts.SaveAsync(draft, ct).ConfigureAwait(false);
        if (!uploadToServer) return new DraftSaveResult(true, false, false, "Rascunho salvo localmente.");
        var account = await _accounts.GetAsync(draft.AccountId, ct).ConfigureAwait(false);
        if (account is null) return new DraftSaveResult(true, false, false, "Rascunho salvo localmente.");
        try
        {
            var result = await _pool.RunAsync(account, SessionLane.Interactive, s => _draftSync.UploadAsync(account, draft, s, ct), ct).ConfigureAwait(false);
            _ = RefreshDraftsFolderAsync(account.Id);
            return new DraftSaveResult(true, result.Uploaded, result.Conflict, result.Message);
        }
        catch (MailException ex)
        {
            _log.LogInformation("Draft kept locally; server upload failed ({Kind})", ex.Kind);
            return new DraftSaveResult(true, false, false, "Rascunho salvo localmente. Será enviado ao servidor quando a conexão voltar.");
        }
    }

    private async Task RefreshDraftsFolderAsync(long accountId)
    {
        try
        {
            var folder = await _folders.GetSpecialAsync(accountId, SpecialFolder.Drafts).ConfigureAwait(false);
            if (folder is not null) await _sync.SyncFolderAsync(folder.Id).ConfigureAwait(false);
        }
        catch (Exception ex) { _log.LogInformation("Drafts folder refresh deferred: {Type}", ex.GetType().Name); }
    }

    public async Task SendAsync(Draft draft, IProgress<SendProgress>? progress, CancellationToken ct = default)
    {
        var account = await _accounts.GetAsync(draft.AccountId, ct).ConfigureAwait(false) ?? throw new MailException(MailErrorKind.InvalidInput, "Selecione a conta remetente.");
        progress?.Report(new SendProgress(SendState.Preparing, "Preparando mensagem…"));
        var mime = _builder.Build(new OutgoingMessage
        {
            Account = account,
            To = draft.To,
            Cc = draft.Cc,
            Bcc = draft.Bcc,
            Subject = draft.Subject,
            Body = draft.Body,
            IsHtml = draft.IsHtml,
            AttachmentPaths = draft.AttachmentPaths,
            InReplyTo = draft.InReplyTo,
            References = draft.References,
        });

        // Keep the content safe locally before touching the network.
        draft.RemoteDirty = draft.RemoteUid is null ? false : draft.RemoteDirty;
        await _drafts.SaveAsync(draft, ct).ConfigureAwait(false);

        await _smtp.SendMimeAsync(account, mime, progress, ct).ConfigureAwait(false);

        // From here on the message is sent: post-processing failures must not report a send failure.
        try
        {
            await _pool.RunAsync(account, SessionLane.Interactive, async s =>
            {
                if (!account.ServerSavesSentCopy)
                {
                    var sent = await _folders.GetSpecialAsync(account.Id, SpecialFolder.Sent, ct).ConfigureAwait(false);
                    if (sent is not null)
                    {
                        mime.Bcc.Clear(); // Bcc must not be visible in the stored copy
                        await s.AppendAsync(sent.FullName, mime, seen: true, draft: false, ct).ConfigureAwait(false);
                    }
                }
                if (draft.RemoteUid is not null) await _draftSync.DeleteRemoteAsync(account, draft, s, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (MailException ex)
        {
            _log.LogWarning("Message sent but post-send IMAP update failed ({Kind})", ex.Kind);
        }

        if (draft.SourceMessageId is long sourceId && draft.Mode is ComposeMode.Reply or ComposeMode.ReplyAll)
            _log.LogDebug("Reply sent for message {MessageId}", sourceId);

        if (draft.Id != 0) await _drafts.DeleteAsync(draft.Id, ct).ConfigureAwait(false);
        DeleteDraftFiles(draft);
        _ = Task.Run(() => _sync.SyncAccountAsync(account.Id));
    }

    public async Task DeleteDraftAsync(Draft draft, CancellationToken ct = default)
    {
        if (draft.Id != 0) await _drafts.DeleteAsync(draft.Id, ct).ConfigureAwait(false);
        DeleteDraftFiles(draft);
        if (draft.RemoteUid is null) return;
        var account = await _accounts.GetAsync(draft.AccountId, ct).ConfigureAwait(false);
        if (account is null) return;
        try
        {
            await _pool.RunAsync(account, SessionLane.Interactive, s => _draftSync.DeleteRemoteAsync(account, draft, s, ct), ct).ConfigureAwait(false);
            _ = RefreshDraftsFolderAsync(account.Id);
        }
        catch (MailException ex)
        {
            _log.LogInformation("Remote draft deletion deferred ({Kind})", ex.Kind);
        }
    }

    private void DeleteDraftFiles(Draft draft)
    {
        var dir = DraftAttachmentDirectory(draft);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public Task<IReadOnlyList<Draft>> GetLocalDraftsAsync(CancellationToken ct = default) => _drafts.GetAllAsync(ct);
}

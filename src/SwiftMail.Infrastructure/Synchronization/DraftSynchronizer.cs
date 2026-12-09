using Microsoft.Extensions.Logging;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;

namespace SwiftMail.Infrastructure.Synchronization;

public sealed record DraftUploadResult(bool Uploaded, bool Conflict, string Message);

/// <summary>
/// Mirrors local drafts into the server Drafts folder. Each draft carries X-SwiftMail-Draft-Id; if the server copy we
/// last wrote was changed or removed by another device, both versions are kept instead of overwriting anything.
/// </summary>
public sealed class DraftSynchronizer(IFolderRepository folders, IDraftRepository drafts, MimeMessageBuilder builder,
    ILogger<DraftSynchronizer> log)
{
    public async Task<DraftUploadResult> UploadAsync(Account account, Draft draft, IImapSession session, CancellationToken ct)
    {
        var draftsFolder = await folders.GetSpecialAsync(account.Id, SpecialFolder.Drafts, ct).ConfigureAwait(false);
        if (draftsFolder is null) return new DraftUploadResult(false, false, "A conta não possui pasta de rascunhos no servidor; rascunho salvo apenas localmente.");

        var status = await session.OpenFolderAsync(draftsFolder.FullName, writable: true, ct).ConfigureAwait(false);
        var conflict = false;
        var message = "Rascunho salvo no servidor.";
        var toRemove = new List<uint>();

        if (draft.RemoteUid is uint remoteUid && draft.RemoteUidValidity == status.UidValidity)
        {
            var copies = await session.SearchHeaderAsync(MimeMessageBuilder.DraftIdHeader, draft.DraftKey, ct).ConfigureAwait(false);
            var ours = copies.Contains(remoteUid);
            var others = copies.Where(u => u != remoteUid).ToList();
            if (ours && others.Count == 0)
            {
                toRemove.Add(remoteUid);
            }
            else if (others.Count > 0)
            {
                // Another device saved a newer revision of this draft: keep theirs and store ours as a separate draft.
                conflict = true;
                if (ours) toRemove.Add(remoteUid);
                draft.DraftKey = Guid.NewGuid().ToString("N");
                draft.Subject = draft.Subject.StartsWith("[Conflito] ", StringComparison.Ordinal) ? draft.Subject : "[Conflito] " + draft.Subject;
                message = "Este rascunho foi alterado em outro dispositivo. As duas versões foram mantidas na pasta Rascunhos.";
            }
            else if ((await session.SearchUidsAsync(remoteUid, ct).ConfigureAwait(false)).Contains(remoteUid))
            {
                // Server draft created by another client (no SwiftMail header) that the user is editing: replace it.
                toRemove.Add(remoteUid);
            }
            else
            {
                // Our server copy disappeared (deleted or sent from another device). Keep the user's content.
                conflict = true;
                message = "A cópia deste rascunho no servidor foi removida em outro dispositivo. Uma nova cópia foi salva.";
            }
        }

        var mime = builder.Build(new OutgoingMessage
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
            DraftKey = draft.DraftKey,
            DraftRevision = draft.Revision,
        }, forDraft: true);

        var newUid = await session.AppendAsync(draftsFolder.FullName, mime, seen: true, draft: true, ct).ConfigureAwait(false);
        if (toRemove.Count > 0)
        {
            await session.OpenFolderAsync(draftsFolder.FullName, writable: true, ct).ConfigureAwait(false);
            await session.ExpungeAsync(toRemove, ct).ConfigureAwait(false);
        }
        if (newUid is null)
        {
            // Server without UIDPLUS: find our copy by header.
            await session.OpenFolderAsync(draftsFolder.FullName, writable: true, ct).ConfigureAwait(false);
            var found = await session.SearchHeaderAsync(MimeMessageBuilder.DraftIdHeader, draft.DraftKey, ct).ConfigureAwait(false);
            newUid = found.Count > 0 ? found.Max() : null;
        }
        draft.RemoteUid = newUid;
        draft.RemoteUidValidity = status.UidValidity;
        draft.RemoteDirty = false;
        await drafts.SaveAsync(draft, ct).ConfigureAwait(false);
        return new DraftUploadResult(true, conflict, message);
    }

    /// <summary>Removes the server copy (after sending or discarding).</summary>
    public async Task DeleteRemoteAsync(Account account, Draft draft, IImapSession session, CancellationToken ct)
    {
        var draftsFolder = await folders.GetSpecialAsync(account.Id, SpecialFolder.Drafts, ct).ConfigureAwait(false);
        if (draftsFolder is null || draft.RemoteUid is null) return;
        var status = await session.OpenFolderAsync(draftsFolder.FullName, writable: true, ct).ConfigureAwait(false);
        if (status.UidValidity != draft.RemoteUidValidity) return;
        var copies = await session.SearchHeaderAsync(MimeMessageBuilder.DraftIdHeader, draft.DraftKey, ct).ConfigureAwait(false);
        var targets = copies.Contains(draft.RemoteUid.Value) ? copies : copies.Append(draft.RemoteUid.Value).Distinct().ToList();
        await session.ExpungeAsync(targets.ToList(), ct).ConfigureAwait(false);
    }

    /// <summary>Uploads drafts that were saved while offline.</summary>
    public async Task PushDirtyDraftsAsync(Account account, IImapSession session, CancellationToken ct)
    {
        foreach (var draft in (await drafts.GetAllAsync(ct).ConfigureAwait(false)).Where(d => d.AccountId == account.Id && d.RemoteDirty))
        {
            try
            {
                await UploadAsync(account, draft, session, ct).ConfigureAwait(false);
            }
            catch (MailException ex) when (ex.Kind is MailErrorKind.ServerRejected or MailErrorKind.InvalidInput)
            {
                log.LogInformation("Draft upload skipped: {Kind}", ex.Kind);
            }
        }
    }
}

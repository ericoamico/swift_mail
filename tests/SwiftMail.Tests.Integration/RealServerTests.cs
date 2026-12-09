using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Smtp;
using SwiftMail.Infrastructure.Synchronization;

namespace SwiftMail.Tests.Integration;

/// <summary>
/// End-to-end tests against real Dovecot (IMAP) and Postfix (SMTP) servers running locally with TLS certificates from
/// a test CA (see tests/integration/setup-mail-servers.sh). Certificate validation is fully enabled.
/// </summary>
[Collection("mail-servers")]
public class RealServerTests
{
    private static MailServerSettings S => MailServerSettings.Current!;
    private static readonly SyncOptions Options = new() { InitialSyncCount = 500, PrefetchBodyCount = 0 };

    private static SmtpMailSender Sender(MailTestContext ctx) =>
        new(ctx.Credentials, new MimeMessageBuilder(new HtmlSanitizerService()), NullLogger<SmtpMailSender>.Instance);

    private static SyncEngine Engine(MailTestContext ctx) => new(new FolderRepository(ctx.Data.Db), new MessageRepository(ctx.Data.Db),
        new PendingOperationRepository(ctx.Data.Db), new HtmlSanitizerService(), ctx.Data.Paths, NullLogger<SyncEngine>.Instance);

    private static string Unique(string prefix) => $"{prefix} {Guid.NewGuid():N}";

    /// <summary>Waits until the INBOX of the session's account has a message whose subject matches (LMTP delivery is asynchronous).</summary>
    private static async Task<uint> WaitForSubjectAsync(IImapSession s, string folder, string subject)
    {
        for (var i = 0; i < 60; i++)
        {
            await s.OpenFolderAsync(folder, false, default);
            var hits = await s.SearchAsync(new SearchCriteria { Subject = subject }, default);
            if (hits.Count > 0) return hits.Max();
            await Task.Delay(250);
        }
        throw new TimeoutException($"Mensagem '{subject}' não chegou.");
    }

    [MailServerFact]
    public async Task Imap_ImplicitTls_AndStartTls_ConnectWithCertificateValidation()
    {
        foreach (var security in new[] { ConnectionSecurity.SslOnConnect, ConnectionSecurity.StartTls })
        {
            await using var ctx = await MailTestContext.CreateAsync();
            var account = await ctx.AddAccountAsync(S.User1, S.Pass1, imapSecurity: security);
            await using var s = await ctx.Factory.ConnectAsync(account, default);
            Assert.True(s.IsConnected);
            var folders = await s.ListFoldersAsync(default);
            Assert.Contains(folders, f => f.FullName == "INBOX");
            Assert.Contains(folders, f => f.AttributeRole == SpecialFolder.Sent);
            Assert.Contains(folders, f => f.AttributeRole == SpecialFolder.Drafts);
            Assert.Contains(folders, f => f.AttributeRole == SpecialFolder.Trash);
            Assert.Contains(folders, f => f.AttributeRole == SpecialFolder.Archive);
        }
    }

    [MailServerFact]
    public async Task WrongPassword_IsReportedAsAuthenticationFailure()
    {
        await using var ctx = await MailTestContext.CreateAsync();
        var account = await ctx.AddAccountAsync(S.User1, "senha-errada");
        var ex = await Assert.ThrowsAsync<MailException>(() => ctx.Factory.ConnectAsync(account, default));
        Assert.Equal(MailErrorKind.AuthenticationFailed, ex.Kind);
        Assert.DoesNotContain("senha-errada", ex.Message);
    }

    [MailServerFact]
    public async Task Send_ThenSync_ReadBody_DownloadAttachmentOnDemand()
    {
        await using var ctx = await MailTestContext.CreateAsync();
        var alice = await ctx.AddAccountAsync(S.User1, S.Pass1, smtpSecurity: ConnectionSecurity.StartTls);
        var bob = await ctx.AddAccountAsync(S.User2, S.Pass2);
        var subject = Unique("Relatório");
        var attachment = Path.Combine(ctx.Data.Directory, "dados.csv");
        var payload = string.Join("\n", Enumerable.Range(0, 2000).Select(i => $"{i};valor {i}"));
        await File.WriteAllTextAsync(attachment, payload);

        var states = new List<SendState>();
        await Sender(ctx).SendAsync(new OutgoingMessage
        {
            Account = alice, To = S.User2, Cc = S.User1, Subject = subject, Body = "Olá Bob,\nsegue o relatório.", AttachmentPaths = new[] { attachment },
        }, new InlineProgress<SendProgress>(p => states.Add(p.State)));
        Assert.Equal(new[] { SendState.Preparing, SendState.Connecting, SendState.Sending, SendState.Sent }, states);

        var engine = Engine(ctx);
        await using var s = await ctx.Factory.ConnectAsync(bob, default);
        await WaitForSubjectAsync(s, "INBOX", subject);
        var folders = await engine.SyncFolderListAsync(bob, s, default);
        var inbox = folders.Single(f => f.SpecialUse == SpecialFolder.Inbox);
        Assert.Equal(SpecialFolder.Sent, folders.Single(f => f.FullName == "Sent").SpecialUse);
        await engine.SyncFolderAsync(bob, inbox, s, Options, default);

        var repo = new MessageRepository(ctx.Data.Db);
        var msg = (await repo.GetByFolderAsync(inbox.Id, 0, 500)).Single(m => m.Subject == subject);
        Assert.True(msg.HasAttachments);
        Assert.False(msg.IsRead);
        Assert.Contains(S.User1, msg.Cc);

        var body = await engine.FetchBodyAsync(msg, inbox, s, default);
        Assert.Contains("segue o relatório", body.TextBody);
        var att = Assert.Single(await repo.GetAttachmentsAsync(msg.Id));
        Assert.Equal("dados.csv", att.FileName);
        Assert.Null(att.LocalPath); // not downloaded with the body

        using var ms = new MemoryStream();
        await s.OpenFolderAsync(inbox.FullName, false, default);
        await s.DownloadPartAsync(msg.Uid, att.PartSpecifier, ms, default);
        Assert.Equal(payload, System.Text.Encoding.UTF8.GetString(ms.ToArray()));

        // Previewing (body + attachment download) must not mark the message as read on the server: only opening it does.
        var flags = Assert.Single(await s.FetchFlagsAsync(new[] { msg.Uid }, null, default));
        Assert.False(flags.Seen);
        Assert.False((await repo.GetByFolderAsync(inbox.Id, 0, 500)).Single(m => m.Id == msg.Id).IsRead);
    }

    [MailServerFact]
    public async Task Smtp_ImplicitTls_Works_AndWrongPasswordFailsBeforeSending()
    {
        await using var ctx = await MailTestContext.CreateAsync();
        var alice = await ctx.AddAccountAsync(S.User1, S.Pass1, smtpSecurity: ConnectionSecurity.SslOnConnect);
        await Sender(ctx).SendAsync(new OutgoingMessage { Account = alice, To = S.User1, Subject = Unique("SMTPS"), Body = "ok" }, null);

        await using var ctx2 = await MailTestContext.CreateAsync();
        var wrong = await ctx2.AddAccountAsync(S.User1, "errada", smtpSecurity: ConnectionSecurity.SslOnConnect);
        var states = new List<SendState>();
        var ex = await Assert.ThrowsAsync<MailException>(() => Sender(ctx2).SendAsync(
            new OutgoingMessage { Account = wrong, To = S.User1, Subject = "não deve chegar", Body = "x" }, new InlineProgress<SendProgress>(p => states.Add(p.State))));
        Assert.Equal(MailErrorKind.AuthenticationFailed, ex.Kind);
        Assert.DoesNotContain(SendState.Sent, states);
    }

    [MailServerFact]
    public async Task Flags_Move_Expunge_And_IncrementalSync_RoundTrip()
    {
        await using var ctx = await MailTestContext.CreateAsync();
        var alice = await ctx.AddAccountAsync(S.User1, S.Pass1);
        var subject = Unique("Flags");
        await Sender(ctx).SendAsync(new OutgoingMessage { Account = alice, To = S.User1, Subject = subject, Body = "teste de flags" }, null);

        var engine = Engine(ctx);
        var repo = new MessageRepository(ctx.Data.Db);
        var pending = new PendingOperationRepository(ctx.Data.Db);
        await using var s = await ctx.Factory.ConnectAsync(alice, default);
        var uid = await WaitForSubjectAsync(s, "INBOX", subject);
        var folders = await engine.SyncFolderListAsync(alice, s, default);
        var inbox = folders.Single(f => f.SpecialUse == SpecialFolder.Inbox);
        var archive = folders.Single(f => f.SpecialUse == SpecialFolder.Archive);
        await engine.SyncFolderAsync(alice, inbox, s, Options, default);
        var state = (await new FolderRepository(ctx.Data.Db).GetSyncStateAsync(inbox.Id))!;
        Assert.True(state.UidValidity > 0);
        Assert.True(state.UidNext > uid);

        // Change made by "another client": flag on the server, picked up by incremental sync.
        await s.OpenFolderAsync("INBOX", true, default);
        await s.SetFlagsAsync(new[] { uid }, FlagKind.Flagged, true, default);
        await engine.SyncFolderAsync(alice, inbox, s, Options, default);
        Assert.True((await repo.GetByUidAsync(inbox.Id, uid))!.IsFlagged);

        // Offline-first local change replayed to the server.
        await pending.AddAsync(new PendingOperation { AccountId = alice.Id, FolderId = inbox.Id, Uid = uid, UidValidity = state.UidValidity, Type = PendingOperationType.MarkRead, CreatedAt = DateTimeOffset.UtcNow });
        await pending.AddAsync(new PendingOperation { AccountId = alice.Id, FolderId = inbox.Id, Uid = uid, UidValidity = state.UidValidity, Type = PendingOperationType.Move, TargetFolderId = archive.Id, CreatedAt = DateTimeOffset.UtcNow });
        Assert.Equal(2, await engine.ReplayPendingAsync(alice, s, default));

        await engine.SyncFolderAsync(alice, inbox, s, Options, default);
        Assert.Null(await repo.GetByUidAsync(inbox.Id, uid));
        await engine.SyncFolderAsync(alice, archive, s, Options, default);
        var archived = (await repo.GetByFolderAsync(archive.Id, 0, 500)).Single(m => m.Subject == subject);
        Assert.True(archived.IsRead);
        Assert.True(archived.IsFlagged);

        // Permanent delete only removes that UID.
        await s.OpenFolderAsync(archive.FullName, true, default);
        await s.ExpungeAsync(new[] { archived.Uid }, default);
        await engine.SyncFolderAsync(alice, archive, s, Options, default);
        Assert.DoesNotContain(await repo.GetByFolderAsync(archive.Id, 0, 500), m => m.Subject == subject);
    }

    [MailServerFact]
    public async Task Idle_IsWokenByNewMail()
    {
        await using var ctx = await MailTestContext.CreateAsync();
        var bob = await ctx.AddAccountAsync(S.User2, S.Pass2);
        await using var s = await ctx.Factory.ConnectAsync(bob, default);
        Assert.True(s.SupportsIdle);
        await s.OpenFolderAsync("INBOX", false, default);
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var idle = s.IdleAsync(done.Token, default);
        await Task.Delay(500);
        var alice = await ctx.AddAccountAsync(S.User1, S.Pass1);
        await Sender(ctx).SendAsync(new OutgoingMessage { Account = alice, To = S.User2, Subject = Unique("IDLE"), Body = "acorda" }, null);
        Assert.True(await idle);
        Assert.False(done.IsCancellationRequested);
    }

    [MailServerFact]
    public async Task RemoteSearch_FindsMessagesOutsideTheLocalWindow()
    {
        await using var ctx = await MailTestContext.CreateAsync();
        var alice = await ctx.AddAccountAsync(S.User1, S.Pass1);
        var token = Guid.NewGuid().ToString("N")[..12];
        await Sender(ctx).SendAsync(new OutgoingMessage { Account = alice, To = S.User1, Subject = $"Busca {token}", Body = $"palavra-chave {token}" }, null);
        await using var s = await ctx.Factory.ConnectAsync(alice, default);
        await WaitForSubjectAsync(s, "INBOX", token);
        await s.OpenFolderAsync("INBOX", false, default);
        Assert.NotEmpty(await s.SearchAsync(new SearchCriteria { Body = token }, default));
        Assert.NotEmpty(await s.SearchAsync(new SearchCriteria { From = S.User1, Subject = token }, default));
        Assert.Empty(await s.SearchAsync(new SearchCriteria { Subject = "inexistente-" + token }, default));
    }

    [MailServerFact]
    public async Task Drafts_AreSyncedToServer_WithConflictProtection()
    {
        await using var ctx = await MailTestContext.CreateAsync();
        var alice = await ctx.AddAccountAsync(S.User1, S.Pass1);
        await using var s = await ctx.Factory.ConnectAsync(alice, default);
        await Engine(ctx).SyncFolderListAsync(alice, s, default);
        var drafts = new DraftRepository(ctx.Data.Db);
        var sync = new DraftSynchronizer(new FolderRepository(ctx.Data.Db), drafts, new MimeMessageBuilder(new HtmlSanitizerService()), NullLogger<DraftSynchronizer>.Instance);

        var draft = new Draft { AccountId = alice.Id, To = S.User2, Subject = Unique("Rascunho"), Body = "v1" };
        await sync.UploadAsync(alice, draft, s, default);
        draft.Body = "v2";
        draft.Revision++;
        var r = await sync.UploadAsync(alice, draft, s, default);
        Assert.False(r.Conflict);

        await s.OpenFolderAsync("Drafts", false, default);
        var copies = await s.SearchHeaderAsync(MimeMessageBuilder.DraftIdHeader, draft.DraftKey, default);
        var uid = Assert.Single(copies);
        var mime = await s.GetMessageAsync(uid, default);
        Assert.Equal("v2", mime.TextBody.Trim());

        // Another device writes a revision of the same draft.
        var other = new MimeMessage();
        other.From.Add(MailboxAddress.Parse(S.User1));
        other.Subject = draft.Subject;
        other.Headers.Add(MimeMessageBuilder.DraftIdHeader, draft.DraftKey);
        other.Body = new TextPart("plain") { Text = "versão do outro dispositivo" };
        await s.AppendAsync("Drafts", other, true, true, default);

        draft.Body = "v3 local";
        r = await sync.UploadAsync(alice, draft, s, default);
        Assert.True(r.Conflict);
        await s.OpenFolderAsync("Drafts", false, default);
        var all = await s.SearchAsync(new SearchCriteria { Subject = draft.Subject.Replace("[Conflito] ", "") }, default);
        Assert.Equal(2, all.Count);

        await sync.DeleteRemoteAsync(alice, draft, s, default);
    }
}

[CollectionDefinition("mail-servers", DisableParallelization = true)]
public class MailServerCollection;

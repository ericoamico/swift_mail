using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Mail;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Synchronization;
using SwiftMail.Tests.Unit.Fakes;

namespace SwiftMail.Tests.Unit;

public class MessageServiceTests : IAsyncLifetime
{
    private sealed class NoopSync : ISyncService
    {
        public int Flushes;
        public event EventHandler<AccountStatus>? AccountStatusChanged { add { } remove { } }
        public event EventHandler<NewMailEventArgs>? NewMail { add { } remove { } }
        public event EventHandler<FolderChangedEventArgs>? FolderChanged { add { } remove { } }
        public void Start() { }
        public Task StopAsync() => Task.CompletedTask;
        public Task SyncAccountAsync(long accountId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SyncAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SyncFolderAsync(long folderId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> LoadOlderAsync(long folderId, int count, CancellationToken ct = default) => Task.FromResult(0);
        public AccountStatus GetStatus(long accountId) => new() { AccountId = accountId };
        public Task FlushPendingAsync(long accountId, CancellationToken ct = default) { Interlocked.Increment(ref Flushes); return Task.CompletedTask; }
        public Task ReloadAccountsAsync() => Task.CompletedTask;
    }

    private TestDatabase _t = null!;
    private MessageService _svc = null!;
    private MessageRepository _messages = null!;
    private PendingOperationRepository _pending = null!;
    private Account _account = null!;
    private Folder _inbox = null!, _trash = null!;
    private readonly FakeImapServer _server = new();
    private SyncEngine _engine = null!;
    private AppSettingsService _settings = null!;

    public async Task InitializeAsync()
    {
        _t = await TestDatabase.CreateAsync();
        _account = await _t.AddAccountAsync();
        _server.AddMailbox("INBOX", SpecialFolder.Inbox);
        _server.AddMailbox("Lixeira", SpecialFolder.Trash);
        var folders = new FolderRepository(_t.Db);
        _messages = new MessageRepository(_t.Db);
        _pending = new PendingOperationRepository(_t.Db);
        _engine = new SyncEngine(folders, _messages, _pending, new HtmlSanitizerService(), _t.Paths, NullLogger<SyncEngine>.Instance);
        var pool = new ImapSessionPool(new FakeImapSessionFactory(_server), NullLogger<ImapSessionPool>.Instance);
        _settings = new AppSettingsService(new SettingsStore(_t.Db));
        _svc = new MessageService(_messages, folders, new AccountRepository(_t.Db), _pending, pool, _engine, new NoopSync(), new HtmlSanitizerService(),
            _settings, _t.Paths, NullLogger<MessageService>.Instance);

        _server.Mailboxes["INBOX"].Add(new FakeImapServer.FakeMessage { Subject = "Um", Body = "corpo um", From = "ana@example.com" });
        _server.Mailboxes["INBOX"].Add(new FakeImapServer.FakeMessage { Subject = "Dois", Body = "corpo dois" });
        await using var s = new FakeImapSession(_server);
        var list = await _engine.SyncFolderListAsync(_account, s, default);
        _inbox = list.Single(f => f.FullName == "INBOX");
        _trash = list.Single(f => f.FullName == "Lixeira");
        await _engine.SyncFolderAsync(_account, _inbox, s, new SyncOptions(), default);
        await _engine.SyncFolderAsync(_account, _trash, s, new SyncOptions(), default);
    }

    public async Task DisposeAsync() => await _t.DisposeAsync();

    private async Task<Message> ByUid(uint uid) => (await _messages.GetByUidAsync(_inbox.Id, uid))!;

    [Fact]
    public async Task GetContent_DownloadsBodyOnDemand_ThenServesFromCache()
    {
        var m = await ByUid(1);
        var first = await _svc.GetContentAsync(m.Id, false);
        Assert.False(first.FromCache);
        Assert.Equal("corpo um", first.PlainText);
        _server.Log.Clear();
        var second = await _svc.GetContentAsync(m.Id, false);
        Assert.True(second.FromCache);
        Assert.DoesNotContain(_server.Log, l => l.StartsWith("FETCH BODY"));
    }

    [Fact]
    public async Task MarkRead_IsLocalFirst_AndQueuedForServer()
    {
        var m = await ByUid(1);
        await _svc.SetReadAsync(new[] { m.Id }, true);
        Assert.True((await ByUid(1)).IsRead);
        var op = Assert.Single(await _pending.GetForAccountAsync(_account.Id));
        Assert.Equal(PendingOperationType.MarkRead, op.Type);

        await using var s = new FakeImapSession(_server);
        await _engine.ReplayPendingAsync(_account, s, default);
        Assert.True(_server.Mailboxes["INBOX"].Messages[1].Seen);
    }

    [Fact]
    public async Task Delete_MovesToTrash_AndDeleteInTrashIsPermanent()
    {
        var m = await ByUid(2);
        await _svc.DeleteAsync(new[] { m.Id });
        Assert.Null(await _messages.GetByUidAsync(_inbox.Id, 2));
        await using var s = new FakeImapSession(_server);
        await _engine.ReplayPendingAsync(_account, s, default);
        Assert.False(_server.Mailboxes["INBOX"].Messages.ContainsKey(2));
        Assert.Single(_server.Mailboxes["Lixeira"].Messages);

        await _engine.SyncFolderAsync(_account, _trash, s, new SyncOptions(), default);
        var inTrash = Assert.Single(await _messages.GetByFolderAsync(_trash.Id, 0, 10));
        await _svc.DeleteAsync(new[] { inTrash.Id });
        Assert.Equal(PendingOperationType.Delete, Assert.Single(await _pending.GetForAccountAsync(_account.Id)).Type);
        await _engine.ReplayPendingAsync(_account, s, default);
        Assert.Empty(_server.Mailboxes["Lixeira"].Messages);
    }

    [Fact]
    public async Task Archive_WithoutArchiveFolder_GivesClearError()
    {
        var m = await ByUid(1);
        var ex = await Assert.ThrowsAsync<MailException>(() => _svc.ArchiveAsync(new[] { m.Id }));
        Assert.Equal(MailErrorKind.InvalidInput, ex.Kind);
        Assert.NotNull(await _messages.GetByUidAsync(_inbox.Id, 1));
    }

    [Fact]
    public async Task Move_AcrossAccounts_IsRejected()
    {
        var other = await _t.AddAccountAsync("outra@example.net");
        var otherFolder = await _t.AddFolderAsync(other.Id, "INBOX", SpecialFolder.Inbox);
        var m = await ByUid(1);
        await Assert.ThrowsAsync<MailException>(() => _svc.MoveAsync(new[] { m.Id }, otherFolder.Id));
    }

    [Fact]
    public async Task SaveAttachment_RequiresAbsoluteDestination()
    {
        var ex = await Assert.ThrowsAsync<MailException>(() => _svc.SaveAttachmentAsync(1, "relativo.pdf"));
        Assert.Equal(MailErrorKind.InvalidInput, ex.Kind);
    }
}

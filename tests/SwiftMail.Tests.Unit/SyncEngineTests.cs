using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Synchronization;
using SwiftMail.Tests.Unit.Fakes;

namespace SwiftMail.Tests.Unit;

public class SyncEngineTests : IAsyncLifetime
{
    private TestDatabase _t = null!;
    private FolderRepository _folders = null!;
    private MessageRepository _messages = null!;
    private PendingOperationRepository _pending = null!;
    private SyncEngine _engine = null!;
    private Account _account = null!;
    private readonly FakeImapServer _server = new();
    private static readonly SyncOptions Options = new() { InitialSyncCount = 3, PrefetchBodyCount = 10 };

    public async Task InitializeAsync()
    {
        _t = await TestDatabase.CreateAsync();
        _folders = new FolderRepository(_t.Db);
        _messages = new MessageRepository(_t.Db);
        _pending = new PendingOperationRepository(_t.Db);
        _engine = new SyncEngine(_folders, _messages, _pending, new HtmlSanitizerService(), _t.Paths, NullLogger<SyncEngine>.Instance);
        _account = await _t.AddAccountAsync();
        _server.AddMailbox("INBOX", SpecialFolder.Inbox);
        _server.AddMailbox("Enviados");
        _server.AddMailbox("Arquivo", SpecialFolder.Archive);
    }

    public async Task DisposeAsync() => await _t.DisposeAsync();

    private void AddInbox(int count, string prefix = "Mensagem")
    {
        for (var i = 0; i < count; i++)
            _server.Mailboxes["INBOX"].Add(new FakeImapServer.FakeMessage { Subject = $"{prefix} {i}", Body = $"corpo {prefix} {i}", MessageId = $"<{prefix}-{i}@x>" });
    }

    private async Task<Folder> SyncListAndGetInboxAsync(FakeImapSession s)
    {
        var list = await _engine.SyncFolderListAsync(_account, s, default);
        return list.Single(f => f.FullName == "INBOX");
    }

    [Fact]
    public async Task FolderList_UsesSpecialUseAndNameFallback()
    {
        await using var s = new FakeImapSession(_server);
        var list = await _engine.SyncFolderListAsync(_account, s, default);
        Assert.Equal(SpecialFolder.Inbox, list.Single(f => f.FullName == "INBOX").SpecialUse);
        Assert.Equal(SpecialFolder.Sent, list.Single(f => f.FullName == "Enviados").SpecialUse);
        Assert.Equal(SpecialFolder.Archive, list.Single(f => f.FullName == "Arquivo").SpecialUse);

        _server.Mailboxes.Remove("Arquivo");
        list = await _engine.SyncFolderListAsync(_account, s, default);
        Assert.DoesNotContain(list, f => f.FullName == "Arquivo");
    }

    [Fact]
    public async Task InitialSync_FetchesOnlyNewestWindow_ThenLoadOlderExtendsIt()
    {
        AddInbox(5);
        await using var s = new FakeImapSession(_server);
        var inbox = await SyncListAndGetInboxAsync(s);

        var r = await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        Assert.True(r.WasInitialSync);
        Assert.Equal(new uint[] { 3, 4, 5 }, await _messages.GetUidsAsync(inbox.Id));
        var state = (await _folders.GetSyncStateAsync(inbox.Id))!;
        Assert.Equal(6u, state.UidNext);
        Assert.Equal(3u, state.LowestSyncedUid);
        Assert.False(state.ReachedBeginning);

        Assert.Equal(2, await _engine.LoadOlderAsync(_account, inbox, s, 10, default));
        Assert.Equal(new uint[] { 1, 2, 3, 4, 5 }, await _messages.GetUidsAsync(inbox.Id));
        Assert.True((await _folders.GetSyncStateAsync(inbox.Id))!.ReachedBeginning);
    }

    [Fact]
    public async Task IncrementalSync_FetchesOnlyFromUidNext()
    {
        AddInbox(2);
        await using var s = new FakeImapSession(_server);
        var inbox = await SyncListAndGetInboxAsync(s);
        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);

        AddInbox(2, "Nova");
        _server.Log.Clear();
        var r = await _engine.SyncFolderAsync(_account, inbox, s, Options, default);

        Assert.False(r.WasInitialSync);
        Assert.Equal(new[] { "Nova 0", "Nova 1" }, r.NewMessages.Select(m => m.Subject).ToArray());
        Assert.Contains("FETCH 2", _server.Log);
        Assert.Equal(4, (await _messages.GetUidsAsync(inbox.Id)).Count);

        // Nothing new: no summary fetch at all.
        _server.Log.Clear();
        var again = await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        Assert.Empty(again.NewMessages);
        Assert.DoesNotContain(_server.Log, l => l.StartsWith("FETCH ") && char.IsDigit(l[6]));
    }

    [Fact]
    public async Task FlagChanges_UseCondStore_AndExpungedMessagesAreRemoved()
    {
        AddInbox(3);
        await using var s = new FakeImapSession(_server);
        var inbox = await SyncListAndGetInboxAsync(s);
        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);

        _server.SetFlag("INBOX", 1, m => m.Seen = true);
        _server.Mailboxes["INBOX"].Messages.Remove(2);
        _server.Log.Clear();
        var r = await _engine.SyncFolderAsync(_account, inbox, s, Options, default);

        Assert.Equal(1, r.Removed);
        Assert.Contains(_server.Log, l => l.StartsWith("FETCH FLAGS CHANGEDSINCE"));
        Assert.True((await _messages.GetByUidAsync(inbox.Id, 1))!.IsRead);
        Assert.Null(await _messages.GetByUidAsync(inbox.Id, 2));
    }

    [Fact]
    public async Task WithoutCondStore_FetchesAllFlags()
    {
        _server.CondStore = false;
        AddInbox(2);
        await using var s = new FakeImapSession(_server);
        var inbox = await SyncListAndGetInboxAsync(s);
        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        _server.SetFlag("INBOX", 2, m => m.Flagged = true);
        _server.Log.Clear();
        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        Assert.Contains("FETCH FLAGS", _server.Log);
        Assert.True((await _messages.GetByUidAsync(inbox.Id, 2))!.IsFlagged);
    }

    [Fact]
    public async Task UidValidityChange_ResetsFolderCache()
    {
        AddInbox(2);
        await using var s = new FakeImapSession(_server);
        var inbox = await SyncListAndGetInboxAsync(s);
        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);

        // Server rebuilt the mailbox: new UIDVALIDITY, same UIDs now mean different messages.
        var mb = _server.Mailboxes["INBOX"];
        mb.Messages.Clear();
        mb.UidValidity = 2000;
        mb.UidNext = 1;
        AddInbox(1, "Reconstruída");

        var r = await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        Assert.True(r.UidValidityChanged);
        var all = await _messages.GetByFolderAsync(inbox.Id, 0, 100);
        Assert.Equal("Reconstruída 0", Assert.Single(all).Subject);
        Assert.Equal(2000u, (await _folders.GetSyncStateAsync(inbox.Id))!.UidValidity);
    }

    [Fact]
    public async Task PendingLocalChangeWinsOverServerFlags_UntilReplayed()
    {
        AddInbox(1);
        await using var s = new FakeImapSession(_server);
        var inbox = await SyncListAndGetInboxAsync(s);
        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        var msg = (await _messages.GetByUidAsync(inbox.Id, 1))!;

        // User marks as read while offline.
        await _messages.SetReadAsync(new[] { msg.Id }, true);
        await _pending.AddAsync(new PendingOperation { AccountId = _account.Id, FolderId = inbox.Id, Uid = 1, UidValidity = 1000, Type = PendingOperationType.MarkRead, CreatedAt = DateTimeOffset.UtcNow });
        _server.SetFlag("INBOX", 1, m => m.Flagged = true); // unrelated server change bumps MODSEQ

        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        Assert.True((await _messages.GetByUidAsync(inbox.Id, 1))!.IsRead);

        Assert.Equal(1, await _engine.ReplayPendingAsync(_account, s, default));
        Assert.True(_server.Mailboxes["INBOX"].Messages[1].Seen);
        Assert.Empty(await _pending.GetForAccountAsync(_account.Id));
    }

    [Fact]
    public async Task Replay_PreservesOrder_AndDropsStaleUidValidity()
    {
        AddInbox(2);
        await using var s = new FakeImapSession(_server);
        var inbox = await SyncListAndGetInboxAsync(s);
        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        PendingOperation Op(uint uid, PendingOperationType t, uint validity = 1000) =>
            new() { AccountId = _account.Id, FolderId = inbox.Id, Uid = uid, UidValidity = validity, Type = t, CreatedAt = DateTimeOffset.UtcNow };
        await _pending.AddAsync(Op(1, PendingOperationType.MarkRead));
        await _pending.AddAsync(Op(1, PendingOperationType.MarkUnread));
        await _pending.AddAsync(Op(1, PendingOperationType.MarkRead));
        await _pending.AddAsync(Op(2, PendingOperationType.Flag, validity: 999)); // from an old UIDVALIDITY

        await _engine.ReplayPendingAsync(_account, s, default);

        Assert.True(_server.Mailboxes["INBOX"].Messages[1].Seen);
        Assert.False(_server.Mailboxes["INBOX"].Messages[2].Flagged);
        Assert.Empty(await _pending.GetForAccountAsync(_account.Id));
    }

    [Fact]
    public async Task Replay_Move_UsesTargetFolder()
    {
        AddInbox(1);
        await using var s = new FakeImapSession(_server);
        var list = await _engine.SyncFolderListAsync(_account, s, default);
        var inbox = list.Single(f => f.FullName == "INBOX");
        var archive = list.Single(f => f.FullName == "Arquivo");
        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        await _pending.AddAsync(new PendingOperation { AccountId = _account.Id, FolderId = inbox.Id, Uid = 1, UidValidity = 1000, Type = PendingOperationType.Move, TargetFolderId = archive.Id, CreatedAt = DateTimeOffset.UtcNow });
        await _engine.ReplayPendingAsync(_account, s, default);
        Assert.Empty(_server.Mailboxes["INBOX"].Messages);
        Assert.Single(_server.Mailboxes["Arquivo"].Messages);
    }

    [Fact]
    public async Task BodiesArePrefetched_AndIndexedForSearch()
    {
        AddInbox(2);
        await using var s = new FakeImapSession(_server);
        var inbox = await SyncListAndGetInboxAsync(s);
        await _engine.SyncFolderAsync(_account, inbox, s, Options, default);
        Assert.Equal(2, await _engine.PrefetchBodiesAsync(inbox, s, Options, default));
        var m = (await _messages.GetByUidAsync(inbox.Id, 2))!;
        Assert.True(m.BodyDownloaded);
        Assert.Equal("corpo Mensagem 1", (await _messages.GetBodyAsync(m.Id))!.TextBody);
        Assert.Equal(0, await _engine.PrefetchBodiesAsync(inbox, s, Options, default));
    }
}

using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Synchronization;
using SwiftMail.Tests.Unit.Fakes;

namespace SwiftMail.Tests.Unit;

public class DraftSynchronizerTests : IAsyncLifetime
{
    private TestDatabase _t = null!;
    private DraftSynchronizer _sync = null!;
    private DraftRepository _drafts = null!;
    private Account _account = null!;
    private readonly FakeImapServer _server = new();

    public async Task InitializeAsync()
    {
        _t = await TestDatabase.CreateAsync();
        _account = await _t.AddAccountAsync();
        await _t.AddFolderAsync(_account.Id, "Rascunhos", SpecialFolder.Drafts);
        _server.AddMailbox("Rascunhos", SpecialFolder.Drafts);
        _drafts = new DraftRepository(_t.Db);
        _sync = new DraftSynchronizer(new FolderRepository(_t.Db), _drafts, new MimeMessageBuilder(new HtmlSanitizerService()), NullLogger<DraftSynchronizer>.Instance);
    }

    public async Task DisposeAsync() => await _t.DisposeAsync();

    private Draft NewDraft() => new() { AccountId = _account.Id, To = "ana@example.com", Subject = "Proposta", Body = "texto" };

    private FakeImapServer.Mailbox Box => _server.Mailboxes["Rascunhos"];

    [Fact]
    public async Task Save_ReplacesPreviousServerCopy()
    {
        await using var s = new FakeImapSession(_server);
        var d = NewDraft();
        await _sync.UploadAsync(_account, d, s, default);
        var firstUid = d.RemoteUid;
        d.Body = "texto revisado";
        d.Revision++;
        var r = await _sync.UploadAsync(_account, d, s, default);

        Assert.False(r.Conflict);
        var only = Assert.Single(Box.Messages.Values);
        Assert.Equal("texto revisado", only.Body.Trim());
        Assert.NotEqual(firstUid, d.RemoteUid);
        Assert.False(d.RemoteDirty);
    }

    [Fact]
    public async Task EditedOnAnotherDevice_KeepsBothVersions()
    {
        await using var s = new FakeImapSession(_server);
        var d = NewDraft();
        await _sync.UploadAsync(_account, d, s, default);

        // Another SwiftMail instance saved a newer revision with the same draft id.
        var other = new FakeImapServer.FakeMessage { Subject = "Proposta", Body = "versão do notebook" };
        other.Headers[MimeMessageBuilder.DraftIdHeader] = d.DraftKey;
        Box.Add(other);

        d.Body = "versão do desktop";
        var r = await _sync.UploadAsync(_account, d, s, default);

        Assert.True(r.Conflict);
        Assert.Equal(2, Box.Messages.Count);
        Assert.Contains(Box.Messages.Values, m => m.Body.Contains("versão do notebook"));
        Assert.Contains(Box.Messages.Values, m => m.Subject == "[Conflito] Proposta" && m.Body.Contains("versão do desktop"));
    }

    [Fact]
    public async Task ServerCopyDeletedElsewhere_SavesNewCopy_AndReportsIt()
    {
        await using var s = new FakeImapSession(_server);
        var d = NewDraft();
        await _sync.UploadAsync(_account, d, s, default);
        Box.Messages.Clear();
        var r = await _sync.UploadAsync(_account, d, s, default);
        Assert.True(r.Conflict);
        Assert.Single(Box.Messages);
    }

    [Fact]
    public async Task DeleteRemote_RemovesAllCopiesOfTheDraft()
    {
        await using var s = new FakeImapSession(_server);
        var d = NewDraft();
        await _sync.UploadAsync(_account, d, s, default);
        await _sync.DeleteRemoteAsync(_account, d, s, default);
        Assert.Empty(Box.Messages);
    }

    [Fact]
    public async Task OfflineDrafts_ArePushedLater()
    {
        var d = NewDraft();
        await _drafts.SaveAsync(d);
        await using var s = new FakeImapSession(_server);
        await _sync.PushDirtyDraftsAsync(_account, s, default);
        Assert.Single(Box.Messages);
        Assert.False((await _drafts.GetByKeyAsync(d.DraftKey))!.RemoteDirty);
    }
}

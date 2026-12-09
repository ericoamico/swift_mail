using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Search;
using SwiftMail.Tests.Unit.Fakes;

namespace SwiftMail.Tests.Unit;

public class PersistenceTests : IAsyncLifetime
{
    private TestDatabase _t = null!;

    public async Task InitializeAsync() => _t = await TestDatabase.CreateAsync();
    public async Task DisposeAsync() => await _t.DisposeAsync();

    private static Message Msg(Account a, Folder f, uint uid, string subject, string from = "ana@example.com", bool read = false, bool att = false, DateTimeOffset? date = null) => new()
    {
        AccountId = a.Id, FolderId = f.Id, Uid = uid, Subject = subject, FromAddress = from, FromName = "", To = "eu@example.org",
        Date = date ?? DateTimeOffset.UtcNow, IsRead = read, HasAttachments = att, MessageIdHeader = $"<{uid}.{f.Id}@x>",
    };

    [Fact]
    public async Task Schema_IsVersioned_WithForeignKeysAndWal()
    {
        await using var conn = await _t.Db.OpenAsync();
        Assert.True(await conn.ExecuteScalarAsync<long>("PRAGMA user_version") >= 1);
        Assert.Equal(1, await conn.ExecuteScalarAsync<long>("PRAGMA foreign_keys"));
        Assert.Equal("wal", await conn.ExecuteScalarAsync<string>("PRAGMA journal_mode"));
        var indexes = (await conn.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='Messages'")).ToList();
        Assert.NotEmpty(indexes);
        // Re-running initialisation is a no-op.
        await _t.Db.InitializeAsync();
    }

    [Fact]
    public async Task DatabaseFromNewerVersion_IsRefused_NotDowngraded()
    {
        await using (var conn = await _t.Db.OpenAsync())
            await conn.ExecuteAsync($"PRAGMA user_version = {Migrations.LatestVersion + 1}");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _t.Db.InitializeAsync());
        Assert.Contains("versão mais nova", ex.Message);
    }

    [Fact]
    public async Task BackupBeforeMigration_IsCompleteCopy_AndOldOnesArePruned()
    {
        var a = await _t.AddAccountAsync();
        var paths = new List<string>();
        await using (var conn = await _t.Db.OpenAsync())
        {
            for (var i = 0; i < 5; i++)
            {
                paths.Add(_t.Db.BackupBeforeMigration(conn, 1));
                await Task.Delay(1100); // distinct timestamps in the file name
            }
        }
        var remaining = Directory.GetFiles(Path.Combine(_t.Directory, "backups"), "pre-migracao-v*.db");
        Assert.Equal(3, remaining.Length);
        Assert.Contains(paths[^1], remaining);
        Assert.DoesNotContain(paths[0], remaining);
        var copy = new SqliteDatabase(paths[^1]);
        await using var c = await copy.OpenAsync();
        Assert.Equal(a.EmailAddress, await c.ExecuteScalarAsync<string>("SELECT EmailAddress FROM Accounts WHERE Id = @Id", new { a.Id }));
        Assert.Equal(Migrations.LatestVersion, await c.ExecuteScalarAsync<long>("PRAGMA user_version"));
    }

    [Fact]
    public async Task DeletingAccount_CascadesToFoldersMessagesAndIndex()
    {
        var a = await _t.AddAccountAsync();
        var f = await _t.AddFolderAsync(a.Id, "INBOX", SpecialFolder.Inbox);
        var repo = new MessageRepository(_t.Db);
        await repo.UpsertAsync(new[] { Msg(a, f, 1, "Olá") });
        await new AccountRepository(_t.Db).DeleteAsync(a.Id);
        await using var conn = await _t.Db.OpenAsync();
        Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Folders"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Messages"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM SearchIndex"));
    }

    [Fact]
    public async Task Upsert_IsIdempotentPerFolderAndUid()
    {
        var a = await _t.AddAccountAsync();
        var f = await _t.AddFolderAsync(a.Id, "INBOX");
        var repo = new MessageRepository(_t.Db);
        var first = await repo.UpsertAsync(new[] { Msg(a, f, 10, "A") });
        var second = await repo.UpsertAsync(new[] { Msg(a, f, 10, "A editado", read: true) });
        Assert.True(first[0].IsNew);
        Assert.False(second[0].IsNew);
        Assert.Equal(first[0].Id, second[0].Id);
        Assert.Equal(1, await repo.CountByFolderAsync(f.Id));
    }

    [Fact]
    public async Task Counts_AreRefreshed()
    {
        var a = await _t.AddAccountAsync();
        var f = await _t.AddFolderAsync(a.Id, "INBOX");
        var repo = new MessageRepository(_t.Db);
        await repo.UpsertAsync(new[] { Msg(a, f, 1, "a"), Msg(a, f, 2, "b", read: true) });
        var folders = new FolderRepository(_t.Db);
        await folders.RefreshCountsAsync(f.Id);
        var updated = (await folders.GetAsync(f.Id))!;
        Assert.Equal(2, updated.TotalCount);
        Assert.Equal(1, updated.UnreadCount);
    }

    [Fact]
    public async Task Secrets_AreNotStoredInPlainText()
    {
        var store = new SecretStore(_t.Db, new TestSecretProtector());
        await store.SetAsync("account:1:password", "S3nh@-Secreta");
        await using var conn = await _t.Db.OpenAsync();
        var raw = await conn.ExecuteScalarAsync<byte[]>("SELECT Value FROM Secrets WHERE Key='account:1:password'");
        Assert.DoesNotContain("S3nh@-Secreta", System.Text.Encoding.UTF8.GetString(raw!));
        Assert.Equal("S3nh@-Secreta", await store.GetAsync("account:1:password"));
        await store.DeleteByPrefixAsync("account:1:");
        Assert.Null(await store.GetAsync("account:1:password"));
    }

    [Fact]
    public async Task Backup_CreatesUsableCopy()
    {
        var a = await _t.AddAccountAsync();
        var dest = Path.Combine(_t.Directory, "backup.db");
        await _t.Db.BackupToAsync(dest);
        var copy = new SqliteDatabase(dest);
        var accounts = await new AccountRepository(copy).GetAllAsync();
        Assert.Equal(a.EmailAddress, Assert.Single(accounts).EmailAddress);
    }

    [Theory]
    [InlineData("relatório", "\"relatório\"*")]
    [InlineData("a\" OR b", "\"a\"* AND \"OR\"* AND \"b\"*")]
    [InlineData("  ", null)]
    public void BuildFtsQuery_QuotesTerms(string text, string? expected) =>
        Assert.Equal(expected, SearchService.BuildFtsQuery(new SearchCriteria { Text = text }));

    [Fact]
    public void BuildFtsQuery_UsesColumnFilters()
    {
        var q = SearchService.BuildFtsQuery(new SearchCriteria { From = "ana", Subject = "fatura" });
        Assert.Equal("Sender : \"ana\"* AND Subject : \"fatura\"*", q);
    }

    private async Task<(SearchService Search, Account A, Folder Inbox, FakeImapServer Server)> SetupSearchAsync()
    {
        var a = await _t.AddAccountAsync();
        var inbox = await _t.AddFolderAsync(a.Id, "INBOX", SpecialFolder.Inbox);
        var repo = new MessageRepository(_t.Db);
        var old = DateTimeOffset.UtcNow.AddDays(-30);
        await repo.UpsertAsync(new[]
        {
            Msg(a, inbox, 1, "Fatura de março", "cobranca@empresa.com", read: true, att: true, date: old),
            Msg(a, inbox, 2, "Reunião amanhã", "ana@example.com"),
            Msg(a, inbox, 3, "Relatório anual", "bruno@example.net", att: true),
        });
        var msg3 = (await repo.GetByUidAsync(inbox.Id, 3))!;
        await repo.SaveBodyAsync(new MessageBody { MessageId = msg3.Id, TextBody = "segue a planilha orçamentária", DownloadedAt = DateTimeOffset.UtcNow }, "segue",
            new[] { new Attachment { MessageId = msg3.Id, FileName = "orcamento.xlsx", PartSpecifier = "2", Size = 1234 } });
        Assert.Equal("orcamento.xlsx", Assert.Single(await repo.GetAttachmentsAsync(msg3.Id)).FileName);

        var server = new FakeImapServer();
        var mb = server.AddMailbox("INBOX", SpecialFolder.Inbox);
        // Same messages on the server (UIDs 1..3) plus an older one never synced locally.
        mb.Add(new FakeImapServer.FakeMessage { Subject = "Fatura de março" });
        mb.Add(new FakeImapServer.FakeMessage { Subject = "Reunião amanhã" });
        mb.Add(new FakeImapServer.FakeMessage { Subject = "Relatório anual" });
        mb.Add(new FakeImapServer.FakeMessage { Subject = "Fatura antiga de 2019", MessageId = "<antiga@x>" });
        await new FolderRepository(_t.Db).SaveSyncStateAsync(new FolderSyncState { FolderId = inbox.Id, UidValidity = mb.UidValidity, UidNext = 4, LowestSyncedUid = 1 });

        var pool = new ImapSessionPool(new FakeImapSessionFactory(server), NullLogger<ImapSessionPool>.Instance);
        var search = new SearchService(_t.Db, new AccountRepository(_t.Db), new FolderRepository(_t.Db), repo, pool, NullLogger<SearchService>.Instance);
        return (search, a, inbox, server);
    }

    [Fact]
    public async Task LocalSearch_FindsSubjectBodyAccentInsensitiveAndFilters()
    {
        var (search, _, _, _) = await SetupSearchAsync();
        Assert.Single(await search.SearchAsync(new SearchCriteria { Text = "relatorio", IncludeRemote = false }, null));
        Assert.Single(await search.SearchAsync(new SearchCriteria { Body = "planilha", IncludeRemote = false }, null));
        Assert.Single(await search.SearchAsync(new SearchCriteria { From = "cobranca", IncludeRemote = false }, null));
        Assert.Equal(2, (await search.SearchAsync(new SearchCriteria { HasAttachments = true, IncludeRemote = false }, null)).Count);
        Assert.Equal(2, (await search.SearchAsync(new SearchCriteria { Read = ReadFilter.Unread, IncludeRemote = false }, null)).Count);
        Assert.Equal(2, (await search.SearchAsync(new SearchCriteria { Since = DateTimeOffset.UtcNow.AddDays(-1), IncludeRemote = false }, null)).Count);
    }

    [Fact]
    public async Task HybridSearch_AddsServerOnlyHits_WithoutDuplicates_AndCachesThem()
    {
        var (search, _, inbox, _) = await SetupSearchAsync();
        var updates = new List<SearchUpdate>();
        var hits = await search.SearchAsync(new SearchCriteria { Text = "fatura" }, new SyncProgress<SearchUpdate>(updates.Add));

        Assert.Equal(2, hits.Count);
        Assert.Equal(SearchResultOrigin.Local, hits.Single(h => h.Message.Uid == 1).Origin);
        Assert.Equal(SearchResultOrigin.Remote, hits.Single(h => h.Message.Uid == 4).Origin);
        Assert.True(updates.Last().Completed);
        Assert.Contains("índice local", updates.First().Status);
        Assert.NotNull(await new MessageRepository(_t.Db).GetByUidAsync(inbox.Id, 4));
    }

    [Fact]
    public async Task HybridSearch_ServerFailure_IsReportedAsIncomplete()
    {
        var (search, a, _, _) = await SetupSearchAsync();
        var failing = new FakeImapSessionFactory(new FakeImapServer()) { FailWith = new MailException(MailErrorKind.Network, "Sem conexão") };
        var repo = new MessageRepository(_t.Db);
        var s2 = new SearchService(_t.Db, new AccountRepository(_t.Db), new FolderRepository(_t.Db), repo,
            new ImapSessionPool(failing, NullLogger<ImapSessionPool>.Instance), NullLogger<SearchService>.Instance);
        var updates = new List<SearchUpdate>();
        var hits = await s2.SearchAsync(new SearchCriteria { Text = "fatura" }, new SyncProgress<SearchUpdate>(updates.Add));
        Assert.Single(hits);
        Assert.NotEmpty(updates.Last().Warnings);
        Assert.Contains("incompletos", updates.Last().Status);
    }

    [Fact]
    public async Task Contacts_SearchAndUniqueEmail()
    {
        var repo = new ContactRepository(_t.Db);
        await repo.InsertAsync(new Contact { Name = "Ana Souza", Email = "ana@example.com" });
        await repo.InsertAsync(new Contact { Name = "Bruno", Email = "bruno@example.net", Company = "ACME" });
        Assert.Single(await repo.SearchAsync("souza", 10));
        Assert.Single(await repo.SearchAsync("acme", 10));
        Assert.NotNull(await repo.GetByEmailAsync("ANA@example.com"));
    }

    /// <summary>Progress that reports synchronously (Progress&lt;T&gt; posts to the thread pool).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

using Dapper;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.Infrastructure.Persistence;

public sealed class FolderRepository(SqliteDatabase db) : IFolderRepository
{
    public async Task<IReadOnlyList<Folder>> GetByAccountAsync(long accountId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Folder>(new CommandDefinition("SELECT * FROM Folders WHERE AccountId=@accountId ORDER BY FullName", new { accountId }, cancellationToken: ct))).AsList();
    }

    public async Task<Folder?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Folder>(new CommandDefinition("SELECT * FROM Folders WHERE Id=@id", new { id }, cancellationToken: ct));
    }

    public async Task<Folder?> GetByFullNameAsync(long accountId, string fullName, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Folder>(new CommandDefinition("SELECT * FROM Folders WHERE AccountId=@accountId AND FullName=@fullName", new { accountId, fullName }, cancellationToken: ct));
    }

    public async Task<Folder?> GetSpecialAsync(long accountId, SpecialFolder role, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QueryFirstOrDefaultAsync<Folder>(new CommandDefinition(
            "SELECT * FROM Folders WHERE AccountId=@accountId AND SpecialUse=@role AND IsSelectable=1 ORDER BY Id LIMIT 1",
            new { accountId, role }, cancellationToken: ct));
    }

    public async Task<long> UpsertAsync(Folder f, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        f.Id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO Folders (AccountId, FullName, Name, ParentFullName, Delimiter, SpecialUse, IsSelectable, IsSubscribed)
            VALUES (@AccountId, @FullName, @Name, @ParentFullName, @Delimiter, @SpecialUse, @IsSelectable, @IsSubscribed)
            ON CONFLICT(AccountId, FullName) DO UPDATE SET Name=excluded.Name, ParentFullName=excluded.ParentFullName,
                Delimiter=excluded.Delimiter, SpecialUse=excluded.SpecialUse, IsSelectable=excluded.IsSelectable, IsSubscribed=excluded.IsSubscribed
            RETURNING Id;
            """, f, cancellationToken: ct));
        return f.Id;
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("DELETE FROM Folders WHERE Id=@id", new { id }, cancellationToken: ct));
    }

    public async Task<FolderSyncState?> GetSyncStateAsync(long folderId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<FolderSyncState>(new CommandDefinition("SELECT * FROM SyncState WHERE FolderId=@folderId", new { folderId }, cancellationToken: ct));
    }

    public async Task SaveSyncStateAsync(FolderSyncState s, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO SyncState (FolderId, UidValidity, UidNext, HighestModSeq, LowestSyncedUid, ReachedBeginning, LastSyncAt)
            VALUES (@FolderId, @UidValidity, @UidNext, @HighestModSeq, @LowestSyncedUid, @ReachedBeginning, @LastSyncAt)
            ON CONFLICT(FolderId) DO UPDATE SET UidValidity=excluded.UidValidity, UidNext=excluded.UidNext, HighestModSeq=excluded.HighestModSeq,
                LowestSyncedUid=excluded.LowestSyncedUid, ReachedBeginning=excluded.ReachedBeginning, LastSyncAt=excluded.LastSyncAt
            """, new
        {
            s.FolderId,
            UidValidity = (long)s.UidValidity,
            UidNext = (long)s.UidNext,
            HighestModSeq = (long)s.HighestModSeq,
            LowestSyncedUid = (long)s.LowestSyncedUid,
            s.ReachedBeginning,
            s.LastSyncAt,
        }, cancellationToken: ct));
    }

    public async Task RefreshCountsAsync(long folderId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE Folders SET
                UnreadCount = (SELECT COUNT(*) FROM Messages WHERE FolderId=@folderId AND IsRead=0),
                TotalCount = (SELECT COUNT(*) FROM Messages WHERE FolderId=@folderId)
            WHERE Id=@folderId
            """, new { folderId }, cancellationToken: ct));
    }
}

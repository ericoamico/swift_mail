using Dapper;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.Infrastructure.Persistence;

public sealed class AccountRepository(SqliteDatabase db) : IAccountRepository
{
    public async Task<IReadOnlyList<Account>> GetAllAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Account>(new CommandDefinition("SELECT * FROM Accounts ORDER BY SortOrder, Id", cancellationToken: ct))).AsList();
    }

    public async Task<Account?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Account>(new CommandDefinition("SELECT * FROM Accounts WHERE Id = @id", new { id }, cancellationToken: ct));
    }

    public async Task<long> InsertAsync(Account a, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        a.CreatedAt = now;
        a.UpdatedAt = now;
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var count = await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Accounts", transaction: tx);
        if (count == 0) a.IsDefault = true;
        if (a.IsDefault) await c.ExecuteAsync("UPDATE Accounts SET IsDefault = 0", transaction: tx);
        a.SortOrder = (int)count;
        a.Id = await c.ExecuteScalarAsync<long>("""
            INSERT INTO Accounts (DisplayName, EmailAddress, SenderName, ProviderId, AuthMethod, OAuthProviderId,
                ImapHost, ImapPort, ImapSecurity, ImapUsername, SmtpHost, SmtpPort, SmtpSecurity, SmtpUsername,
                SmtpRequiresAuth, ServerSavesSentCopy, IsDefault, IsEnabled, SyncIntervalMinutes, Signature, SortOrder, CreatedAt, UpdatedAt)
            VALUES (@DisplayName, @EmailAddress, @SenderName, @ProviderId, @AuthMethod, @OAuthProviderId,
                @ImapHost, @ImapPort, @ImapSecurity, @ImapUsername, @SmtpHost, @SmtpPort, @SmtpSecurity, @SmtpUsername,
                @SmtpRequiresAuth, @ServerSavesSentCopy, @IsDefault, @IsEnabled, @SyncIntervalMinutes, @Signature, @SortOrder, @CreatedAt, @UpdatedAt);
            SELECT last_insert_rowid();
            """, a, tx);
        await tx.CommitAsync(ct);
        return a.Id;
    }

    public async Task UpdateAsync(Account a, CancellationToken ct = default)
    {
        a.UpdatedAt = DateTimeOffset.UtcNow;
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE Accounts SET DisplayName=@DisplayName, EmailAddress=@EmailAddress, SenderName=@SenderName, ProviderId=@ProviderId,
                AuthMethod=@AuthMethod, OAuthProviderId=@OAuthProviderId, ImapHost=@ImapHost, ImapPort=@ImapPort, ImapSecurity=@ImapSecurity,
                ImapUsername=@ImapUsername, SmtpHost=@SmtpHost, SmtpPort=@SmtpPort, SmtpSecurity=@SmtpSecurity, SmtpUsername=@SmtpUsername,
                SmtpRequiresAuth=@SmtpRequiresAuth, ServerSavesSentCopy=@ServerSavesSentCopy, IsEnabled=@IsEnabled,
                SyncIntervalMinutes=@SyncIntervalMinutes, Signature=@Signature, SortOrder=@SortOrder, UpdatedAt=@UpdatedAt
            WHERE Id=@Id
            """, a, cancellationToken: ct));
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var wasDefault = await c.ExecuteScalarAsync<bool>("SELECT IsDefault FROM Accounts WHERE Id=@id", new { id }, tx);
        await c.ExecuteAsync("DELETE FROM Accounts WHERE Id=@id", new { id }, tx);
        if (wasDefault)
            await c.ExecuteAsync("UPDATE Accounts SET IsDefault = 1 WHERE Id = (SELECT Id FROM Accounts ORDER BY SortOrder, Id LIMIT 1)", transaction: tx);
        await tx.CommitAsync(ct);
    }

    public async Task SetDefaultAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE Accounts SET IsDefault = CASE WHEN Id=@id THEN 1 ELSE 0 END", new { id }, cancellationToken: ct));
    }
}

using System.Text;
using System.Text.Json;
using Dapper;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.Infrastructure.Persistence;

public sealed class ContactRepository(SqliteDatabase db) : IContactRepository
{
    public async Task<IReadOnlyList<Contact>> GetAllAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Contact>(new CommandDefinition("SELECT * FROM Contacts ORDER BY Name COLLATE NOCASE, Email", cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<Contact>> SearchAsync(string query, int limit, CancellationToken ct = default)
    {
        var like = "%" + MessageRepository.EscapeLike(query.Trim()) + "%";
        var prefix = MessageRepository.EscapeLike(query.Trim()) + "%";
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Contact>(new CommandDefinition("""
            SELECT * FROM Contacts
            WHERE Name LIKE @like ESCAPE '\' OR Email LIKE @like ESCAPE '\' OR Company LIKE @like ESCAPE '\'
            ORDER BY CASE WHEN Name LIKE @prefix ESCAPE '\' OR Email LIKE @prefix ESCAPE '\' THEN 0 ELSE 1 END, Name COLLATE NOCASE
            LIMIT @limit
            """, new { like, prefix, limit }, cancellationToken: ct))).AsList();
    }

    public async Task<Contact?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Contact>(new CommandDefinition("SELECT * FROM Contacts WHERE Id=@id", new { id }, cancellationToken: ct));
    }

    public async Task<Contact?> GetByEmailAsync(string email, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Contact>(new CommandDefinition("SELECT * FROM Contacts WHERE Email=@email COLLATE NOCASE", new { email = email.Trim() }, cancellationToken: ct));
    }

    public async Task<long> InsertAsync(Contact contact, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        contact.CreatedAt = now;
        contact.UpdatedAt = now;
        await using var c = await db.OpenAsync(ct);
        contact.Id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO Contacts (Name, Email, Company, Phone, Notes, CreatedAt, UpdatedAt)
            VALUES (@Name, @Email, @Company, @Phone, @Notes, @CreatedAt, @UpdatedAt);
            SELECT last_insert_rowid();
            """, contact, cancellationToken: ct));
        return contact.Id;
    }

    public async Task UpdateAsync(Contact contact, CancellationToken ct = default)
    {
        contact.UpdatedAt = DateTimeOffset.UtcNow;
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "UPDATE Contacts SET Name=@Name, Email=@Email, Company=@Company, Phone=@Phone, Notes=@Notes, UpdatedAt=@UpdatedAt WHERE Id=@Id",
            contact, cancellationToken: ct));
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("DELETE FROM Contacts WHERE Id=@id", new { id }, cancellationToken: ct));
    }
}

public sealed class DraftRepository(SqliteDatabase db) : IDraftRepository
{
    private const string Select = """
        SELECT Id, DraftKey, AccountId, ToList, CcList, BccList, Subject, Body, IsHtml, AttachmentPaths, InReplyTo, "References",
               Mode, SourceMessageId, RemoteUid, RemoteUidValidity, Revision, RemoteDirty, CreatedAt, UpdatedAt FROM Drafts
        """;

    public async Task<IReadOnlyList<Draft>> GetAllAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Row>(new CommandDefinition(Select + " ORDER BY UpdatedAt DESC", cancellationToken: ct))).Select(r => r.ToDraft()).ToList();
    }

    public async Task<Draft?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(Select + " WHERE Id=@id", new { id }, cancellationToken: ct)))?.ToDraft();
    }

    public async Task<Draft?> GetByKeyAsync(string draftKey, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(Select + " WHERE DraftKey=@draftKey", new { draftKey }, cancellationToken: ct)))?.ToDraft();
    }

    public async Task<long> SaveAsync(Draft d, CancellationToken ct = default)
    {
        d.UpdatedAt = DateTimeOffset.UtcNow;
        if (d.CreatedAt == default) d.CreatedAt = d.UpdatedAt;
        var p = new
        {
            d.Id, d.DraftKey, d.AccountId, d.To, d.Cc, d.Bcc, d.Subject, d.Body, d.IsHtml,
            AttachmentPaths = JsonSerializer.Serialize(d.AttachmentPaths), d.InReplyTo, d.References, Mode = (int)d.Mode, d.SourceMessageId,
            RemoteUid = (long?)d.RemoteUid, RemoteUidValidity = (long?)d.RemoteUidValidity, d.Revision, d.RemoteDirty,
            CreatedAt = d.CreatedAt.ToUnixTimeMilliseconds(), UpdatedAt = d.UpdatedAt.ToUnixTimeMilliseconds(),
        };
        await using var c = await db.OpenAsync(ct);
        if (d.Id == 0)
        {
            d.Id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO Drafts (DraftKey, AccountId, ToList, CcList, BccList, Subject, Body, IsHtml, AttachmentPaths, InReplyTo, "References",
                    Mode, SourceMessageId, RemoteUid, RemoteUidValidity, Revision, RemoteDirty, CreatedAt, UpdatedAt)
                VALUES (@DraftKey, @AccountId, @To, @Cc, @Bcc, @Subject, @Body, @IsHtml, @AttachmentPaths, @InReplyTo, @References,
                    @Mode, @SourceMessageId, @RemoteUid, @RemoteUidValidity, @Revision, @RemoteDirty, @CreatedAt, @UpdatedAt);
                SELECT last_insert_rowid();
                """, p, cancellationToken: ct));
        }
        else
        {
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE Drafts SET AccountId=@AccountId, ToList=@To, CcList=@Cc, BccList=@Bcc, Subject=@Subject, Body=@Body, IsHtml=@IsHtml,
                    AttachmentPaths=@AttachmentPaths, InReplyTo=@InReplyTo, "References"=@References, Mode=@Mode, SourceMessageId=@SourceMessageId,
                    RemoteUid=@RemoteUid, RemoteUidValidity=@RemoteUidValidity, Revision=@Revision, RemoteDirty=@RemoteDirty, UpdatedAt=@UpdatedAt
                WHERE Id=@Id
                """, p, cancellationToken: ct));
        }
        return d.Id;
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("DELETE FROM Drafts WHERE Id=@id", new { id }, cancellationToken: ct));
    }

    private sealed class Row
    {
        public long Id { get; set; }
        public string DraftKey { get; set; } = "";
        public long AccountId { get; set; }
        public string ToList { get; set; } = "";
        public string CcList { get; set; } = "";
        public string BccList { get; set; } = "";
        public string Subject { get; set; } = "";
        public string Body { get; set; } = "";
        public bool IsHtml { get; set; }
        public string AttachmentPaths { get; set; } = "[]";
        public string? InReplyTo { get; set; }
        public string? References { get; set; }
        public long Mode { get; set; }
        public long? SourceMessageId { get; set; }
        public long? RemoteUid { get; set; }
        public long? RemoteUidValidity { get; set; }
        public int Revision { get; set; }
        public bool RemoteDirty { get; set; }
        public long CreatedAt { get; set; }
        public long UpdatedAt { get; set; }

        public Draft ToDraft() => new()
        {
            Id = Id, DraftKey = DraftKey, AccountId = AccountId, To = ToList, Cc = CcList, Bcc = BccList, Subject = Subject, Body = Body,
            IsHtml = IsHtml, AttachmentPaths = JsonSerializer.Deserialize<List<string>>(AttachmentPaths) ?? new(), InReplyTo = InReplyTo,
            References = References, Mode = (ComposeMode)Mode, SourceMessageId = SourceMessageId, RemoteUid = (uint?)RemoteUid,
            RemoteUidValidity = (uint?)RemoteUidValidity, Revision = Revision, RemoteDirty = RemoteDirty,
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(CreatedAt), UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(UpdatedAt),
        };
    }
}

public sealed class PendingOperationRepository(SqliteDatabase db) : IPendingOperationRepository
{
    public async Task<long> AddAsync(PendingOperation op, CancellationToken ct = default)
    {
        op.CreatedAt = DateTimeOffset.UtcNow;
        await using var c = await db.OpenAsync(ct);
        op.Id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO PendingOperations (AccountId, FolderId, Uid, UidValidity, Type, TargetFolderId, Attempts, CreatedAt)
            VALUES (@AccountId, @FolderId, @Uid, @UidValidity, @Type, @TargetFolderId, 0, @CreatedAt);
            SELECT last_insert_rowid();
            """, new { op.AccountId, op.FolderId, Uid = (long)op.Uid, UidValidity = (long)op.UidValidity, Type = (int)op.Type, op.TargetFolderId, op.CreatedAt },
            cancellationToken: ct));
        return op.Id;
    }

    public async Task<IReadOnlyList<PendingOperation>> GetForAccountAsync(long accountId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<PendingOperation>(new CommandDefinition(
            "SELECT * FROM PendingOperations WHERE AccountId=@accountId ORDER BY Id", new { accountId }, cancellationToken: ct))).AsList();
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("DELETE FROM PendingOperations WHERE Id=@id", new { id }, cancellationToken: ct));
    }

    public async Task RecordFailureAsync(long id, string error, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE PendingOperations SET Attempts=Attempts+1, LastError=@error WHERE Id=@id", new { id, error }, cancellationToken: ct));
    }
}

public sealed class SettingsStore(SqliteDatabase db) : ISettingsStore
{
    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT Value FROM Settings WHERE Key=@key", new { key }, cancellationToken: ct));
    }

    public async Task SetAsync(string key, string? value, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "INSERT INTO Settings (Key, Value) VALUES (@key, @value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value", new { key, value }, cancellationToken: ct));
    }
}

/// <summary>Stores secrets in SQLite only after encryption by an <see cref="ISecretProtector"/> (DPAPI on Windows).</summary>
public sealed class SecretStore(SqliteDatabase db, ISecretProtector protector) : ISecretStore
{
    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        var blob = protector.Protect(Encoding.UTF8.GetBytes(value));
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "INSERT INTO Secrets (Key, Value) VALUES (@key, @blob) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value", new { key, blob }, cancellationToken: ct));
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        var blob = await c.ExecuteScalarAsync<byte[]?>(new CommandDefinition("SELECT Value FROM Secrets WHERE Key=@key", new { key }, cancellationToken: ct));
        if (blob is null) return null;
        try
        {
            return Encoding.UTF8.GetString(protector.Unprotect(blob));
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Database copied to another user/machine: the secret cannot be recovered and must be re-entered.
            return null;
        }
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("DELETE FROM Secrets WHERE Key=@key", new { key }, cancellationToken: ct));
    }

    public async Task DeleteByPrefixAsync(string prefix, CancellationToken ct = default)
    {
        var like = MessageRepository.EscapeLike(prefix) + "%";
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(@"DELETE FROM Secrets WHERE Key LIKE @like ESCAPE '\'", new { like }, cancellationToken: ct));
    }
}

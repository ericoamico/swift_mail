using Dapper;
using Microsoft.Data.Sqlite;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.Infrastructure.Persistence;

public sealed class MessageRepository(SqliteDatabase db) : IMessageRepository
{
    internal const string Columns = """
        m.Id, m.AccountId, m.FolderId, m.Uid, m.MessageIdHeader, m.InReplyTo, m."References", m.Subject, m.FromName, m.FromAddress,
        m.ToList AS "To", m.CcList AS Cc, m.BccList AS Bcc, m.ReplyToList AS ReplyTo, m.Date, m.Size, m.IsRead, m.IsFlagged,
        m.IsAnswered, m.IsDraft, m.HasAttachments, m.Preview, m.BodyDownloaded
        """;

    public async Task<IReadOnlyList<Message>> GetByFolderAsync(long folderId, int offset, int limit, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Message>(new CommandDefinition(
            $"SELECT {Columns} FROM Messages m WHERE m.FolderId=@folderId ORDER BY m.Date DESC, m.Uid DESC LIMIT @limit OFFSET @offset",
            new { folderId, limit, offset }, cancellationToken: ct))).AsList();
    }

    public async Task<IReadOnlyList<Message>> GetByFoldersAsync(IReadOnlyCollection<long> folderIds, int offset, int limit, CancellationToken ct = default)
    {
        if (folderIds.Count == 0) return Array.Empty<Message>();
        var list = folderIds.ToArray();
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Message>(new CommandDefinition(
            $"SELECT {Columns} FROM Messages m WHERE m.FolderId IN @list ORDER BY m.Date DESC, m.Id DESC LIMIT @limit OFFSET @offset",
            new { list, limit, offset }, cancellationToken: ct))).AsList();
    }

    public async Task<int> CountByFolderAsync(long folderId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM Messages WHERE FolderId=@folderId", new { folderId }, cancellationToken: ct));
    }

    public async Task<Message?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Message>(new CommandDefinition($"SELECT {Columns} FROM Messages m WHERE m.Id=@id", new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Message>> GetManyAsync(IEnumerable<long> ids, CancellationToken ct = default)
    {
        var list = ids.Distinct().ToArray();
        if (list.Length == 0) return Array.Empty<Message>();
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Message>(new CommandDefinition($"SELECT {Columns} FROM Messages m WHERE m.Id IN @list", new { list }, cancellationToken: ct))).AsList();
    }

    public async Task<Message?> GetByUidAsync(long folderId, uint uid, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Message>(new CommandDefinition(
            $"SELECT {Columns} FROM Messages m WHERE m.FolderId=@folderId AND m.Uid=@uid", new { folderId, uid = (long)uid }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<uint>> GetUidsAsync(long folderId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<long>(new CommandDefinition("SELECT Uid FROM Messages WHERE FolderId=@folderId ORDER BY Uid", new { folderId }, cancellationToken: ct));
        return rows.Select(r => (uint)r).ToList();
    }

    public async Task<IReadOnlyList<UpsertResult>> UpsertAsync(IReadOnlyList<Message> messages, CancellationToken ct = default)
    {
        var results = new List<UpsertResult>(messages.Count);
        if (messages.Count == 0) return results;
        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        foreach (var m in messages)
        {
            ct.ThrowIfCancellationRequested();
            var p = ToParams(m);
            var existing = await c.ExecuteScalarAsync<long?>("SELECT Id FROM Messages WHERE FolderId=@FolderId AND Uid=@Uid", p, tx);
            if (existing is long id)
            {
                await c.ExecuteAsync("""
                    UPDATE Messages SET IsRead=@IsRead, IsFlagged=@IsFlagged, IsAnswered=@IsAnswered, IsDraft=@IsDraft,
                        Subject=@Subject, FromName=@FromName, FromAddress=@FromAddress, ToList=@To, CcList=@Cc, BccList=@Bcc, ReplyToList=@ReplyTo,
                        Date=@Date, Size=@Size, HasAttachments=CASE WHEN BodyDownloaded=1 THEN HasAttachments ELSE @HasAttachments END
                    WHERE Id=@Id
                    """, p.WithId(id), tx);
                m.Id = id;
                results.Add(new UpsertResult(id, m.Uid, false));
            }
            else
            {
                id = await c.ExecuteScalarAsync<long>("""
                    INSERT INTO Messages (AccountId, FolderId, Uid, MessageIdHeader, InReplyTo, "References", Subject, FromName, FromAddress,
                        ToList, CcList, BccList, ReplyToList, Date, Size, IsRead, IsFlagged, IsAnswered, IsDraft, HasAttachments, Preview, BodyDownloaded)
                    VALUES (@AccountId, @FolderId, @Uid, @MessageIdHeader, @InReplyTo, @References, @Subject, @FromName, @FromAddress,
                        @To, @Cc, @Bcc, @ReplyTo, @Date, @Size, @IsRead, @IsFlagged, @IsAnswered, @IsDraft, @HasAttachments, @Preview, 0);
                    SELECT last_insert_rowid();
                    """, p, tx);
                await c.ExecuteAsync("INSERT INTO SearchIndex (rowid, Subject, Sender, Recipients, Body) VALUES (@id, @Subject, @Sender, @Recipients, '')",
                    new { id, m.Subject, Sender = $"{m.FromName} {m.FromAddress}", Recipients = $"{m.To} {m.Cc} {m.Bcc}" }, tx);
                m.Id = id;
                results.Add(new UpsertResult(id, m.Uid, true));
            }
        }
        await tx.CommitAsync(ct);
        return results;
    }

    private static MessageParams ToParams(Message m) => new()
    {
        Id = m.Id, AccountId = m.AccountId, FolderId = m.FolderId, Uid = m.Uid, MessageIdHeader = m.MessageIdHeader, InReplyTo = m.InReplyTo,
        References = m.References, Subject = m.Subject ?? "", FromName = m.FromName ?? "", FromAddress = m.FromAddress ?? "", To = m.To ?? "",
        Cc = m.Cc ?? "", Bcc = m.Bcc ?? "", ReplyTo = m.ReplyTo ?? "", Date = m.Date.ToUnixTimeMilliseconds(), Size = m.Size, IsRead = m.IsRead,
        IsFlagged = m.IsFlagged, IsAnswered = m.IsAnswered, IsDraft = m.IsDraft, HasAttachments = m.HasAttachments, Preview = m.Preview ?? "",
    };

    internal sealed class MessageParams
    {
        public long Id { get; set; }
        public long AccountId { get; set; }
        public long FolderId { get; set; }
        public long Uid { get; set; }
        public string? MessageIdHeader { get; set; }
        public string? InReplyTo { get; set; }
        public string? References { get; set; }
        public string Subject { get; set; } = "";
        public string FromName { get; set; } = "";
        public string FromAddress { get; set; } = "";
        public string To { get; set; } = "";
        public string Cc { get; set; } = "";
        public string Bcc { get; set; } = "";
        public string ReplyTo { get; set; } = "";
        public long Date { get; set; }
        public long Size { get; set; }
        public bool IsRead { get; set; }
        public bool IsFlagged { get; set; }
        public bool IsAnswered { get; set; }
        public bool IsDraft { get; set; }
        public bool HasAttachments { get; set; }
        public string Preview { get; set; } = "";
        public MessageParams WithId(long id) { Id = id; return this; }
    }

    public async Task UpdateFlagsAsync(long folderId, uint uid, bool isRead, bool isFlagged, bool isAnswered, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "UPDATE Messages SET IsRead=@isRead, IsFlagged=@isFlagged, IsAnswered=@isAnswered WHERE FolderId=@folderId AND Uid=@uid",
            new { folderId, uid = (long)uid, isRead, isFlagged, isAnswered }, cancellationToken: ct));
    }

    public async Task SetReadAsync(IEnumerable<long> ids, bool isRead, CancellationToken ct = default)
    {
        var list = ids.ToArray();
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE Messages SET IsRead=@isRead WHERE Id IN @list", new { list, isRead }, cancellationToken: ct));
    }

    public async Task SetFlaggedAsync(IEnumerable<long> ids, bool isFlagged, CancellationToken ct = default)
    {
        var list = ids.ToArray();
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE Messages SET IsFlagged=@isFlagged WHERE Id IN @list", new { list, isFlagged }, cancellationToken: ct));
    }

    public async Task DeleteByUidsAsync(long folderId, IEnumerable<uint> uids, CancellationToken ct = default)
    {
        var list = uids.Select(u => (long)u).ToArray();
        if (list.Length == 0) return;
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        foreach (var chunk in list.Chunk(500))
            await c.ExecuteAsync("DELETE FROM Messages WHERE FolderId=@folderId AND Uid IN @chunk", new { folderId, chunk }, tx);
        await tx.CommitAsync(ct);
    }

    public async Task DeleteAsync(IEnumerable<long> ids, CancellationToken ct = default)
    {
        var list = ids.ToArray();
        if (list.Length == 0) return;
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("DELETE FROM Messages WHERE Id IN @list", new { list }, cancellationToken: ct));
    }

    public async Task DeleteFolderMessagesAsync(long folderId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("DELETE FROM Messages WHERE FolderId=@folderId", new { folderId }, cancellationToken: ct));
    }

    public async Task SaveBodyAsync(MessageBody body, string preview, IReadOnlyList<Attachment> attachments, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var size = (body.TextBody?.Length ?? 0) * 2L + (body.HtmlBody?.Length ?? 0) * 2L;
        await c.ExecuteAsync("""
            INSERT INTO MessageBodies (MessageId, TextBody, HtmlBody, Size, DownloadedAt) VALUES (@MessageId, @TextBody, @HtmlBody, @size, @DownloadedAt)
            ON CONFLICT(MessageId) DO UPDATE SET TextBody=excluded.TextBody, HtmlBody=excluded.HtmlBody, Size=excluded.Size, DownloadedAt=excluded.DownloadedAt
            """, new { body.MessageId, body.TextBody, body.HtmlBody, size, DownloadedAt = body.DownloadedAt.ToUnixTimeMilliseconds() }, tx);
        await c.ExecuteAsync("DELETE FROM Attachments WHERE MessageId=@MessageId AND LocalPath IS NULL", new { body.MessageId }, tx);
        var existingParts = (await c.QueryAsync<string>("SELECT PartSpecifier FROM Attachments WHERE MessageId=@MessageId", new { body.MessageId }, tx)).ToHashSet();
        foreach (var a in attachments)
        {
            if (existingParts.Contains(a.PartSpecifier)) continue;
            a.MessageId = body.MessageId;
            a.Id = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Attachments (MessageId, FileName, ContentType, Size, PartSpecifier, ContentId, IsInline, LocalPath)
                VALUES (@MessageId, @FileName, @ContentType, @Size, @PartSpecifier, @ContentId, @IsInline, @LocalPath);
                SELECT last_insert_rowid();
                """, a, tx);
        }
        var hasAttachments = attachments.Any(a => !a.IsInline);
        await c.ExecuteAsync("UPDATE Messages SET BodyDownloaded=1, Preview=@preview, HasAttachments=@hasAttachments WHERE Id=@MessageId",
            new { body.MessageId, preview, hasAttachments }, tx);
        await c.ExecuteAsync("UPDATE SearchIndex SET Body=@text WHERE rowid=@MessageId", new { body.MessageId, text = body.TextBody ?? "" }, tx);
        await tx.CommitAsync(ct);
    }

    public async Task<MessageBody?> GetBodyAsync(long messageId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<MessageBody>(new CommandDefinition(
            "SELECT MessageId, TextBody, HtmlBody, DownloadedAt FROM MessageBodies WHERE MessageId=@messageId", new { messageId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(long messageId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Attachment>(new CommandDefinition("SELECT * FROM Attachments WHERE MessageId=@messageId ORDER BY Id", new { messageId }, cancellationToken: ct))).AsList();
    }

    public async Task<Attachment?> GetAttachmentAsync(long attachmentId, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Attachment>(new CommandDefinition("SELECT * FROM Attachments WHERE Id=@attachmentId", new { attachmentId }, cancellationToken: ct));
    }

    public async Task SetAttachmentLocalPathAsync(long attachmentId, string? localPath, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE Attachments SET LocalPath=@localPath WHERE Id=@attachmentId", new { attachmentId, localPath }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Message>> GetWithoutBodyAsync(long folderId, int limit, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Message>(new CommandDefinition(
            $"SELECT {Columns} FROM Messages m WHERE m.FolderId=@folderId AND m.BodyDownloaded=0 ORDER BY m.Date DESC LIMIT @limit",
            new { folderId, limit }, cancellationToken: ct))).AsList();
    }

    public async Task<int> TrimBodyCacheAsync(long maxBytes, CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        var total = await c.ExecuteScalarAsync<long>("SELECT COALESCE(SUM(Size),0) FROM MessageBodies");
        if (total <= maxBytes) return 0;
        var removed = 0;
        var rows = await c.QueryAsync<(long MessageId, long Size)>(
            "SELECT b.MessageId, b.Size FROM MessageBodies b JOIN Messages m ON m.Id=b.MessageId ORDER BY m.Date ASC LIMIT 5000");
        var toDelete = new List<long>();
        foreach (var (id, size) in rows)
        {
            if (total <= maxBytes) break;
            toDelete.Add(id);
            total -= size;
        }
        await using var tx = await c.BeginTransactionAsync(ct);
        foreach (var chunk in toDelete.Chunk(500))
        {
            await c.ExecuteAsync("DELETE FROM MessageBodies WHERE MessageId IN @chunk", new { chunk }, tx);
            // The search index keeps the text so offline search still works; only display cache is dropped.
            removed += await c.ExecuteAsync("UPDATE Messages SET BodyDownloaded=0 WHERE Id IN @chunk", new { chunk }, tx);
        }
        await tx.CommitAsync(ct);
        return removed;
    }

    public async Task<IReadOnlyList<(string Name, string Address, int Count)>> GetFrequentCorrespondentsAsync(string prefix, int limit, CancellationToken ct = default)
    {
        var like = EscapeLike(prefix) + "%";
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<(string Name, string Address, int Count)>(new CommandDefinition("""
            SELECT MAX(FromName) AS Name, FromAddress AS Address, COUNT(*) AS Count FROM Messages
            WHERE FromAddress <> '' AND (FromAddress LIKE @like ESCAPE '\' OR FromName LIKE @like ESCAPE '\')
            GROUP BY FromAddress COLLATE NOCASE ORDER BY Count DESC LIMIT @limit
            """, new { like, limit }, cancellationToken: ct));
        return rows.AsList();
    }

    internal static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}

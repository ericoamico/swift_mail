using System.Text;
using Dapper;
using Microsoft.Extensions.Logging;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Synchronization;

namespace SwiftMail.Infrastructure.Search;

/// <summary>
/// Hybrid global search: SQLite FTS5 over everything synchronised, then IMAP SEARCH on each account for messages
/// not yet cached. Results are de-duplicated by (folder, UID) and Message-ID.
/// </summary>
public sealed class SearchService : ISearchService
{
    private const int RemoteResultsPerFolder = 50;
    private const int RemoteFoldersPerAccount = 8;

    private readonly SqliteDatabase _db;
    private readonly IAccountRepository _accounts;
    private readonly IFolderRepository _folders;
    private readonly IMessageRepository _messages;
    private readonly ImapSessionPool _pool;
    private readonly ILogger<SearchService> _log;

    public SearchService(SqliteDatabase db, IAccountRepository accounts, IFolderRepository folders, IMessageRepository messages, ImapSessionPool pool,
        ILogger<SearchService> log)
    {
        _db = db;
        _accounts = accounts;
        _folders = folders;
        _messages = messages;
        _pool = pool;
        _log = log;
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(SearchCriteria criteria, IProgress<SearchUpdate>? progress, CancellationToken ct = default)
    {
        var accounts = (await _accounts.GetAllAsync(ct).ConfigureAwait(false)).Where(a => criteria.AccountId is null || a.Id == criteria.AccountId).ToList();
        var folderNames = new Dictionary<long, Folder>();
        foreach (var a in accounts)
            foreach (var f in await _folders.GetByAccountAsync(a.Id, ct).ConfigureAwait(false)) folderNames[f.Id] = f;

        SearchHit Hit(Message m, SearchResultOrigin origin) => new()
        {
            Message = m,
            Origin = origin,
            AccountName = accounts.FirstOrDefault(a => a.Id == m.AccountId)?.ToString() ?? "",
            FolderName = folderNames.TryGetValue(m.FolderId, out var f) ? f.Name : "",
        };

        var local = await SearchLocalAsync(criteria, ct).ConfigureAwait(false);
        var hits = local.Select(m => Hit(m, SearchResultOrigin.Local)).ToList();
        var seenKeys = new HashSet<(long, uint)>(local.Select(m => (m.FolderId, m.Uid)));
        var seenIds = new HashSet<string>(local.Where(m => m.MessageIdHeader is not null).Select(m => m.MessageIdHeader! + "|" + m.AccountId), StringComparer.Ordinal);
        progress?.Report(new SearchUpdate
        {
            NewHits = hits,
            Status = !criteria.IncludeRemote || criteria.IsEmpty
                ? $"{hits.Count} resultado(s) no índice local (apenas mensagens já sincronizadas neste computador; a pesquisa no servidor está desativada)."
                : $"{hits.Count} resultado(s) no índice local. Pesquisando nos servidores…",
            Completed = !criteria.IncludeRemote || criteria.IsEmpty,
        });
        if (!criteria.IncludeRemote || criteria.IsEmpty) return hits;

        var warnings = new List<string>();
        foreach (var account in accounts.Where(a => a.IsEnabled))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new SearchUpdate { Status = $"Pesquisando no servidor de {account}…" });
            try
            {
                var remote = await SearchRemoteAsync(account, criteria, seenKeys, ct).ConfigureAwait(false);
                var fresh = new List<SearchHit>();
                foreach (var m in remote)
                {
                    if (!seenKeys.Add((m.FolderId, m.Uid))) continue;
                    if (m.MessageIdHeader is not null && !seenIds.Add(m.MessageIdHeader + "|" + m.AccountId)) continue;
                    fresh.Add(Hit(m, SearchResultOrigin.Remote));
                }
                hits.AddRange(fresh);
                if (fresh.Count > 0) progress?.Report(new SearchUpdate { NewHits = fresh, Status = $"{fresh.Count} resultado(s) adicional(is) do servidor de {account}." });
            }
            catch (MailException ex)
            {
                warnings.Add($"{account}: {ex.Message}");
                _log.LogInformation("Remote search unavailable for account {AccountId}: {Kind}", account.Id, ex.Kind);
            }
        }
        var status = warnings.Count == 0
            ? $"Pesquisa concluída: {hits.Count} resultado(s)."
            : $"Pesquisa concluída com {hits.Count} resultado(s). A pesquisa no servidor não foi possível para algumas contas; os resultados podem estar incompletos.";
        progress?.Report(new SearchUpdate { Status = status, Completed = true, Warnings = warnings });
        return hits;
    }

    /// <summary>Builds an FTS5 MATCH expression. Every user term is quoted (no operator injection) and prefix-matched.</summary>
    internal static string? BuildFtsQuery(SearchCriteria c)
    {
        var parts = new List<string>();
        void Add(string? text, string? column)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (var term in Tokenize(text))
            {
                var quoted = "\"" + term.Replace("\"", "\"\"") + "\"*";
                parts.Add(column is null ? quoted : $"{column} : {quoted}");
            }
        }
        Add(c.Text, null);
        Add(c.From, "Sender");
        Add(c.To, "Recipients");
        Add(c.Subject, "Subject");
        Add(c.Body, "Body");
        return parts.Count == 0 ? null : string.Join(" AND ", parts);
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch) || ch is '@' or '.' or '_' or '-' or '+') sb.Append(ch);
            else if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    internal async Task<IReadOnlyList<Message>> SearchLocalAsync(SearchCriteria c, CancellationToken ct)
    {
        var where = new List<string>();
        var p = new DynamicParameters();
        var fts = BuildFtsQuery(c);
        if (fts is not null)
        {
            where.Add("m.Id IN (SELECT rowid FROM SearchIndex WHERE SearchIndex MATCH @fts)");
            p.Add("fts", fts);
        }
        if (c.AccountId is not null) { where.Add("m.AccountId = @accountId"); p.Add("accountId", c.AccountId); }
        if (c.FolderId is not null) { where.Add("m.FolderId = @folderId"); p.Add("folderId", c.FolderId); }
        if (c.Since is not null) { where.Add("m.Date >= @since"); p.Add("since", new DateTimeOffset(c.Since.Value.Date, c.Since.Value.Offset).ToUnixTimeMilliseconds()); }
        if (c.Until is not null) { where.Add("m.Date < @until"); p.Add("until", new DateTimeOffset(c.Until.Value.Date.AddDays(1), c.Until.Value.Offset).ToUnixTimeMilliseconds()); }
        if (c.HasAttachments is not null) { where.Add("m.HasAttachments = @att"); p.Add("att", c.HasAttachments.Value); }
        if (c.Read == ReadFilter.Read) where.Add("m.IsRead = 1");
        if (c.Read == ReadFilter.Unread) where.Add("m.IsRead = 0");
        if (where.Count == 0) return Array.Empty<Message>();
        p.Add("limit", Math.Clamp(c.MaxResults, 1, 5000));
        var sql = $"SELECT {MessageRepository.Columns} FROM Messages m WHERE {string.Join(" AND ", where)} ORDER BY m.Date DESC LIMIT @limit";
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        return (await conn.QueryAsync<Message>(new CommandDefinition(sql, p, cancellationToken: ct)).ConfigureAwait(false)).AsList();
    }

    private async Task<IReadOnlyList<Message>> SearchRemoteAsync(Account account, SearchCriteria criteria, HashSet<(long, uint)> known, CancellationToken ct)
    {
        var folders = await _folders.GetByAccountAsync(account.Id, ct).ConfigureAwait(false);
        IEnumerable<Folder> targets;
        if (criteria.FolderId is not null) targets = folders.Where(f => f.Id == criteria.FolderId);
        else if (folders.FirstOrDefault(f => f.SpecialUse == SpecialFolder.All && f.IsSelectable) is { } all) targets = new[] { all }; // e.g. Gmail "All Mail"
        else targets = folders.Where(f => f.IsSelectable && f.SpecialUse is not SpecialFolder.Trash and not SpecialFolder.Junk and not SpecialFolder.Flagged)
            .OrderBy(f => f.SpecialUse switch { SpecialFolder.Inbox => 0, SpecialFolder.Sent => 1, SpecialFolder.Archive => 2, SpecialFolder.Drafts => 3, _ => 4 })
            .Take(RemoteFoldersPerAccount);

        return await _pool.RunAsync(account, SessionLane.Interactive, async session =>
        {
            var found = new List<Message>();
            foreach (var folder in targets)
            {
                ct.ThrowIfCancellationRequested();
                var status = await session.OpenFolderAsync(folder.FullName, false, ct).ConfigureAwait(false);
                var state = await _folders.GetSyncStateAsync(folder.Id, ct).ConfigureAwait(false);
                var uids = await session.SearchAsync(criteria, ct).ConfigureAwait(false);
                var missing = uids.Where(u => !known.Contains((folder.Id, u))).Take(RemoteResultsPerFolder).ToList();
                if (missing.Count == 0) continue;
                var summaries = await session.FetchSummariesAsync(missing, ct).ConfigureAwait(false);
                var msgs = summaries.Where(s => !s.Deleted && (criteria.HasAttachments is null || s.HasAttachments == criteria.HasAttachments))
                    .Select(s => SyncEngine.ToMessage(account, folder, s)).ToList();
                // Cache remote hits only when the folder cache belongs to the same UIDVALIDITY (keeps identities consistent).
                if ((state is null || state.UidValidity == status.UidValidity) && msgs.Count > 0)
                {
                    await _messages.UpsertAsync(msgs, ct).ConfigureAwait(false);
                    await _folders.RefreshCountsAsync(folder.Id, ct).ConfigureAwait(false);
                }
                found.AddRange(msgs);
            }
            return (IReadOnlyList<Message>)found;
        }, ct).ConfigureAwait(false);
    }
}

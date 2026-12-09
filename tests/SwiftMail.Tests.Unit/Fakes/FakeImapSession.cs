using MimeKit;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Imap;

namespace SwiftMail.Tests.Unit.Fakes;

/// <summary>In-memory IMAP server state shared by fake sessions (UID-based, like a real server).</summary>
public sealed class FakeImapServer
{
    public sealed class Mailbox
    {
        public required string Name { get; init; }
        public SpecialFolder Role { get; init; }
        public uint UidValidity { get; set; } = 1000;
        public uint UidNext { get; set; } = 1;
        public ulong ModSeq { get; set; } = 1;
        public SortedDictionary<uint, FakeMessage> Messages { get; } = new();

        public uint Add(FakeMessage m)
        {
            var uid = UidNext++;
            m.Uid = uid;
            m.ModSeq = ++ModSeq;
            Messages[uid] = m;
            return uid;
        }
    }

    public sealed class FakeMessage
    {
        public uint Uid { get; set; }
        public ulong ModSeq { get; set; }
        public string Subject { get; set; } = "";
        public string From { get; set; } = "remetente@example.com";
        public string? MessageId { get; set; }
        public string Body { get; set; } = "";
        public bool Seen { get; set; }
        public bool Flagged { get; set; }
        public bool HasAttachments { get; set; }
        public DateTimeOffset Date { get; set; } = DateTimeOffset.UtcNow;
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public Dictionary<string, Mailbox> Mailboxes { get; } = new(StringComparer.Ordinal);
    public bool CondStore { get; set; } = true;
    public List<string> Log { get; } = new();

    public Mailbox AddMailbox(string name, SpecialFolder role = SpecialFolder.None) => Mailboxes[name] = new Mailbox { Name = name, Role = role };

    public void SetFlag(string mailbox, uint uid, Action<FakeMessage> change)
    {
        var mb = Mailboxes[mailbox];
        change(mb.Messages[uid]);
        mb.Messages[uid].ModSeq = ++mb.ModSeq;
    }
}

public sealed class FakeImapSessionFactory(FakeImapServer server) : IImapSessionFactory
{
    public int Connections { get; private set; }
    public Exception? FailWith { get; set; }

    public Task<IImapSession> ConnectAsync(Account account, CancellationToken ct)
    {
        if (FailWith is not null) throw FailWith;
        Connections++;
        return Task.FromResult<IImapSession>(new FakeImapSession(server));
    }
}

public sealed class FakeImapSession(FakeImapServer server) : IImapSession
{
    private FakeImapServer.Mailbox? _open;

    public bool IsConnected { get; private set; } = true;
    public bool SupportsIdle => true;
    public bool SupportsCondStore => server.CondStore;

    private FakeImapServer.Mailbox Open => _open ?? throw new InvalidOperationException("no folder selected");

    public Task<IReadOnlyList<RemoteFolder>> ListFoldersAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RemoteFolder>>(server.Mailboxes.Values
            .Select(m => new RemoteFolder(m.Name, m.Name.Split('/').Last(), m.Name.Contains('/') ? m.Name[..m.Name.LastIndexOf('/')] : null, "/", m.Role, true, true)).ToList());

    public Task<RemoteFolderStatus> OpenFolderAsync(string fullName, bool writable, CancellationToken ct)
    {
        if (!server.Mailboxes.TryGetValue(fullName, out var mb)) throw new MailException(MailErrorKind.ServerRejected, "Pasta inexistente");
        _open = mb;
        server.Log.Add($"SELECT {fullName}");
        return Task.FromResult(new RemoteFolderStatus(mb.UidValidity, mb.UidNext, server.CondStore ? mb.ModSeq : 0, mb.Messages.Count, server.CondStore));
    }

    public Task<IReadOnlyList<uint>> SearchUidsAsync(uint minUid, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<uint>>(Open.Messages.Keys.Where(u => u >= minUid).ToList());

    public Task<IReadOnlyList<RemoteMessageSummary>> FetchSummariesAsync(IReadOnlyList<uint> uids, CancellationToken ct)
    {
        server.Log.Add($"FETCH {uids.Count}");
        return Task.FromResult<IReadOnlyList<RemoteMessageSummary>>(uids.Where(Open.Messages.ContainsKey).Select(u =>
        {
            var m = Open.Messages[u];
            return new RemoteMessageSummary
            {
                Uid = u, Subject = m.Subject, FromAddress = m.From, MessageId = m.MessageId, Date = m.Date, Seen = m.Seen, Flagged = m.Flagged,
                HasAttachments = m.HasAttachments, Size = m.Body.Length, To = "eu@example.org",
            };
        }).ToList());
    }

    public Task<IReadOnlyList<RemoteFlags>> FetchFlagsAsync(IReadOnlyList<uint> uids, ulong? changedSince, CancellationToken ct)
    {
        server.Log.Add(changedSince is null ? "FETCH FLAGS" : $"FETCH FLAGS CHANGEDSINCE {changedSince}");
        return Task.FromResult<IReadOnlyList<RemoteFlags>>(uids.Where(Open.Messages.ContainsKey).Select(u => Open.Messages[u])
            .Where(m => changedSince is null || m.ModSeq > changedSince)
            .Select(m => new RemoteFlags(m.Uid, m.Seen, m.Flagged, false, false, false)).ToList());
    }

    public Task<RemoteBody> FetchBodyAsync(uint uid, string inlineImageCacheDirectory, CancellationToken ct)
    {
        if (!Open.Messages.TryGetValue(uid, out var m)) throw new MailException(MailErrorKind.ServerRejected, "Mensagem não existe");
        server.Log.Add($"FETCH BODY {uid}");
        return Task.FromResult(new RemoteBody { Text = m.Body });
    }

    public Task DownloadPartAsync(uint uid, string partSpecifier, Stream destination, CancellationToken ct) => Task.CompletedTask;

    public Task SetFlagsAsync(IReadOnlyList<uint> uids, FlagKind flag, bool add, CancellationToken ct)
    {
        server.Log.Add($"STORE {string.Join(',', uids)} {(add ? "+" : "-")}{flag}");
        foreach (var u in uids)
            if (Open.Messages.TryGetValue(u, out var m))
            {
                if (flag == FlagKind.Seen) m.Seen = add;
                if (flag == FlagKind.Flagged) m.Flagged = add;
                m.ModSeq = ++Open.ModSeq;
            }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<uint, uint>> MoveAsync(IReadOnlyList<uint> uids, string destinationFullName, CancellationToken ct)
    {
        server.Log.Add($"MOVE {string.Join(',', uids)} {destinationFullName}");
        var dest = server.Mailboxes[destinationFullName];
        var map = new Dictionary<uint, uint>();
        foreach (var u in uids)
            if (Open.Messages.Remove(u, out var m)) map[u] = dest.Add(m);
        return Task.FromResult<IReadOnlyDictionary<uint, uint>>(map);
    }

    public Task ExpungeAsync(IReadOnlyList<uint> uids, CancellationToken ct)
    {
        server.Log.Add($"EXPUNGE {string.Join(',', uids)}");
        foreach (var u in uids) Open.Messages.Remove(u);
        return Task.CompletedTask;
    }

    public Task<uint?> AppendAsync(string folderFullName, MimeMessage message, bool seen, bool draft, CancellationToken ct)
    {
        var fm = new FakeImapServer.FakeMessage { Subject = message.Subject, MessageId = message.MessageId, Seen = seen, Body = message.TextBody ?? "" };
        foreach (var h in message.Headers) fm.Headers[h.Field] = h.Value;
        var uid = server.Mailboxes[folderFullName].Add(fm);
        server.Log.Add($"APPEND {folderFullName}");
        return Task.FromResult<uint?>(uid);
    }

    public Task<IReadOnlyList<uint>> SearchAsync(SearchCriteria criteria, CancellationToken ct)
    {
        server.Log.Add("SEARCH");
        var text = criteria.Text ?? criteria.Subject ?? "";
        return Task.FromResult<IReadOnlyList<uint>>(Open.Messages.Values
            .Where(m => m.Subject.Contains(text, StringComparison.OrdinalIgnoreCase) || m.Body.Contains(text, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Uid).ToList());
    }

    public Task<IReadOnlyList<uint>> SearchHeaderAsync(string header, string value, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<uint>>(Open.Messages.Values.Where(m => m.Headers.TryGetValue(header, out var v) && v.Contains(value, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Uid).ToList());

    public Task<MimeMessage> GetMessageAsync(uint uid, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> IdleAsync(CancellationToken done, CancellationToken ct) => Task.FromResult(false);

    public Task NoOpAsync(CancellationToken ct) => Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }
}

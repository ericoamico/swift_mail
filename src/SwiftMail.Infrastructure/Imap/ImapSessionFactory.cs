using Microsoft.Extensions.Logging;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Imap;

public sealed class ImapSessionFactory(ICredentialProvider credentials, ILogger<ImapSessionFactory> log) : IImapSessionFactory
{
    public async Task<IImapSession> ConnectAsync(Account account, CancellationToken ct)
    {
        var creds = await credentials.GetCredentialsAsync(account, forSmtp: false, forceRefresh: false, ct).ConfigureAwait(false);
        try
        {
            return await MailKitImapSession.ConnectAsync(account, creds, ct).ConfigureAwait(false);
        }
        catch (MailException ex) when (ex.Kind == MailErrorKind.AuthenticationFailed && account.AuthMethod == AuthMethod.OAuth2)
        {
            // The access token may have been revoked/expired early: refresh once and retry.
            log.LogInformation("IMAP OAuth login rejected for account {AccountId}; refreshing token", account.Id);
            creds = await credentials.GetCredentialsAsync(account, forSmtp: false, forceRefresh: true, ct).ConfigureAwait(false);
            return await MailKitImapSession.ConnectAsync(account, creds, ct).ConfigureAwait(false);
        }
    }
}

public enum SessionLane
{
    /// <summary>User-initiated work (open message, download attachment, actions). Never blocked by a long sync.</summary>
    Interactive,
    /// <summary>Background synchronisation.</summary>
    Background,
}

/// <summary>
/// Keeps at most one connection per (account, lane), serialises access with a semaphore, reconnects broken connections
/// and closes idle ones.
/// </summary>
public sealed class ImapSessionPool : IAsyncDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(4);
    private readonly IImapSessionFactory _factory;
    private readonly ILogger<ImapSessionPool> _log;
    private readonly Dictionary<(long, SessionLane), Slot> _slots = new();
    private readonly Timer _reaper;

    public ImapSessionPool(IImapSessionFactory factory, ILogger<ImapSessionPool> log)
    {
        _factory = factory;
        _log = log;
        _reaper = new Timer(_ => _ = ReapAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public IImapSession? Session;
        public DateTimeOffset LastUsed;
    }

    private Slot GetSlot(long accountId, SessionLane lane)
    {
        lock (_slots)
        {
            if (!_slots.TryGetValue((accountId, lane), out var slot)) _slots[(accountId, lane)] = slot = new Slot();
            return slot;
        }
    }

    public async Task<T> RunAsync<T>(Account account, SessionLane lane, Func<IImapSession, Task<T>> action, CancellationToken ct)
    {
        var slot = GetSlot(account.Id, lane);
        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                if (slot.Session is null || !slot.Session.IsConnected)
                {
                    if (slot.Session is not null) await SafeDispose(slot.Session).ConfigureAwait(false);
                    slot.Session = null;
                    slot.Session = await _factory.ConnectAsync(account, ct).ConfigureAwait(false);
                }
                try
                {
                    var result = await action(slot.Session).ConfigureAwait(false);
                    slot.LastUsed = DateTimeOffset.UtcNow;
                    return result;
                }
                catch (Exception ex) when (attempt == 0 && MailErrorMapper.IsConnectionBroken(ex) && !ct.IsCancellationRequested)
                {
                    _log.LogInformation("IMAP connection for account {AccountId} broke ({Type}); reconnecting", account.Id, ex.GetType().Name);
                    await SafeDispose(slot.Session).ConfigureAwait(false);
                    slot.Session = null;
                }
                catch (OperationCanceledException)
                {
                    // A cancelled IMAP command leaves the connection in an undefined state.
                    await SafeDispose(slot.Session).ConfigureAwait(false);
                    slot.Session = null;
                    throw;
                }
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public Task RunAsync(Account account, SessionLane lane, Func<IImapSession, Task> action, CancellationToken ct)
        => RunAsync(account, lane, async s => { await action(s).ConfigureAwait(false); return 0; }, ct);

    /// <summary>Disconnects every session of the account (after account edits or removal).</summary>
    public async Task ResetAccountAsync(long accountId)
    {
        List<Slot> slots;
        lock (_slots) slots = _slots.Where(kv => kv.Key.Item1 == accountId).Select(kv => kv.Value).ToList();
        foreach (var slot in slots)
        {
            await slot.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (slot.Session is not null) await SafeDispose(slot.Session).ConfigureAwait(false);
                slot.Session = null;
            }
            finally { slot.Gate.Release(); }
        }
    }

    private async Task ReapAsync()
    {
        List<Slot> slots;
        lock (_slots) slots = _slots.Values.ToList();
        foreach (var slot in slots)
        {
            if (slot.Session is null || DateTimeOffset.UtcNow - slot.LastUsed < IdleTimeout) continue;
            if (!await slot.Gate.WaitAsync(0).ConfigureAwait(false)) continue;
            try
            {
                if (slot.Session is not null && DateTimeOffset.UtcNow - slot.LastUsed >= IdleTimeout)
                {
                    await SafeDispose(slot.Session).ConfigureAwait(false);
                    slot.Session = null;
                }
            }
            finally { slot.Gate.Release(); }
        }
    }

    private static async Task SafeDispose(IImapSession? s)
    {
        if (s is null) return;
        try { await s.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
    }

    public async ValueTask DisposeAsync()
    {
        await _reaper.DisposeAsync().ConfigureAwait(false);
        List<Slot> slots;
        lock (_slots) slots = _slots.Values.ToList();
        foreach (var slot in slots) await SafeDispose(slot.Session).ConfigureAwait(false);
    }
}

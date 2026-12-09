using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Imap;

namespace SwiftMail.Infrastructure.Synchronization;

/// <summary>
/// Background synchronisation coordinator, independent of the UI. Guarantees at most one sync per account at a time,
/// schedules periodic syncs, listens with IMAP IDLE on the inbox and recovers after network loss.
/// </summary>
public sealed class SyncService : ISyncService, IAsyncDisposable
{
    private readonly IAccountRepository _accounts;
    private readonly IFolderRepository _folders;
    private readonly IMessageRepository _messages;
    private readonly SyncEngine _engine;
    private readonly ImapSessionPool _pool;
    private readonly IImapSessionFactory _factory;
    private readonly IAppSettingsService _settings;
    private readonly DraftSynchronizer _drafts;
    private readonly ILogger<SyncService> _log;

    private readonly ConcurrentDictionary<long, SemaphoreSlim> _accountLocks = new();
    private readonly ConcurrentDictionary<long, Task> _running = new();
    private readonly ConcurrentDictionary<long, AccountStatus> _status = new();
    private readonly ConcurrentDictionary<long, DateTimeOffset> _lastSync = new();
    private readonly ConcurrentDictionary<long, (CancellationTokenSource Cts, Task Task)> _idle = new();
    private CancellationTokenSource? _lifetime;
    private Task? _scheduler;

    public event EventHandler<AccountStatus>? AccountStatusChanged;
    public event EventHandler<NewMailEventArgs>? NewMail;
    public event EventHandler<FolderChangedEventArgs>? FolderChanged;

    public SyncService(IAccountRepository accounts, IFolderRepository folders, IMessageRepository messages, SyncEngine engine, ImapSessionPool pool,
        IImapSessionFactory factory, IAppSettingsService settings, DraftSynchronizer drafts, ILogger<SyncService> log)
    {
        _accounts = accounts;
        _folders = folders;
        _messages = messages;
        _engine = engine;
        _pool = pool;
        _factory = factory;
        _settings = settings;
        _drafts = drafts;
        _log = log;
    }

    private SyncOptions Options => new()
    {
        InitialSyncCount = Math.Clamp(_settings.Current.InitialSyncCount, 20, 5000),
        PrefetchBodyCount = Math.Clamp(_settings.Current.PrefetchBodyCount, 0, 2000),
        PrefetchMaxMessageBytes = Math.Clamp(_settings.Current.PrefetchMaxMessageKb, 16, 10240) * 1024L,
    };

    public void Start()
    {
        if (_lifetime is not null) return;
        _lifetime = new CancellationTokenSource();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _scheduler = Task.Run(() => SchedulerLoopAsync(_lifetime.Token));
        _ = Task.Run(ReloadAccountsAsync);
    }

    public async Task StopAsync()
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        if (_lifetime is null) return;
        _lifetime.Cancel();
        foreach (var (_, idle) in _idle) idle.Cts.Cancel();
        try { if (_scheduler is not null) await _scheduler.ConfigureAwait(false); } catch (OperationCanceledException) { }
        await Task.WhenAll(_idle.Values.Select(v => v.Task.ContinueWith(_ => { }))).ConfigureAwait(false);
        _idle.Clear();
        _lifetime.Dispose();
        _lifetime = null;
    }

    public AccountStatus GetStatus(long accountId) => _status.TryGetValue(accountId, out var s) ? s : new AccountStatus { AccountId = accountId, State = AccountConnectionState.Unknown };

    private void SetStatus(long accountId, AccountConnectionState state, string message)
    {
        var s = new AccountStatus
        {
            AccountId = accountId,
            State = state,
            Message = message,
            LastSync = _lastSync.TryGetValue(accountId, out var l) ? l : null,
        };
        _status[accountId] = s;
        AccountStatusChanged?.Invoke(this, s);
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable)
        {
            foreach (var id in _status.Keys) SetStatus(id, AccountConnectionState.Offline, "Sem conexão com a rede.");
            return;
        }
        _log.LogInformation("Network available again; resynchronising");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await ReloadAccountsAsync().ConfigureAwait(false);
            await SyncAllAsync().ConfigureAwait(false);
        });
    }

    private async Task SchedulerLoopAsync(CancellationToken ct)
    {
        // Initial sync shortly after start-up keeps the window responsive.
        try { await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        await SyncAllSafeAsync(ct).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await WaitTickAsync(timer, ct).ConfigureAwait(false))
        {
            if (!_settings.Current.AutoSyncEnabled) continue;
            IReadOnlyList<Account> accounts;
            try { accounts = await _accounts.GetAllAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Scheduler could not load accounts"); continue; }
            foreach (var account in accounts.Where(a => a.IsEnabled && a.SyncIntervalMinutes > 0))
            {
                var last = _lastSync.TryGetValue(account.Id, out var l) ? l : DateTimeOffset.MinValue;
                if (DateTimeOffset.UtcNow - last >= TimeSpan.FromMinutes(account.SyncIntervalMinutes))
                    _ = SyncAccountSafeAsync(account.Id, ct);
            }
        }
    }

    private static async Task<bool> WaitTickAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task SyncAllSafeAsync(CancellationToken ct)
    {
        try { await SyncAllAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Sync-all failed"); }
    }

    private async Task SyncAccountSafeAsync(long accountId, CancellationToken ct)
    {
        try { await SyncAccountAsync(accountId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* status already reported */ }
    }

    public async Task SyncAllAsync(CancellationToken ct = default)
    {
        var accounts = await _accounts.GetAllAsync(ct).ConfigureAwait(false);
        var tasks = accounts.Where(a => a.IsEnabled).Select(a => SyncAccountSafeAsync(a.Id, ct));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private readonly object _runLock = new();

    /// <summary>Joins an already running sync of the same account instead of starting a conflicting one.</summary>
    public Task SyncAccountAsync(long accountId, CancellationToken ct = default)
    {
        lock (_runLock)
        {
            if (_running.TryGetValue(accountId, out var existing) && !existing.IsCompleted) return existing;
            var task = RunAccountSyncAsync(accountId, ct);
            _running[accountId] = task;
            return task;
        }
    }

    private async Task RunAccountSyncAsync(long accountId, CancellationToken ct)
    {
        await Task.Yield();
        var gate = _accountLocks.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var account = await _accounts.GetAsync(accountId, ct).ConfigureAwait(false);
            if (account is null || !account.IsEnabled) return;
            SetStatus(accountId, AccountConnectionState.Connecting, "Conectando…");
            var options = Options;
            var newMail = new List<(Folder, IReadOnlyList<Message>)>();
            await _pool.RunAsync(account, SessionLane.Background, async session =>
            {
                SetStatus(accountId, AccountConnectionState.Syncing, "Sincronizando…");
                await _engine.ReplayPendingAsync(account, session, ct).ConfigureAwait(false);
                var folders = await _engine.SyncFolderListAsync(account, session, ct).ConfigureAwait(false);
                FolderChanged?.Invoke(this, new FolderChangedEventArgs { AccountId = accountId });
                foreach (var folder in OrderForSync(folders))
                {
                    ct.ThrowIfCancellationRequested();
                    var result = await _engine.SyncFolderAsync(account, folder, session, options, ct).ConfigureAwait(false);
                    if (result.NewMessages.Count > 0 || result.Updated > 0 || result.Removed > 0 || result.UidValidityChanged)
                        FolderChanged?.Invoke(this, new FolderChangedEventArgs { AccountId = accountId, FolderId = folder.Id });
                    if (folder.SpecialUse == SpecialFolder.Inbox && !result.WasInitialSync && result.NewMessages.Count > 0)
                    {
                        var fresh = result.NewMessages.Where(m => !m.IsRead && m.Date > DateTimeOffset.UtcNow.AddDays(-3)).ToList();
                        if (fresh.Count > 0) newMail.Add((folder, fresh));
                    }
                }
                await _drafts.PushDirtyDraftsAsync(account, session, ct).ConfigureAwait(false);
                foreach (var folder in folders.Where(f => f.SpecialUse is SpecialFolder.Inbox or SpecialFolder.Sent))
                {
                    var fetched = await _engine.PrefetchBodiesAsync(folder, session, options, ct).ConfigureAwait(false);
                    if (fetched > 0) FolderChanged?.Invoke(this, new FolderChangedEventArgs { AccountId = accountId, FolderId = folder.Id });
                }
            }, ct).ConfigureAwait(false);

            _lastSync[accountId] = DateTimeOffset.UtcNow;
            SetStatus(accountId, AccountConnectionState.Online, $"Sincronizado às {DateTime.Now:HH:mm}");
            foreach (var (folder, msgs) in newMail) NewMail?.Invoke(this, new NewMailEventArgs { Account = account, Folder = folder, Messages = msgs });
            EnsureIdle(account);
            await _messages.TrimBodyCacheAsync(_settings.Current.MaxBodyCacheMb * 1024L * 1024L, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetStatus(accountId, AccountConnectionState.Unknown, "Sincronização cancelada.");
            throw;
        }
        catch (MailException ex)
        {
            var state = ex.Kind switch
            {
                MailErrorKind.AuthenticationFailed or MailErrorKind.AuthorizationRevoked or MailErrorKind.OAuthNotConfigured => AccountConnectionState.AuthenticationRequired,
                MailErrorKind.Network or MailErrorKind.Dns or MailErrorKind.Timeout => AccountConnectionState.Offline,
                _ => AccountConnectionState.Error,
            };
            _log.LogWarning("Sync failed for account {AccountId}: {Kind}", accountId, ex.Kind);
            _lastSync[accountId] = DateTimeOffset.UtcNow; // back off until the next interval
            SetStatus(accountId, state, ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Unexpected sync failure for account {AccountId}", accountId);
            _lastSync[accountId] = DateTimeOffset.UtcNow;
            SetStatus(accountId, AccountConnectionState.Error, "Erro inesperado na sincronização. Veja o log de diagnóstico.");
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Important folders first; virtual "All mail"/"Flagged" folders are synced only on demand.</summary>
    private static IEnumerable<Folder> OrderForSync(IReadOnlyList<Folder> folders) => folders
        .Where(f => f.IsSelectable && f.SpecialUse is not SpecialFolder.All and not SpecialFolder.Flagged)
        .OrderBy(f => f.SpecialUse switch
        {
            SpecialFolder.Inbox => 0, SpecialFolder.Sent => 1, SpecialFolder.Drafts => 2, SpecialFolder.Archive => 3,
            SpecialFolder.None => 4, SpecialFolder.Junk => 5, SpecialFolder.Trash => 6, _ => 7,
        }).ThenBy(f => f.FullName, StringComparer.OrdinalIgnoreCase);

    public async Task SyncFolderAsync(long folderId, CancellationToken ct = default)
    {
        var folder = await _folders.GetAsync(folderId, ct).ConfigureAwait(false);
        if (folder is null || !folder.IsSelectable) return;
        var account = await _accounts.GetAsync(folder.AccountId, ct).ConfigureAwait(false);
        if (account is null) return;
        var gate = _accountLocks.GetOrAdd(account.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await _pool.RunAsync(account, SessionLane.Background, async s =>
            {
                await _engine.ReplayPendingAsync(account, s, ct).ConfigureAwait(false);
                var r = await _engine.SyncFolderAsync(account, folder, s, Options, ct).ConfigureAwait(false);
                if (folder.SpecialUse is SpecialFolder.Inbox or SpecialFolder.Sent) await _engine.PrefetchBodiesAsync(folder, s, Options, ct).ConfigureAwait(false);
                return r;
            }, ct).ConfigureAwait(false);
            FolderChanged?.Invoke(this, new FolderChangedEventArgs { AccountId = account.Id, FolderId = folderId });
            if (folder.SpecialUse == SpecialFolder.Inbox && !result.WasInitialSync)
            {
                var fresh = result.NewMessages.Where(m => !m.IsRead && m.Date > DateTimeOffset.UtcNow.AddDays(-3)).ToList();
                if (fresh.Count > 0) NewMail?.Invoke(this, new NewMailEventArgs { Account = account, Folder = folder, Messages = fresh });
            }
            if (GetStatus(account.Id).State != AccountConnectionState.Online)
            {
                _lastSync[account.Id] = DateTimeOffset.UtcNow;
                SetStatus(account.Id, AccountConnectionState.Online, $"Sincronizado às {DateTime.Now:HH:mm}");
            }
        }
        catch (MailException ex)
        {
            SetStatus(account.Id, ex.Kind is MailErrorKind.Network or MailErrorKind.Dns or MailErrorKind.Timeout ? AccountConnectionState.Offline : AccountConnectionState.Error, ex.Message);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Replays queued local changes for the account right away (best effort; keeps them queued when offline).</summary>
    public async Task FlushPendingAsync(long accountId, CancellationToken ct = default)
    {
        var account = await _accounts.GetAsync(accountId, ct).ConfigureAwait(false);
        if (account is null) return;
        var gate = _accountLocks.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false)) return; // the running sync will replay them
        try
        {
            await _pool.RunAsync(account, SessionLane.Interactive, s => _engine.ReplayPendingAsync(account, s, ct), ct).ConfigureAwait(false);
        }
        catch (MailException ex)
        {
            _log.LogInformation("Pending operations kept for later: {Kind}", ex.Kind);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<int> LoadOlderAsync(long folderId, int count, CancellationToken ct = default)
    {
        var folder = await _folders.GetAsync(folderId, ct).ConfigureAwait(false);
        if (folder is null) return 0;
        var account = await _accounts.GetAsync(folder.AccountId, ct).ConfigureAwait(false);
        if (account is null) return 0;
        var n = await _pool.RunAsync(account, SessionLane.Interactive, s => _engine.LoadOlderAsync(account, folder, s, count, ct), ct).ConfigureAwait(false);
        if (n > 0) FolderChanged?.Invoke(this, new FolderChangedEventArgs { AccountId = account.Id, FolderId = folderId });
        return n;
    }

    public async Task ReloadAccountsAsync()
    {
        IReadOnlyList<Account> accounts;
        try { accounts = await _accounts.GetAllAsync().ConfigureAwait(false); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not load accounts"); return; }
        var ids = accounts.Where(a => a.IsEnabled).Select(a => a.Id).ToHashSet();
        foreach (var (id, idle) in _idle)
        {
            if (ids.Contains(id)) continue;
            idle.Cts.Cancel();
            _idle.TryRemove(id, out _);
            _status.TryRemove(id, out _);
            await _pool.ResetAccountAsync(id).ConfigureAwait(false);
        }
    }

    /// <summary>Restarts the IDLE listener for an account (after its settings changed).</summary>
    public async Task ResetAccountAsync(long accountId)
    {
        if (_idle.TryRemove(accountId, out var idle)) idle.Cts.Cancel();
        await _pool.ResetAccountAsync(accountId).ConfigureAwait(false);
    }

    private void EnsureIdle(Account account)
    {
        if (_lifetime is null || _lifetime.IsCancellationRequested) return;
        if (_idle.TryGetValue(account.Id, out var existing) && !existing.Task.IsCompleted) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var task = Task.Run(() => IdleLoopAsync(account, cts.Token));
        _idle[account.Id] = (cts, task);
    }

    /// <summary>Dedicated connection waiting for INBOX changes via IMAP IDLE (RFC 2177), re-issued every 9 minutes.</summary>
    private async Task IdleLoopAsync(Account account, CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(30);
        while (!ct.IsCancellationRequested)
        {
            IImapSession? session = null;
            try
            {
                session = await _factory.ConnectAsync(account, ct).ConfigureAwait(false);
                if (!session.SupportsIdle)
                {
                    _log.LogInformation("Server for account {AccountId} has no IDLE; using periodic sync only", account.Id);
                    return;
                }
                var inbox = await _folders.GetSpecialAsync(account.Id, SpecialFolder.Inbox, ct).ConfigureAwait(false);
                if (inbox is null) return;
                await session.OpenFolderAsync(inbox.FullName, false, ct).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(30);
                while (!ct.IsCancellationRequested && session.IsConnected)
                {
                    using var done = new CancellationTokenSource(TimeSpan.FromMinutes(9));
                    var changed = await session.IdleAsync(done.Token, ct).ConfigureAwait(false);
                    if (changed)
                    {
                        try { await SyncFolderAsync(inbox.Id, ct).ConfigureAwait(false); }
                        catch (MailException) { /* reported via status */ }
                    }
                    else
                    {
                        await session.NoOpAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (MailException ex) when (ex.Kind is MailErrorKind.AuthenticationFailed or MailErrorKind.AuthorizationRevoked or MailErrorKind.OAuthNotConfigured)
            {
                return; // the regular sync reports the problem; no point hammering the server
            }
            catch (Exception ex)
            {
                _log.LogInformation("IDLE connection for account {AccountId} dropped ({Type}); retrying in {Delay}", account.Id, ex.GetType().Name, backoff);
            }
            finally
            {
                if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            }
            try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 900));
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

using Microsoft.Extensions.Logging;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Security;
using SwiftMail.Infrastructure.Smtp;
using SwiftMail.Infrastructure.Synchronization;

namespace SwiftMail.Infrastructure.Accounts;

public sealed class AccountService : IAccountService
{
    private readonly IAccountRepository _accounts;
    private readonly ISecretStore _secrets;
    private readonly IOAuthService _oauth;
    private readonly CredentialProvider _credentials;
    private readonly SmtpMailSender _smtp;
    private readonly ImapSessionPool _pool;
    private readonly ISyncService _sync;
    private readonly AppPaths _paths;
    private readonly ILogger<AccountService> _log;

    public event EventHandler? AccountsChanged;

    public AccountService(IAccountRepository accounts, ISecretStore secrets, IOAuthService oauth, CredentialProvider credentials, SmtpMailSender smtp,
        ImapSessionPool pool, ISyncService sync, AppPaths paths, ILogger<AccountService> log)
    {
        _accounts = accounts;
        _secrets = secrets;
        _oauth = oauth;
        _credentials = credentials;
        _smtp = smtp;
        _pool = pool;
        _sync = sync;
        _paths = paths;
        _log = log;
    }

    public Task<IReadOnlyList<Account>> GetAccountsAsync(CancellationToken ct = default) => _accounts.GetAllAsync(ct);

    public Task<Account?> GetAccountAsync(long id, CancellationToken ct = default) => _accounts.GetAsync(id, ct);

    public async Task<Account?> GetDefaultAccountAsync(CancellationToken ct = default)
    {
        var all = await _accounts.GetAllAsync(ct);
        return all.FirstOrDefault(a => a.IsDefault) ?? all.FirstOrDefault();
    }

    public static void Validate(Account a)
    {
        if (!AddressHelper.IsValidAddress(a.EmailAddress)) throw new MailException(MailErrorKind.InvalidInput, "Endereço de e-mail inválido.");
        if (string.IsNullOrWhiteSpace(a.ImapHost) || Uri.CheckHostName(a.ImapHost.Trim()) == UriHostNameType.Unknown)
            throw new MailException(MailErrorKind.InvalidInput, "Servidor IMAP inválido.");
        if (string.IsNullOrWhiteSpace(a.SmtpHost) || Uri.CheckHostName(a.SmtpHost.Trim()) == UriHostNameType.Unknown)
            throw new MailException(MailErrorKind.InvalidInput, "Servidor SMTP inválido.");
        if (a.ImapPort is < 1 or > 65535 || a.SmtpPort is < 1 or > 65535) throw new MailException(MailErrorKind.InvalidInput, "Porta inválida (1–65535).");
        if (a.AuthMethod == AuthMethod.OAuth2 && string.IsNullOrWhiteSpace(a.OAuthProviderId))
            throw new MailException(MailErrorKind.InvalidInput, "Selecione o provedor OAuth.");
        if (a.SyncIntervalMinutes is < 0 or > 1440) throw new MailException(MailErrorKind.InvalidInput, "Intervalo de sincronização inválido (0–1440 minutos).");
        a.ImapHost = a.ImapHost.Trim();
        a.SmtpHost = a.SmtpHost.Trim();
        a.EmailAddress = a.EmailAddress.Trim();
        if (string.IsNullOrWhiteSpace(a.ImapUsername)) a.ImapUsername = a.EmailAddress;
        if (string.IsNullOrWhiteSpace(a.SmtpUsername)) a.SmtpUsername = a.ImapUsername;
        if (string.IsNullOrWhiteSpace(a.DisplayName)) a.DisplayName = a.EmailAddress;
    }

    public async Task TestConnectionAsync(Account account, string? password, TokenSet? tokens, IProgress<string>? progress, CancellationToken ct = default)
    {
        Validate(account);
        MailCredentials Creds(bool smtp) => account.AuthMethod == AuthMethod.OAuth2
            ? new MailCredentials { Username = smtp ? account.SmtpUsername : account.ImapUsername, AccessToken = tokens?.AccessToken ?? throw new MailException(MailErrorKind.AuthorizationRevoked, "Autorize a conta antes de testar.") }
            : new MailCredentials { Username = smtp ? account.SmtpUsername : account.ImapUsername, Password = password };

        progress?.Report($"Conectando ao servidor IMAP {account.ImapHost}…");
        var session = await MailKitImapSession.ConnectAsync(account, Creds(false), ct);
        await using (session)
        {
            progress?.Report("Listando pastas…");
            await session.ListFoldersAsync(ct);
        }
        progress?.Report($"Conectando ao servidor SMTP {account.SmtpHost}…");
        await _smtp.TestAsync(account, Creds(true), ct);
        progress?.Report("Conexão verificada com sucesso.");
    }

    public async Task<Account> AddAccountAsync(Account account, string? password, TokenSet? tokens, CancellationToken ct = default)
    {
        Validate(account);
        var existing = await _accounts.GetAllAsync(ct);
        if (existing.Any(a => a.EmailAddress.Equals(account.EmailAddress, StringComparison.OrdinalIgnoreCase)))
            throw new MailException(MailErrorKind.InvalidInput, "Esta conta já está cadastrada.");
        await _accounts.InsertAsync(account, ct);
        try
        {
            if (account.AuthMethod == AuthMethod.OAuth2)
            {
                if (tokens is null) throw new MailException(MailErrorKind.AuthorizationRevoked, "Autorização OAuth ausente.");
                await _credentials.SaveTokensAsync(account.Id, tokens, ct);
            }
            else if (!string.IsNullOrEmpty(password))
            {
                await _secrets.SetAsync(CredentialProvider.PasswordKey(account.Id), password, ct);
            }
        }
        catch
        {
            await _accounts.DeleteAsync(account.Id, CancellationToken.None);
            throw;
        }
        AccountsChanged?.Invoke(this, EventArgs.Empty);
        _ = Task.Run(() => _sync.SyncAccountAsync(account.Id));
        return account;
    }

    public async Task UpdateAccountAsync(Account account, string? newPassword, CancellationToken ct = default)
    {
        Validate(account);
        await _accounts.UpdateAsync(account, ct);
        if (newPassword is not null && account.AuthMethod == AuthMethod.Password)
            await _secrets.SetAsync(CredentialProvider.PasswordKey(account.Id), newPassword, ct);
        if (account.AuthMethod == AuthMethod.Password) await _secrets.DeleteAsync(CredentialProvider.TokenKey(account.Id), ct);
        await _pool.ResetAccountAsync(account.Id);
        if (_sync is SyncService s) await s.ResetAccountAsync(account.Id);
        AccountsChanged?.Invoke(this, EventArgs.Empty);
        _ = Task.Run(() => _sync.SyncAccountAsync(account.Id));
    }

    public async Task RemoveAccountAsync(long accountId, CancellationToken ct = default)
    {
        var account = await _accounts.GetAsync(accountId, ct);
        if (account is null) return;
        if (account.AuthMethod == AuthMethod.OAuth2) await TryRevokeAsync(account, ct);
        await _pool.ResetAccountAsync(accountId);
        if (_sync is SyncService s) await s.ResetAccountAsync(accountId);
        await _accounts.DeleteAsync(accountId, ct);
        await _secrets.DeleteByPrefixAsync($"account:{accountId}:", ct);
        await _sync.ReloadAccountsAsync();
        AccountsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetDefaultAsync(long accountId, CancellationToken ct = default)
    {
        await _accounts.SetDefaultAsync(accountId, ct);
        AccountsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task ReauthorizeAsync(long accountId, CancellationToken ct = default)
    {
        var account = await _accounts.GetAsync(accountId, ct) ?? throw new MailException(MailErrorKind.InvalidInput, "Conta não encontrada.");
        if (account.AuthMethod != AuthMethod.OAuth2 || account.OAuthProviderId is null)
            throw new MailException(MailErrorKind.InvalidInput, "Esta conta não usa OAuth.");
        var tokens = await _oauth.AuthorizeAsync(account.OAuthProviderId, account.EmailAddress, ct);
        await _credentials.SaveTokensAsync(account.Id, tokens, ct);
        await _pool.ResetAccountAsync(account.Id);
        if (_sync is SyncService s) await s.ResetAccountAsync(account.Id);
        AccountsChanged?.Invoke(this, EventArgs.Empty);
        _ = Task.Run(() => _sync.SyncAccountAsync(account.Id));
    }

    public async Task DisconnectAsync(long accountId, CancellationToken ct = default)
    {
        var account = await _accounts.GetAsync(accountId, ct);
        if (account is null) return;
        await TryRevokeAsync(account, ct);
        await _secrets.DeleteAsync(CredentialProvider.TokenKey(accountId), ct);
        await _pool.ResetAccountAsync(accountId);
        if (_sync is SyncService s) await s.ResetAccountAsync(accountId);
        AccountsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task TryRevokeAsync(Account account, CancellationToken ct)
    {
        try
        {
            var tokens = await _credentials.LoadTokensAsync(account.Id, ct);
            var token = tokens?.RefreshToken ?? tokens?.AccessToken;
            if (token is not null && account.OAuthProviderId is not null) await _oauth.RevokeAsync(account.OAuthProviderId, token, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogInformation("Token revocation skipped: {Type}", ex.GetType().Name);
        }
    }
}

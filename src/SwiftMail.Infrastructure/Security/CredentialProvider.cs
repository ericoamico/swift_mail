using System.Collections.Concurrent;
using System.Text.Json;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Security;

/// <summary>Supplies login credentials from the encrypted secret store; refreshes OAuth tokens transparently.</summary>
public sealed class CredentialProvider(ISecretStore secrets, IOAuthService oauth) : ICredentialProvider
{
    private static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(3);
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _locks = new();

    public static string PasswordKey(long accountId) => $"account:{accountId}:password";
    public static string TokenKey(long accountId) => $"account:{accountId}:oauth";

    public async Task<MailCredentials> GetCredentialsAsync(Account account, bool forSmtp, bool forceRefresh, CancellationToken ct = default)
    {
        var username = forSmtp ? account.SmtpUsername : account.ImapUsername;
        if (string.IsNullOrWhiteSpace(username)) username = account.EmailAddress;

        if (account.AuthMethod == AuthMethod.Password)
            return new MailCredentials { Username = username, Password = await secrets.GetAsync(PasswordKey(account.Id), ct) };

        var gate = _locks.GetOrAdd(account.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var tokens = await LoadTokensAsync(account.Id, ct)
                ?? throw new MailException(MailErrorKind.AuthorizationRevoked, "Esta conta precisa ser autorizada. Use \"Autorizar novamente\" nas configurações da conta.");
            if (forceRefresh || tokens.IsExpired(RefreshSkew, DateTimeOffset.UtcNow))
            {
                if (string.IsNullOrEmpty(tokens.RefreshToken))
                    throw new MailException(MailErrorKind.AuthorizationRevoked, "A autorização desta conta expirou. Autorize a conta novamente.");
                tokens = await oauth.RefreshAsync(account.OAuthProviderId ?? "", tokens.RefreshToken, ct);
                await SaveTokensAsync(account.Id, tokens, ct);
            }
            return new MailCredentials { Username = username, AccessToken = tokens.AccessToken };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<TokenSet?> LoadTokensAsync(long accountId, CancellationToken ct)
    {
        var json = await secrets.GetAsync(TokenKey(accountId), ct);
        return json is null ? null : JsonSerializer.Deserialize<TokenSet>(json);
    }

    public Task SaveTokensAsync(long accountId, TokenSet tokens, CancellationToken ct)
        => secrets.SetAsync(TokenKey(accountId), JsonSerializer.Serialize(tokens), ct);
}

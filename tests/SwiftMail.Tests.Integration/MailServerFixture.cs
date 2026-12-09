using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Security;
using SwiftMail.Tests.Unit;

namespace SwiftMail.Tests.Integration;

/// <summary>
/// Settings of the local test mail servers created by tests/integration/setup-mail-servers.sh (Dovecot + Postfix with a
/// local test CA). Read from environment variables, or from the env file the script writes. Never real accounts.
/// </summary>
public sealed class MailServerSettings
{
    private static readonly Lazy<MailServerSettings?> Instance = new(Load);
    public static MailServerSettings? Current => Instance.Value;

    public required string Host { get; init; }
    public int ImapsPort { get; init; }
    public int ImapStartTlsPort { get; init; }
    public int SmtpsPort { get; init; }
    public int SubmissionPort { get; init; }
    public required string User1 { get; init; }
    public required string Pass1 { get; init; }
    public required string User2 { get; init; }
    public required string Pass2 { get; init; }

    private static MailServerSettings? Load()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var file = Environment.GetEnvironmentVariable("SWIFTMAIL_IT_ENV") ?? "/tmp/swiftmail-it/it.env";
        if (File.Exists(file))
        {
            try
            {
                foreach (var line in File.ReadAllLines(file))
                {
                    var eq = line.IndexOf('=');
                    if (eq > 0) values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
                }
            }
            catch (UnauthorizedAccessException) { }
        }
        string? Get(string k) => Environment.GetEnvironmentVariable(k) ?? values.GetValueOrDefault(k);
        if (Get("SWIFTMAIL_IT_HOST") is not { Length: > 0 } host || Get("SWIFTMAIL_IT_USER1") is not { } u1 || Get("SWIFTMAIL_IT_PASS1") is not { } p1)
            return null;
        return new MailServerSettings
        {
            Host = host,
            ImapsPort = int.Parse(Get("SWIFTMAIL_IT_IMAPS_PORT") ?? "993"),
            ImapStartTlsPort = int.Parse(Get("SWIFTMAIL_IT_IMAP_STARTTLS_PORT") ?? "143"),
            SmtpsPort = int.Parse(Get("SWIFTMAIL_IT_SMTPS_PORT") ?? "465"),
            SubmissionPort = int.Parse(Get("SWIFTMAIL_IT_SUBMISSION_PORT") ?? "587"),
            User1 = u1,
            Pass1 = p1,
            User2 = Get("SWIFTMAIL_IT_USER2") ?? u1,
            Pass2 = Get("SWIFTMAIL_IT_PASS2") ?? p1,
        };
    }
}

/// <summary>Fact that is skipped (with a clear reason) when the local test mail servers are not configured.</summary>
public sealed class MailServerFactAttribute : FactAttribute
{
    public MailServerFactAttribute()
    {
        if (MailServerSettings.Current is null)
            Skip = "Servidores de teste não configurados. Execute tests/integration/setup-mail-servers.sh (Linux, root) ou defina SWIFTMAIL_IT_*.";
    }
}

/// <summary>Per-test environment: temporary database, encrypted secret store and real MailKit sessions.</summary>
public sealed class MailTestContext : IAsyncDisposable
{
    public required TestDatabase Data { get; init; }
    public required SecretStore Secrets { get; init; }
    public required CredentialProvider Credentials { get; init; }
    public required ImapSessionFactory Factory { get; init; }
    public static MailServerSettings S => MailServerSettings.Current!;

    public static async Task<MailTestContext> CreateAsync()
    {
        var data = await TestDatabase.CreateAsync();
        var secrets = new SecretStore(data.Db, new TestSecretProtector());
        var creds = new CredentialProvider(secrets, new NoOAuth());
        return new MailTestContext
        {
            Data = data,
            Secrets = secrets,
            Credentials = creds,
            Factory = new ImapSessionFactory(creds, NullLogger<ImapSessionFactory>.Instance),
        };
    }

    public async Task<Account> AddAccountAsync(string user, string password, ConnectionSecurity imapSecurity = ConnectionSecurity.SslOnConnect,
        ConnectionSecurity smtpSecurity = ConnectionSecurity.SslOnConnect)
    {
        var account = new Account
        {
            DisplayName = user, EmailAddress = user, SenderName = user.Split('@')[0],
            ImapHost = S.Host, ImapPort = imapSecurity == ConnectionSecurity.SslOnConnect ? S.ImapsPort : S.ImapStartTlsPort, ImapSecurity = imapSecurity, ImapUsername = user,
            SmtpHost = S.Host, SmtpPort = smtpSecurity == ConnectionSecurity.SslOnConnect ? S.SmtpsPort : S.SubmissionPort, SmtpSecurity = smtpSecurity, SmtpUsername = user,
            AuthMethod = AuthMethod.Password, SyncIntervalMinutes = 10,
        };
        account.Id = await new AccountRepository(Data.Db).InsertAsync(account);
        await Secrets.SetAsync(CredentialProvider.PasswordKey(account.Id), password);
        return account;
    }

    public async ValueTask DisposeAsync() => await Data.DisposeAsync();

    private sealed class NoOAuth : IOAuthService
    {
        public IReadOnlyList<OAuthProviderInfo> GetProviders() => Array.Empty<OAuthProviderInfo>();
        public bool IsConfigured(string providerId) => false;
        public Task<TokenSet> AuthorizeAsync(string providerId, string? loginHint, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TokenSet> RefreshAsync(string providerId, string refreshToken, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RevokeAsync(string providerId, string token, CancellationToken ct = default) => Task.CompletedTask;
    }
}

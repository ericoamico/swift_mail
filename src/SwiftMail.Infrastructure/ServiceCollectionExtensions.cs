using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using SwiftMail.Core.Interfaces;
using SwiftMail.Infrastructure.Accounts;
using SwiftMail.Infrastructure.Contacts;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Mail;
using SwiftMail.Infrastructure.OAuth;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Providers;
using SwiftMail.Infrastructure.Search;
using SwiftMail.Infrastructure.Security;
using SwiftMail.Infrastructure.Smtp;
using SwiftMail.Infrastructure.Synchronization;
using SwiftMail.Infrastructure.Updates;

namespace SwiftMail.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers every infrastructure service. The host must also register <see cref="ISecretProtector"/>,
    /// <see cref="IBrowserLauncher"/> and <see cref="INotificationService"/> (platform-specific).
    /// </summary>
    public static IServiceCollection AddSwiftMailInfrastructure(this IServiceCollection services, AppPaths paths, UpdateOptions? updateOptions = null)
    {
        services.AddSingleton(paths);
        services.AddSingleton(updateOptions ?? new UpdateOptions());
        services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        })
        { Timeout = TimeSpan.FromMinutes(10) });

        services.AddSingleton<SqliteDatabase>();
        services.AddSingleton<IAccountRepository, AccountRepository>();
        services.AddSingleton<IFolderRepository, FolderRepository>();
        services.AddSingleton<IMessageRepository, MessageRepository>();
        services.AddSingleton<IContactRepository, ContactRepository>();
        services.AddSingleton<IDraftRepository, DraftRepository>();
        services.AddSingleton<IPendingOperationRepository, PendingOperationRepository>();
        services.AddSingleton<ISettingsStore, SettingsStore>();
        services.AddSingleton<ISecretStore, SecretStore>();
        services.AddSingleton<IAppSettingsService, AppSettingsService>();

        services.AddSingleton(sp =>
        {
            var trust = new CertificateTrust(sp.GetRequiredService<ISettingsStore>());
            CertificateTrust.Shared = trust;
            return trust;
        });
        services.TryAddSingleton(BundledOAuthClients.Empty);
        services.AddSingleton<OAuthClientConfigStore>();
        services.AddSingleton<IOAuthService, OAuthService>();
        services.AddSingleton<CredentialProvider>();
        services.AddSingleton<ICredentialProvider>(sp => sp.GetRequiredService<CredentialProvider>());

        services.AddSingleton<IHtmlSanitizerService, HtmlSanitizerService>();
        services.AddSingleton<MimeMessageBuilder>();
        services.AddSingleton<IImapSessionFactory, ImapSessionFactory>();
        services.AddSingleton<ImapSessionPool>();
        services.AddSingleton<SmtpMailSender>();
        services.AddSingleton<IMailSender>(sp => sp.GetRequiredService<SmtpMailSender>());

        services.AddSingleton<SyncEngine>();
        services.AddSingleton<DraftSynchronizer>();
        services.AddSingleton<SyncService>();
        services.AddSingleton<ISyncService>(sp => sp.GetRequiredService<SyncService>());

        services.AddSingleton<IMessageService, MessageService>();
        services.AddSingleton<IComposeService, ComposeService>();
        services.AddSingleton<ISearchService, SearchService>();
        services.AddSingleton<IContactService, ContactService>();
        services.AddSingleton<IAccountService, AccountService>();

        services.AddSingleton<IDnsResolver, DnsClientResolver>();
        services.AddSingleton<IServerProber, MailKitServerProber>();
        services.AddSingleton<IDiscoveryService, DiscoveryService>();
        services.AddSingleton<IUpdateService, GitHubUpdateService>();
        return services;
    }
}

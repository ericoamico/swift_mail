using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;

namespace SwiftMail.Core.Interfaces;

public interface IAccountService
{
    event EventHandler? AccountsChanged;
    Task<IReadOnlyList<Account>> GetAccountsAsync(CancellationToken ct = default);
    Task<Account?> GetAccountAsync(long id, CancellationToken ct = default);
    Task<Account?> GetDefaultAccountAsync(CancellationToken ct = default);
    /// <summary>Validates IMAP and SMTP with the given credentials without saving anything.</summary>
    Task TestConnectionAsync(Account account, string? password, TokenSet? tokens, IProgress<string>? progress, CancellationToken ct = default);
    Task<Account> AddAccountAsync(Account account, string? password, TokenSet? tokens, CancellationToken ct = default);
    /// <summary>Saves settings. When <paramref name="newPassword"/> is non-null the stored password is replaced.</summary>
    Task UpdateAccountAsync(Account account, string? newPassword, CancellationToken ct = default);
    Task RemoveAccountAsync(long accountId, CancellationToken ct = default);
    Task SetDefaultAsync(long accountId, CancellationToken ct = default);
    /// <summary>Runs the OAuth flow again (e.g. after revocation) and stores the new tokens.</summary>
    Task ReauthorizeAsync(long accountId, CancellationToken ct = default);
    /// <summary>Revokes (best effort) and forgets the OAuth tokens of the account.</summary>
    Task DisconnectAsync(long accountId, CancellationToken ct = default);
}

public interface ICredentialProvider
{
    /// <summary>Returns credentials for IMAP/SMTP, refreshing the OAuth access token when needed.</summary>
    Task<MailCredentials> GetCredentialsAsync(Account account, bool forSmtp, bool forceRefresh, CancellationToken ct = default);
}

public sealed record OAuthProviderInfo(string Id, string DisplayName, bool IsConfigured, string? ConfigurationHelp);

public interface IOAuthService
{
    IReadOnlyList<OAuthProviderInfo> GetProviders();
    bool IsConfigured(string providerId);
    /// <summary>Authorization Code + PKCE using the system browser and a loopback redirect.</summary>
    Task<TokenSet> AuthorizeAsync(string providerId, string? loginHint, CancellationToken ct = default);
    Task<TokenSet> RefreshAsync(string providerId, string refreshToken, CancellationToken ct = default);
    Task RevokeAsync(string providerId, string token, CancellationToken ct = default);
}

public interface IBrowserLauncher
{
    void Open(Uri uri);
}

public interface IDiscoveryService
{
    Task<DiscoveryResult?> DiscoverAsync(string emailAddress, IProgress<string>? progress, CancellationToken ct = default);
}

public interface ISyncService
{
    event EventHandler<AccountStatus>? AccountStatusChanged;
    event EventHandler<NewMailEventArgs>? NewMail;
    event EventHandler<FolderChangedEventArgs>? FolderChanged;

    /// <summary>Starts periodic sync and IMAP IDLE listeners.</summary>
    void Start();
    Task StopAsync();
    Task SyncAccountAsync(long accountId, CancellationToken ct = default);
    Task SyncAllAsync(CancellationToken ct = default);
    Task SyncFolderAsync(long folderId, CancellationToken ct = default);
    /// <summary>Extends the local window of a folder with up to <paramref name="count"/> older messages.</summary>
    Task<int> LoadOlderAsync(long folderId, int count, CancellationToken ct = default);
    AccountStatus GetStatus(long accountId);
    /// <summary>Replays queued local changes (read/flag/move/delete) on the server right away when online.</summary>
    Task FlushPendingAsync(long accountId, CancellationToken ct = default);
    /// <summary>Called when accounts are added/removed so listeners are restarted.</summary>
    Task ReloadAccountsAsync();
}

public interface IMessageService
{
    Task<IReadOnlyList<Message>> GetMessagesAsync(long folderId, int offset, int limit, CancellationToken ct = default);
    Task<MessageContent> GetContentAsync(long messageId, bool allowRemoteImages, CancellationToken ct = default);
    Task SetReadAsync(IReadOnlyList<long> messageIds, bool isRead, CancellationToken ct = default);
    Task SetFlaggedAsync(IReadOnlyList<long> messageIds, bool isFlagged, CancellationToken ct = default);
    Task DeleteAsync(IReadOnlyList<long> messageIds, CancellationToken ct = default);
    Task ArchiveAsync(IReadOnlyList<long> messageIds, CancellationToken ct = default);
    Task MoveAsync(IReadOnlyList<long> messageIds, long targetFolderId, CancellationToken ct = default);
    /// <summary>Downloads the attachment into the local cache (if needed) and returns its path.</summary>
    Task<string> GetAttachmentFileAsync(long attachmentId, CancellationToken ct = default);
    Task SaveAttachmentAsync(long attachmentId, string destinationPath, CancellationToken ct = default);
}

public interface IComposeService
{
    Task<Draft> CreateDraftAsync(ComposeMode mode, long? sourceMessageId, long? accountId, CancellationToken ct = default);
    /// <summary>Persists locally and, when possible, to the server Drafts folder.</summary>
    Task<DraftSaveResult> SaveDraftAsync(Draft draft, bool uploadToServer, CancellationToken ct = default);
    Task SendAsync(Draft draft, IProgress<SendProgress>? progress, CancellationToken ct = default);
    Task DeleteDraftAsync(Draft draft, CancellationToken ct = default);
    Task<IReadOnlyList<Draft>> GetLocalDraftsAsync(CancellationToken ct = default);
}

public sealed record DraftSaveResult(bool SavedLocally, bool SavedOnServer, bool ConflictDetected, string Message);

public interface IMailSender
{
    /// <summary>Sends via SMTP. Completes only after the server accepted the message.</summary>
    Task SendAsync(OutgoingMessage message, IProgress<SendProgress>? progress, CancellationToken ct = default);
}

public interface ISearchService
{
    Task<IReadOnlyList<SearchHit>> SearchAsync(SearchCriteria criteria, IProgress<SearchUpdate>? progress, CancellationToken ct = default);
}

public interface IContactService
{
    Task<IReadOnlyList<Contact>> GetAllAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Contact>> SearchAsync(string query, CancellationToken ct = default);
    Task<Contact> SaveAsync(Contact contact, CancellationToken ct = default);
    Task DeleteAsync(long id, CancellationToken ct = default);
    /// <summary>Address book entries first, then frequent correspondents from cached mail.</summary>
    Task<IReadOnlyList<Contact>> SuggestAsync(string prefix, int limit, CancellationToken ct = default);
    Task<int> ImportAsync(string path, CancellationToken ct = default);
    Task ExportAsync(string path, CancellationToken ct = default);
    Task<Contact> AddFromAddressAsync(string name, string email, CancellationToken ct = default);
}

public interface IUpdateService
{
    Version CurrentVersion { get; }
    Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default);
    /// <summary>Downloads and verifies (SHA-256) the update. Returns the path of the verified executable.</summary>
    Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct = default);
}

public interface IHtmlSanitizerService
{
    /// <summary>Removes active content. Remote resources are blocked unless <paramref name="allowRemoteContent"/>.</summary>
    (string Html, bool BlockedRemoteContent) Sanitize(string html, bool allowRemoteContent, IReadOnlyDictionary<string, string>? inlineImages = null);
    string HtmlToText(string html);
}

public interface INotificationService
{
    void NotifyNewMail(Account account, IReadOnlyList<Message> messages);
    void NotifyInfo(string title, string text);
    void NotifyError(string title, string text);
}

public interface IAppSettingsService
{
    AppSettings Current { get; }
    Task LoadAsync(CancellationToken ct = default);
    Task SaveAsync(CancellationToken ct = default);
    event EventHandler? Changed;
}

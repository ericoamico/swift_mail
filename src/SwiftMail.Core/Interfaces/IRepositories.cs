using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;

namespace SwiftMail.Core.Interfaces;

public interface IAccountRepository
{
    Task<IReadOnlyList<Account>> GetAllAsync(CancellationToken ct = default);
    Task<Account?> GetAsync(long id, CancellationToken ct = default);
    Task<long> InsertAsync(Account account, CancellationToken ct = default);
    Task UpdateAsync(Account account, CancellationToken ct = default);
    /// <summary>Deletes the account and (by cascade) every cached folder, message, body and attachment row.</summary>
    Task DeleteAsync(long id, CancellationToken ct = default);
    Task SetDefaultAsync(long id, CancellationToken ct = default);
}

public interface IFolderRepository
{
    Task<IReadOnlyList<Folder>> GetByAccountAsync(long accountId, CancellationToken ct = default);
    Task<Folder?> GetAsync(long id, CancellationToken ct = default);
    Task<Folder?> GetByFullNameAsync(long accountId, string fullName, CancellationToken ct = default);
    Task<Folder?> GetSpecialAsync(long accountId, SpecialFolder role, CancellationToken ct = default);
    /// <summary>Inserts or updates by (AccountId, FullName). Returns the folder id.</summary>
    Task<long> UpsertAsync(Folder folder, CancellationToken ct = default);
    Task DeleteAsync(long id, CancellationToken ct = default);
    Task<FolderSyncState?> GetSyncStateAsync(long folderId, CancellationToken ct = default);
    Task SaveSyncStateAsync(FolderSyncState state, CancellationToken ct = default);
    /// <summary>Recomputes cached unread/total counters from the Messages table.</summary>
    Task RefreshCountsAsync(long folderId, CancellationToken ct = default);
}

public sealed record UpsertResult(long Id, uint Uid, bool IsNew);

public interface IMessageRepository
{
    Task<IReadOnlyList<Message>> GetByFolderAsync(long folderId, int offset, int limit, CancellationToken ct = default);
    Task<IReadOnlyList<Message>> GetByFoldersAsync(IReadOnlyCollection<long> folderIds, int offset, int limit, CancellationToken ct = default);
    Task<int> CountByFolderAsync(long folderId, CancellationToken ct = default);
    Task<Message?> GetAsync(long id, CancellationToken ct = default);
    Task<IReadOnlyList<Message>> GetManyAsync(IEnumerable<long> ids, CancellationToken ct = default);
    Task<Message?> GetByUidAsync(long folderId, uint uid, CancellationToken ct = default);
    Task<IReadOnlyList<uint>> GetUidsAsync(long folderId, CancellationToken ct = default);
    Task<IReadOnlyList<UpsertResult>> UpsertAsync(IReadOnlyList<Message> messages, CancellationToken ct = default);
    Task UpdateFlagsAsync(long folderId, uint uid, bool isRead, bool isFlagged, bool isAnswered, CancellationToken ct = default);
    Task SetReadAsync(IEnumerable<long> ids, bool isRead, CancellationToken ct = default);
    Task SetFlaggedAsync(IEnumerable<long> ids, bool isFlagged, CancellationToken ct = default);
    Task DeleteByUidsAsync(long folderId, IEnumerable<uint> uids, CancellationToken ct = default);
    Task DeleteAsync(IEnumerable<long> ids, CancellationToken ct = default);
    Task DeleteFolderMessagesAsync(long folderId, CancellationToken ct = default);
    Task SaveBodyAsync(MessageBody body, string preview, IReadOnlyList<Attachment> attachments, CancellationToken ct = default);
    Task<MessageBody?> GetBodyAsync(long messageId, CancellationToken ct = default);
    Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(long messageId, CancellationToken ct = default);
    Task<Attachment?> GetAttachmentAsync(long attachmentId, CancellationToken ct = default);
    Task SetAttachmentLocalPathAsync(long attachmentId, string? localPath, CancellationToken ct = default);
    Task<IReadOnlyList<Message>> GetWithoutBodyAsync(long folderId, int limit, CancellationToken ct = default);
    /// <summary>Drops cached bodies of the oldest messages until the body cache is below <paramref name="maxBytes"/>.</summary>
    Task<int> TrimBodyCacheAsync(long maxBytes, CancellationToken ct = default);
    Task<IReadOnlyList<(string Name, string Address, int Count)>> GetFrequentCorrespondentsAsync(string prefix, int limit, CancellationToken ct = default);
}

public interface IContactRepository
{
    Task<IReadOnlyList<Contact>> GetAllAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Contact>> SearchAsync(string query, int limit, CancellationToken ct = default);
    Task<Contact?> GetAsync(long id, CancellationToken ct = default);
    Task<Contact?> GetByEmailAsync(string email, CancellationToken ct = default);
    Task<long> InsertAsync(Contact contact, CancellationToken ct = default);
    Task UpdateAsync(Contact contact, CancellationToken ct = default);
    Task DeleteAsync(long id, CancellationToken ct = default);
}

public interface IDraftRepository
{
    Task<IReadOnlyList<Draft>> GetAllAsync(CancellationToken ct = default);
    Task<Draft?> GetAsync(long id, CancellationToken ct = default);
    Task<Draft?> GetByKeyAsync(string draftKey, CancellationToken ct = default);
    Task<long> SaveAsync(Draft draft, CancellationToken ct = default);
    Task DeleteAsync(long id, CancellationToken ct = default);
}

public interface IPendingOperationRepository
{
    Task<long> AddAsync(PendingOperation op, CancellationToken ct = default);
    Task<IReadOnlyList<PendingOperation>> GetForAccountAsync(long accountId, CancellationToken ct = default);
    Task DeleteAsync(long id, CancellationToken ct = default);
    Task RecordFailureAsync(long id, string error, CancellationToken ct = default);
}

public interface ISettingsStore
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string? value, CancellationToken ct = default);
}

/// <summary>Encrypted secret storage (passwords, OAuth tokens). Values are never persisted in plain text.</summary>
public interface ISecretStore
{
    Task SetAsync(string key, string value, CancellationToken ct = default);
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
    Task DeleteByPrefixAsync(string prefix, CancellationToken ct = default);
}

public interface ISecretProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}

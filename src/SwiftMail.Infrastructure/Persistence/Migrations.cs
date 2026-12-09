using Dapper;
using Microsoft.Data.Sqlite;

namespace SwiftMail.Infrastructure.Persistence;

/// <summary>Versioned schema migrations tracked with PRAGMA user_version. Each step runs in a transaction.</summary>
public static class Migrations
{
    // Dates are stored as INTEGER unix milliseconds (sortable, indexable, timezone-safe).
    private static readonly (int Version, string Sql)[] Steps =
    {
        (1, """
            CREATE TABLE Accounts (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                DisplayName TEXT NOT NULL,
                EmailAddress TEXT NOT NULL,
                SenderName TEXT NOT NULL DEFAULT '',
                ProviderId TEXT NULL,
                AuthMethod INTEGER NOT NULL,
                OAuthProviderId TEXT NULL,
                ImapHost TEXT NOT NULL,
                ImapPort INTEGER NOT NULL,
                ImapSecurity INTEGER NOT NULL,
                ImapUsername TEXT NOT NULL,
                SmtpHost TEXT NOT NULL,
                SmtpPort INTEGER NOT NULL,
                SmtpSecurity INTEGER NOT NULL,
                SmtpUsername TEXT NOT NULL,
                SmtpRequiresAuth INTEGER NOT NULL DEFAULT 1,
                ServerSavesSentCopy INTEGER NOT NULL DEFAULT 0,
                IsDefault INTEGER NOT NULL DEFAULT 0,
                IsEnabled INTEGER NOT NULL DEFAULT 1,
                SyncIntervalMinutes INTEGER NOT NULL DEFAULT 10,
                Signature TEXT NOT NULL DEFAULT '',
                SortOrder INTEGER NOT NULL DEFAULT 0,
                CreatedAt INTEGER NOT NULL,
                UpdatedAt INTEGER NOT NULL
            );
            CREATE UNIQUE INDEX IX_Accounts_Email ON Accounts(EmailAddress COLLATE NOCASE);

            CREATE TABLE Folders (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AccountId INTEGER NOT NULL REFERENCES Accounts(Id) ON DELETE CASCADE,
                FullName TEXT NOT NULL,
                Name TEXT NOT NULL,
                ParentFullName TEXT NULL,
                Delimiter TEXT NOT NULL DEFAULT '/',
                SpecialUse INTEGER NOT NULL DEFAULT 0,
                IsSelectable INTEGER NOT NULL DEFAULT 1,
                IsSubscribed INTEGER NOT NULL DEFAULT 1,
                UnreadCount INTEGER NOT NULL DEFAULT 0,
                TotalCount INTEGER NOT NULL DEFAULT 0,
                UNIQUE (AccountId, FullName)
            );
            CREATE INDEX IX_Folders_Special ON Folders(AccountId, SpecialUse);

            CREATE TABLE SyncState (
                FolderId INTEGER PRIMARY KEY REFERENCES Folders(Id) ON DELETE CASCADE,
                UidValidity INTEGER NOT NULL,
                UidNext INTEGER NOT NULL,
                HighestModSeq INTEGER NOT NULL DEFAULT 0,
                LowestSyncedUid INTEGER NOT NULL DEFAULT 0,
                ReachedBeginning INTEGER NOT NULL DEFAULT 0,
                LastSyncAt INTEGER NULL
            );

            CREATE TABLE Messages (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AccountId INTEGER NOT NULL REFERENCES Accounts(Id) ON DELETE CASCADE,
                FolderId INTEGER NOT NULL REFERENCES Folders(Id) ON DELETE CASCADE,
                Uid INTEGER NOT NULL,
                MessageIdHeader TEXT NULL,
                InReplyTo TEXT NULL,
                "References" TEXT NULL,
                Subject TEXT NOT NULL DEFAULT '',
                FromName TEXT NOT NULL DEFAULT '',
                FromAddress TEXT NOT NULL DEFAULT '',
                ToList TEXT NOT NULL DEFAULT '',
                CcList TEXT NOT NULL DEFAULT '',
                BccList TEXT NOT NULL DEFAULT '',
                ReplyToList TEXT NOT NULL DEFAULT '',
                Date INTEGER NOT NULL,
                Size INTEGER NOT NULL DEFAULT 0,
                IsRead INTEGER NOT NULL DEFAULT 0,
                IsFlagged INTEGER NOT NULL DEFAULT 0,
                IsAnswered INTEGER NOT NULL DEFAULT 0,
                IsDraft INTEGER NOT NULL DEFAULT 0,
                HasAttachments INTEGER NOT NULL DEFAULT 0,
                Preview TEXT NOT NULL DEFAULT '',
                BodyDownloaded INTEGER NOT NULL DEFAULT 0,
                UNIQUE (FolderId, Uid)
            );
            CREATE INDEX IX_Messages_Folder_Date ON Messages(FolderId, Date DESC);
            CREATE INDEX IX_Messages_Account_Date ON Messages(AccountId, Date DESC);
            CREATE INDEX IX_Messages_MessageId ON Messages(MessageIdHeader);
            CREATE INDEX IX_Messages_From ON Messages(FromAddress);

            CREATE TABLE MessageBodies (
                MessageId INTEGER PRIMARY KEY REFERENCES Messages(Id) ON DELETE CASCADE,
                TextBody TEXT NULL,
                HtmlBody TEXT NULL,
                Size INTEGER NOT NULL DEFAULT 0,
                DownloadedAt INTEGER NOT NULL
            );
            CREATE INDEX IX_MessageBodies_DownloadedAt ON MessageBodies(DownloadedAt);

            CREATE TABLE Attachments (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                MessageId INTEGER NOT NULL REFERENCES Messages(Id) ON DELETE CASCADE,
                FileName TEXT NOT NULL,
                ContentType TEXT NOT NULL,
                Size INTEGER NOT NULL DEFAULT 0,
                PartSpecifier TEXT NOT NULL,
                ContentId TEXT NULL,
                IsInline INTEGER NOT NULL DEFAULT 0,
                LocalPath TEXT NULL
            );
            CREATE INDEX IX_Attachments_Message ON Attachments(MessageId);

            CREATE TABLE Contacts (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL DEFAULT '',
                Email TEXT NOT NULL COLLATE NOCASE,
                Company TEXT NULL,
                Phone TEXT NULL,
                Notes TEXT NULL,
                CreatedAt INTEGER NOT NULL,
                UpdatedAt INTEGER NOT NULL
            );
            CREATE UNIQUE INDEX IX_Contacts_Email ON Contacts(Email COLLATE NOCASE);
            CREATE INDEX IX_Contacts_Name ON Contacts(Name COLLATE NOCASE);

            CREATE TABLE Drafts (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                DraftKey TEXT NOT NULL UNIQUE,
                AccountId INTEGER NOT NULL REFERENCES Accounts(Id) ON DELETE CASCADE,
                ToList TEXT NOT NULL DEFAULT '',
                CcList TEXT NOT NULL DEFAULT '',
                BccList TEXT NOT NULL DEFAULT '',
                Subject TEXT NOT NULL DEFAULT '',
                Body TEXT NOT NULL DEFAULT '',
                IsHtml INTEGER NOT NULL DEFAULT 0,
                AttachmentPaths TEXT NOT NULL DEFAULT '[]',
                InReplyTo TEXT NULL,
                "References" TEXT NULL,
                Mode INTEGER NOT NULL DEFAULT 0,
                SourceMessageId INTEGER NULL,
                RemoteUid INTEGER NULL,
                RemoteUidValidity INTEGER NULL,
                Revision INTEGER NOT NULL DEFAULT 0,
                RemoteDirty INTEGER NOT NULL DEFAULT 1,
                CreatedAt INTEGER NOT NULL,
                UpdatedAt INTEGER NOT NULL
            );

            CREATE TABLE PendingOperations (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AccountId INTEGER NOT NULL REFERENCES Accounts(Id) ON DELETE CASCADE,
                FolderId INTEGER NOT NULL,
                Uid INTEGER NOT NULL,
                UidValidity INTEGER NOT NULL,
                Type INTEGER NOT NULL,
                TargetFolderId INTEGER NULL,
                Attempts INTEGER NOT NULL DEFAULT 0,
                LastError TEXT NULL,
                CreatedAt INTEGER NOT NULL
            );
            CREATE INDEX IX_PendingOperations_Account ON PendingOperations(AccountId, Id);

            CREATE TABLE Settings (
                Key TEXT PRIMARY KEY,
                Value TEXT NULL
            );

            -- Values are DPAPI-encrypted blobs; never plain text.
            CREATE TABLE Secrets (
                Key TEXT PRIMARY KEY,
                Value BLOB NOT NULL
            );

            -- Full-text index. rowid == Messages.Id.
            CREATE VIRTUAL TABLE SearchIndex USING fts5(
                Subject, Sender, Recipients, Body,
                tokenize = 'unicode61 remove_diacritics 2'
            );

            CREATE TRIGGER TR_Messages_Delete_Index AFTER DELETE ON Messages BEGIN
                DELETE FROM SearchIndex WHERE rowid = old.Id;
            END;
            """),
    };

    public static int LatestVersion => Steps[^1].Version;

    /// <summary>Applies every pending step, each in its own transaction.</summary>
    public static void Apply(SqliteConnection connection)
    {
        var current = connection.ExecuteScalar<long>("PRAGMA user_version;");
        foreach (var (version, sql) in Steps)
        {
            if (version <= current) continue;
            using var tx = connection.BeginTransaction();
            connection.Execute(sql, transaction: tx);
            connection.Execute($"PRAGMA user_version = {version};", transaction: tx);
            tx.Commit();
        }
    }
}

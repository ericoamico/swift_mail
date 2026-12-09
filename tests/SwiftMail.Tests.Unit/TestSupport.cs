using System.Net;
using System.Security.Cryptography;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Infrastructure;
using SwiftMail.Infrastructure.Persistence;

namespace SwiftMail.Tests.Unit;

/// <summary>Temporary data folder with an initialised SQLite database. Deleted on dispose.</summary>
public sealed class TestDatabase : IAsyncDisposable
{
    public string Directory { get; }
    public AppPaths Paths { get; }
    public SqliteDatabase Db { get; }

    private TestDatabase(string dir)
    {
        Directory = dir;
        Paths = new AppPaths(dir);
        Paths.EnsureCreated();
        Db = new SqliteDatabase(Paths);
    }

    public static async Task<TestDatabase> CreateAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "swiftmail-tests", Guid.NewGuid().ToString("N"));
        var t = new TestDatabase(dir);
        await t.Db.InitializeAsync();
        return t;
    }

    public async Task<Account> AddAccountAsync(string email = "user@example.org")
    {
        var repo = new AccountRepository(Db);
        var a = new Account
        {
            DisplayName = email, EmailAddress = email, ImapHost = "imap.example.org", ImapPort = 993, ImapUsername = email,
            SmtpHost = "smtp.example.org", SmtpPort = 465, SmtpUsername = email, AuthMethod = AuthMethod.Password, SyncIntervalMinutes = 10,
        };
        a.Id = await repo.InsertAsync(a);
        return a;
    }

    public async Task<Folder> AddFolderAsync(long accountId, string fullName, SpecialFolder role = SpecialFolder.None)
    {
        var repo = new FolderRepository(Db);
        var f = new Folder { AccountId = accountId, FullName = fullName, Name = fullName, SpecialUse = role };
        f.Id = await repo.UpsertAsync(f);
        return f;
    }

    public async ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        await Task.Yield();
        try { System.IO.Directory.Delete(Directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Test-only protector (AES with a random per-instance key): secrets are never stored as plain text, even in tests.</summary>
public sealed class TestSecretProtector : ISecretProtector
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public byte[] Protect(byte[] plaintext)
    {
        using var aes = Aes.Create();
        aes.Key = _key;
        aes.GenerateIV();
        return aes.IV.Concat(aes.EncryptCbc(plaintext, aes.IV)).ToArray();
    }

    public byte[] Unprotect(byte[] ciphertext)
    {
        using var aes = Aes.Create();
        aes.Key = _key;
        return aes.DecryptCbc(ciphertext.AsSpan(16), ciphertext.AsSpan(0, 16));
    }
}

/// <summary>Returns canned responses and records requests.</summary>
public sealed class FakeHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        var response = respond(request, body);
        response.RequestMessage ??= request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}

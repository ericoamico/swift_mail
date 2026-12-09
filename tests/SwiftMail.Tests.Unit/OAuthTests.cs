using System.Net;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.OAuth;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Security;

namespace SwiftMail.Tests.Unit;

/// <summary>
/// OAuth tests use a fictitious client id written to a temporary oauth-clients.json and a fake token endpoint.
/// No real provider, account or credential is contacted or used.
/// </summary>
public class OAuthTests : IAsyncLifetime
{
    private TestDatabase _db = null!;
    private OAuthClientConfigStore _store = null!;
    private SecretStore _secrets = null!;

    public async Task InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync();
        await File.WriteAllTextAsync(_db.Paths.OAuthConfigPath, """
            {
              // test-only values
              "clients": { "google": { "clientId": "test-client-id.apps.example", "clientSecret": "test-secret" } },
              "customProviders": [
                { "id": "acme", "displayName": "ACME", "authorizationEndpoint": "https://auth.acme.test/authorize", "tokenEndpoint": "https://auth.acme.test/token", "scopes": ["mail"] },
                { "id": "insecure", "authorizationEndpoint": "http://auth.insecure.test/a", "tokenEndpoint": "http://auth.insecure.test/t" }
              ]
            }
            """);
        _secrets = new SecretStore(_db.Db, new TestSecretProtector());
        _store = new OAuthClientConfigStore(_db.Paths, new SettingsStore(_db.Db), _secrets);
        await _store.LoadAsync();
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    /// <summary>Simulates the user approving access in the browser by calling the loopback redirect URI.</summary>
    private sealed class ApprovingBrowser(Func<Uri, string> buildRedirect) : IBrowserLauncher
    {
        public Uri? Opened { get; private set; }
        public void Open(Uri uri)
        {
            Opened = uri;
            var target = buildRedirect(uri);
            _ = Task.Run(async () =>
            {
                using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
                await http.GetAsync(target);
            });
        }
    }

    private static Dictionary<string, string> Query(Uri uri) => LoopbackRedirectListener.ParseQuery(uri.Query.TrimStart('?'));

    [Fact]
    public void Config_LoadsClientsAndOnlyHttpsCustomProviders()
    {
        Assert.Equal("test-client-id.apps.example", _store.GetClient("google")!.ClientId);
        Assert.NotNull(_store.FindProvider("acme"));
        Assert.Null(_store.FindProvider("insecure"));
        Assert.Null(_store.GetClient("microsoft"));
    }

    [Fact]
    public async Task Config_SavedSecretIsEncryptedAtRest()
    {
        await _store.SaveAsync("microsoft", new OAuthClientConfig { ClientId = "ms-test-id", ClientSecret = "segredo-de-teste", Tenant = "consumers" });
        await using var conn = await _db.Db.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM Secrets";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var raw = reader.GetValue(0) is byte[] b ? System.Text.Encoding.UTF8.GetString(b) : reader.GetValue(0).ToString()!;
            Assert.DoesNotContain("segredo-de-teste", raw);
        }
        Assert.Equal("segredo-de-teste", await _secrets.GetAsync("oauth-client:microsoft:secret"));
    }

    [Fact]
    public async Task Authorize_UsesPkceAndLoopback_ThenExchangesCode()
    {
        string? verifierSent = null;
        var handler = new FakeHttpHandler((req, body) =>
        {
            Assert.Equal("https://oauth2.googleapis.com/token", req.RequestUri!.AbsoluteUri);
            var form = LoopbackRedirectListener.ParseQuery(body!);
            Assert.Equal("authorization_code", form["grant_type"]);
            Assert.Equal("code-123", form["code"]);
            verifierSent = form["code_verifier"];
            return FakeHttpHandler.Json(HttpStatusCode.OK, """{"access_token":"at-1","refresh_token":"rt-1","expires_in":3599,"token_type":"Bearer"}""");
        });
        var browser = new ApprovingBrowser(uri =>
        {
            var q = Query(uri);
            return $"{q["redirect_uri"]}?code=code-123&state={Uri.EscapeDataString(q["state"])}";
        });
        var service = new OAuthService(_store, browser, new HttpClient(handler), NullLogger<OAuthService>.Instance);

        var tokens = await service.AuthorizeAsync("google", "user@example.org");

        Assert.Equal("at-1", tokens.AccessToken);
        Assert.Equal("rt-1", tokens.RefreshToken);
        var q = Query(browser.Opened!);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal(Pkce.CreateChallenge(verifierSent!), q["code_challenge"]);
        Assert.StartsWith("http://127.0.0.1:", q["redirect_uri"]);
        Assert.Equal("https://mail.google.com/", q["scope"]);
        Assert.Equal("offline", q["access_type"]);
    }

    [Fact]
    public async Task Authorize_RejectsStateMismatch()
    {
        var handler = new FakeHttpHandler((_, _) => throw new InvalidOperationException("token endpoint must not be called"));
        var browser = new ApprovingBrowser(uri => $"{Query(uri)["redirect_uri"]}?code=x&state=forjado");
        var service = new OAuthService(_store, browser, new HttpClient(handler), NullLogger<OAuthService>.Instance);
        var ex = await Assert.ThrowsAsync<MailException>(() => service.AuthorizeAsync("google", null));
        Assert.Equal(MailErrorKind.AuthenticationFailed, ex.Kind);
    }

    [Fact]
    public async Task Authorize_UserDenied()
    {
        var browser = new ApprovingBrowser(uri => $"{Query(uri)["redirect_uri"]}?error=access_denied&state={Uri.EscapeDataString(Query(uri)["state"])}");
        var service = new OAuthService(_store, browser, new HttpClient(new FakeHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK))), NullLogger<OAuthService>.Instance);
        var ex = await Assert.ThrowsAsync<MailException>(() => service.AuthorizeAsync("google", null));
        Assert.Equal(MailErrorKind.AuthorizationRevoked, ex.Kind);
    }

    [Fact]
    public async Task Authorize_TimesOut()
    {
        var browser = new ApprovingBrowser(_ => "http://127.0.0.1:1/never");
        var service = new OAuthService(_store, browser, new HttpClient(new FakeHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK))), NullLogger<OAuthService>.Instance)
        {
            AuthorizationTimeout = TimeSpan.FromMilliseconds(300),
        };
        var ex = await Assert.ThrowsAsync<MailException>(() => service.AuthorizeAsync("google", null));
        Assert.Equal(MailErrorKind.Timeout, ex.Kind);
    }

    [Fact]
    public async Task NotConfiguredProvider_GivesClearError()
    {
        var service = new OAuthService(_store, new ApprovingBrowser(_ => ""), new HttpClient(), NullLogger<OAuthService>.Instance);
        Assert.False(service.IsConfigured("microsoft"));
        var ex = await Assert.ThrowsAsync<MailException>(() => service.AuthorizeAsync("microsoft", null));
        Assert.Equal(MailErrorKind.OAuthNotConfigured, ex.Kind);
    }

    [Fact]
    public async Task Refresh_KeepsRefreshTokenWhenNotRotated()
    {
        var handler = new FakeHttpHandler((_, body) =>
        {
            Assert.Contains("grant_type=refresh_token", body);
            return FakeHttpHandler.Json(HttpStatusCode.OK, """{"access_token":"at-2","expires_in":"3600"}""");
        });
        var service = new OAuthService(_store, new ApprovingBrowser(_ => ""), new HttpClient(handler), NullLogger<OAuthService>.Instance);
        var t = await service.RefreshAsync("google", "rt-old");
        Assert.Equal("at-2", t.AccessToken);
        Assert.Equal("rt-old", t.RefreshToken);
    }

    [Fact]
    public async Task Refresh_InvalidGrant_MeansRevoked()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Token has been expired or revoked."}"""));
        var service = new OAuthService(_store, new ApprovingBrowser(_ => ""), new HttpClient(handler), NullLogger<OAuthService>.Instance);
        var ex = await Assert.ThrowsAsync<MailException>(() => service.RefreshAsync("google", "rt"));
        Assert.Equal(MailErrorKind.AuthorizationRevoked, ex.Kind);
    }

    private sealed class CountingOAuth : IOAuthService
    {
        public int Refreshes;
        public IReadOnlyList<OAuthProviderInfo> GetProviders() => Array.Empty<OAuthProviderInfo>();
        public bool IsConfigured(string providerId) => true;
        public Task<TokenSet> AuthorizeAsync(string providerId, string? loginHint, CancellationToken ct = default) => throw new NotSupportedException();
        public async Task<TokenSet> RefreshAsync(string providerId, string refreshToken, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Refreshes);
            await Task.Delay(50, ct);
            return new TokenSet { AccessToken = "fresh", RefreshToken = refreshToken, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        }
        public Task RevokeAsync(string providerId, string token, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task CredentialProvider_RefreshesExpiredTokenOnce_UnderConcurrency()
    {
        var oauth = new CountingOAuth();
        var provider = new CredentialProvider(_secrets, oauth);
        var account = new Account { Id = 7, EmailAddress = "u@example.org", ImapUsername = "u@example.org", AuthMethod = AuthMethod.OAuth2, OAuthProviderId = "google" };
        await provider.SaveTokensAsync(7, new TokenSet { AccessToken = "old", RefreshToken = "rt", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }, default);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => provider.GetCredentialsAsync(account, false, false)));

        Assert.All(results, c => Assert.Equal("fresh", c.AccessToken));
        Assert.Equal(1, oauth.Refreshes);
        Assert.Equal("fresh", (await provider.LoadTokensAsync(7, default))!.AccessToken);
    }

    [Fact]
    public async Task CredentialProvider_WithoutTokens_RequiresAuthorization()
    {
        var provider = new CredentialProvider(_secrets, new CountingOAuth());
        var account = new Account { Id = 8, AuthMethod = AuthMethod.OAuth2, OAuthProviderId = "google" };
        var ex = await Assert.ThrowsAsync<MailException>(() => provider.GetCredentialsAsync(account, false, false));
        Assert.Equal(MailErrorKind.AuthorizationRevoked, ex.Kind);
    }
}

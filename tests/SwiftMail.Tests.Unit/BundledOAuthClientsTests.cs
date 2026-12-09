using System.Reflection;
using SwiftMail.Infrastructure.OAuth;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Providers;

namespace SwiftMail.Tests.Unit;

public class BundledOAuthClientsTests
{
    private static BundledOAuthClients Sample() => BundledOAuthClients.FromMetadata(new Dictionary<string, string?>
    {
        ["SwiftMail.OAuth.google.ClientId"] = " bundled-google-id ",
        ["SwiftMail.OAuth.google.ClientSecret"] = "bundled-google-secret",
        ["SwiftMail.OAuth.microsoft.ClientId"] = "bundled-ms-id",
        ["SwiftMail.OAuth.yahoo.ClientSecret"] = "secret-without-id", // ignored: no client id
        ["SwiftMail.OAuth.microsoft.Tenant"] = "",
        ["Outra.Chave"] = "x",
    });

    [Fact]
    public void ParsesMetadata_IgnoringIncompleteEntries()
    {
        var b = Sample();
        Assert.Equal("bundled-google-id", b.Get("google")!.ClientId);
        Assert.Equal("bundled-google-secret", b.Get("google")!.ClientSecret);
        Assert.Equal("bundled-ms-id", b.Get("MICROSOFT")!.ClientId);
        Assert.Null(b.Get("microsoft")!.Tenant);
        Assert.Null(b.Get("yahoo"));
        Assert.Equal(2, b.Providers.Count);
    }

    [Fact]
    public void LocalBuild_HasNoBundledClients()
    {
        // Assemblies built without the release secrets carry no OAuth metadata.
        Assert.Empty(BundledOAuthClients.FromAssembly(typeof(BundledOAuthClients).Assembly).Providers);
        Assert.Empty(BundledOAuthClients.FromAssembly(Assembly.GetExecutingAssembly()).Providers);
    }

    [Fact]
    public async Task Store_UsesBundledClientAsLastResort_AndUserClientWins()
    {
        await using var t = await TestDatabase.CreateAsync();
        var settings = new SettingsStore(t.Db);
        var secrets = new SecretStore(t.Db, new TestSecretProtector());
        var store = new OAuthClientConfigStore(t.Paths, settings, secrets, Sample());
        await store.LoadAsync();

        Assert.True(store.HasBundledClient("google"));
        Assert.Equal("bundled-google-id", store.GetClient("google")!.ClientId);
        Assert.Null(store.GetSavedClient("google")); // settings screen must not show or re-save the bundled client
        Assert.Null(store.GetClient("yahoo"));

        await store.SaveAsync("google", new OAuthClientConfig { ClientId = "meu-cliente", ClientSecret = "meu-segredo" });
        Assert.Equal("meu-cliente", store.GetClient("google")!.ClientId);

        // Clearing the user's client falls back to the bundled one again.
        await store.SaveAsync("google", new OAuthClientConfig { ClientId = "" });
        var reloaded = new OAuthClientConfigStore(t.Paths, settings, secrets, Sample());
        await reloaded.LoadAsync();
        Assert.Equal("bundled-google-id", reloaded.GetClient("google")!.ClientId);
        Assert.Null(reloaded.GetSavedClient("google"));
    }

    [Fact]
    public void AppPasswordLinks_AreHttpsAndOnlyForPasswordProviders()
    {
        foreach (var p in KnownProviders.All.Where(p => p.AppPasswordUrl is not null))
        {
            Assert.StartsWith("https://", p.AppPasswordUrl);
            Assert.True(p.SupportsPassword, p.Id);
        }
        var gmail = KnownProviders.ToResult(KnownProviders.ByDomain("gmail.com")!, "a@gmail.com", SwiftMail.Core.Enums.DiscoverySource.KnownProvider);
        Assert.Equal("https://myaccount.google.com/apppasswords", gmail.AppPasswordUrl);
    }
}

public class CertificateTrustTests
{
    private static SwiftMail.Core.Models.CertificateDetails Details(string host, int port, string sha, bool canTrust = true) => new()
    {
        Host = host, Port = port, Protocol = "IMAP", Subject = "CN=" + host, Issuer = "CN=" + host,
        NotBefore = DateTimeOffset.UtcNow.AddDays(-1), NotAfter = DateTimeOffset.UtcNow.AddYears(1),
        Sha256 = sha, Problems = new[] { "teste" }, CanBeTrusted = canTrust,
    };

    [Fact]
    public async Task TrustIsPerHostAndPort_Persisted_ReplacedAndRemovable()
    {
        await using var t = await TestDatabase.CreateAsync();
        var store = new SettingsStore(t.Db);
        var trust = new SwiftMail.Infrastructure.Security.CertificateTrust(store);
        await trust.LoadAsync();
        await trust.TrustAsync(Details("mail.empresa.test", 993, "AA11"));

        Assert.True(trust.IsTrusted("MAIL.empresa.test", 993, "aa11"));
        Assert.False(trust.IsTrusted("mail.empresa.test", 465, "AA11"));
        Assert.False(trust.IsTrusted("outro.test", 993, "AA11"));
        Assert.False(trust.IsTrusted("mail.empresa.test", 993, "BB22"));

        var reloaded = new SwiftMail.Infrastructure.Security.CertificateTrust(store);
        await reloaded.LoadAsync();
        Assert.True(reloaded.IsTrusted("mail.empresa.test", 993, "AA11"));

        // A renewed certificate accepted later replaces the old one for that server.
        await reloaded.TrustAsync(Details("mail.empresa.test", 993, "CC33"));
        Assert.False(reloaded.IsTrusted("mail.empresa.test", 993, "AA11"));
        Assert.Single(reloaded.List());

        await reloaded.RemoveAsync(reloaded.List()[0]);
        var empty = new SwiftMail.Infrastructure.Security.CertificateTrust(store);
        await empty.LoadAsync();
        Assert.Empty(empty.List());
    }

    [Fact]
    public async Task RevokedCertificate_CannotBeTrusted()
    {
        var trust = new SwiftMail.Infrastructure.Security.CertificateTrust(null);
        await Assert.ThrowsAsync<SwiftMail.Core.Models.MailException>(() => trust.TrustAsync(Details("x.test", 993, "DD44", canTrust: false)));
        Assert.Empty(trust.List());
    }

    [Fact]
    public void Fingerprint_IsFormattedInPairs()
        => Assert.Equal("AB:CD:EF", Details("h", 1, "ABCDEF").FormattedFingerprint);
}

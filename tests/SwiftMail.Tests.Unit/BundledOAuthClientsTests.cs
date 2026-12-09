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

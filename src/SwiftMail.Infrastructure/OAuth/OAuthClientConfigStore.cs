using System.Text.Json;
using System.Text.Json.Serialization;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.Infrastructure.OAuth;

/// <summary>
/// Resolves OAuth client registrations and custom providers. Sources, in order:
/// environment variables (SWIFTMAIL_{ID}_CLIENT_ID / _CLIENT_SECRET), values entered in the app (secret DPAPI-encrypted),
/// the optional oauth-clients.json file in the data directory, and finally the clients bundled into the release build.
/// </summary>
public sealed class OAuthClientConfigStore
{
    private readonly AppPaths _paths;
    private readonly ISettingsStore _settings;
    private readonly ISecretStore _secrets;
    private readonly Dictionary<string, OAuthClientConfig> _saved = new(StringComparer.OrdinalIgnoreCase);
    private readonly BundledOAuthClients _bundled;
    private FileModel? _file;

    public OAuthClientConfigStore(AppPaths paths, ISettingsStore settings, ISecretStore secrets, BundledOAuthClients? bundled = null)
    {
        _paths = paths;
        _settings = settings;
        _secrets = secrets;
        _bundled = bundled ?? BundledOAuthClients.Empty;
    }

    /// <summary>True when the release build carries a client for this provider (sign-in works with no setup).</summary>
    public bool HasBundledClient(string providerId) => _bundled.Get(providerId) is not null;

    /// <summary>Only what the user entered in the app (not environment, file or bundled values).</summary>
    public OAuthClientConfig? GetSavedClient(string providerId)
        => _saved.TryGetValue(providerId, out var c) && !string.IsNullOrWhiteSpace(c.ClientId) ? c : null;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        _file = null;
        if (File.Exists(_paths.OAuthConfigPath))
        {
            try
            {
                await using var fs = File.OpenRead(_paths.OAuthConfigPath);
                _file = await JsonSerializer.DeserializeAsync<FileModel>(fs, JsonOptions, ct);
            }
            catch (JsonException)
            {
                _file = null;
            }
        }
        _saved.Clear();
        foreach (var p in AllProviders())
        {
            var id = await _settings.GetAsync($"oauth.{p.Id}.clientId", ct);
            if (string.IsNullOrWhiteSpace(id)) continue;
            _saved[p.Id] = new OAuthClientConfig
            {
                ClientId = id,
                ClientSecret = await _secrets.GetAsync($"oauth-client:{p.Id}:secret", ct),
                Tenant = await _settings.GetAsync($"oauth.{p.Id}.tenant", ct),
            };
        }
    }

    public async Task SaveAsync(string providerId, OAuthClientConfig config, CancellationToken ct = default)
    {
        await _settings.SetAsync($"oauth.{providerId}.clientId", config.ClientId.Trim(), ct);
        await _settings.SetAsync($"oauth.{providerId}.tenant", string.IsNullOrWhiteSpace(config.Tenant) ? null : config.Tenant.Trim(), ct);
        if (string.IsNullOrWhiteSpace(config.ClientSecret)) await _secrets.DeleteAsync($"oauth-client:{providerId}:secret", ct);
        else await _secrets.SetAsync($"oauth-client:{providerId}:secret", config.ClientSecret.Trim(), ct);
        _saved[providerId] = config;
    }

    public IEnumerable<OAuthProviderDefinition> AllProviders()
    {
        foreach (var p in OAuthProviderDefinition.BuiltIn) yield return p;
        if (_file?.CustomProviders is null) yield break;
        foreach (var c in _file.CustomProviders)
        {
            if (string.IsNullOrWhiteSpace(c.Id) || string.IsNullOrWhiteSpace(c.AuthorizationEndpoint) || string.IsNullOrWhiteSpace(c.TokenEndpoint)) continue;
            if (!IsHttps(c.AuthorizationEndpoint) || !IsHttps(c.TokenEndpoint)) continue;
            yield return new OAuthProviderDefinition
            {
                Id = c.Id,
                DisplayName = c.DisplayName ?? c.Id,
                AuthorizationEndpoint = c.AuthorizationEndpoint,
                TokenEndpoint = c.TokenEndpoint,
                RevocationEndpoint = c.RevocationEndpoint,
                Scopes = c.Scopes ?? new List<string>(),
                RedirectHost = c.RedirectHost ?? "127.0.0.1",
                MailHosts = c.MailHosts ?? new List<string>(),
                ExtraAuthorizationParameters = c.ExtraAuthorizationParameters ?? new Dictionary<string, string>(),
            };
        }
    }

    private static bool IsHttps(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

    public OAuthProviderDefinition? FindProvider(string id) => AllProviders().FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public OAuthClientConfig? GetClient(string providerId)
    {
        var envId = Environment.GetEnvironmentVariable($"SWIFTMAIL_{providerId.ToUpperInvariant()}_CLIENT_ID");
        if (!string.IsNullOrWhiteSpace(envId))
            return new OAuthClientConfig
            {
                ClientId = envId,
                ClientSecret = Environment.GetEnvironmentVariable($"SWIFTMAIL_{providerId.ToUpperInvariant()}_CLIENT_SECRET"),
                Tenant = Environment.GetEnvironmentVariable($"SWIFTMAIL_{providerId.ToUpperInvariant()}_TENANT"),
            };
        if (_saved.TryGetValue(providerId, out var saved) && !string.IsNullOrWhiteSpace(saved.ClientId)) return saved;
        if (_file?.Clients is not null && _file.Clients.TryGetValue(providerId, out var fromFile) && !string.IsNullOrWhiteSpace(fromFile.ClientId)) return fromFile;
        return _bundled.Get(providerId);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed class FileModel
    {
        public Dictionary<string, OAuthClientConfig>? Clients { get; set; }
        public List<CustomProviderModel>? CustomProviders { get; set; }
    }

    private sealed class CustomProviderModel
    {
        public string Id { get; set; } = "";
        public string? DisplayName { get; set; }
        public string AuthorizationEndpoint { get; set; } = "";
        public string TokenEndpoint { get; set; } = "";
        public string? RevocationEndpoint { get; set; }
        public List<string>? Scopes { get; set; }
        public string? RedirectHost { get; set; }
        public List<string>? MailHosts { get; set; }
        [JsonPropertyName("extraAuthorizationParameters")]
        public Dictionary<string, string>? ExtraAuthorizationParameters { get; set; }
    }
}

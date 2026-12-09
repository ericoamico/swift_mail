using System.Reflection;

namespace SwiftMail.Infrastructure.OAuth;

/// <summary>
/// OAuth client registrations compiled into the release executable (see the release workflow), so users can sign in
/// without registering their own client. Installed apps are public clients (RFC 8252): these values are not secrets,
/// and security relies on PKCE and the loopback redirect. Lowest priority: anything the user configures wins.
/// Values come from assembly metadata "SwiftMail.OAuth.{provider}.ClientId" / ".ClientSecret" / ".Tenant".
/// </summary>
public sealed class BundledOAuthClients
{
    public const string Prefix = "SwiftMail.OAuth.";

    private readonly Dictionary<string, OAuthClientConfig> _clients;

    public static BundledOAuthClients Empty { get; } = new(new Dictionary<string, OAuthClientConfig>());

    private BundledOAuthClients(Dictionary<string, OAuthClientConfig> clients) => _clients = clients;

    public static BundledOAuthClients FromAssembly(Assembly assembly)
        => FromMetadata(assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Select(a => new KeyValuePair<string, string?>(a.Key, a.Value)));

    public static BundledOAuthClients FromMetadata(IEnumerable<KeyValuePair<string, string?>> metadata)
    {
        var values = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in metadata)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(value)) continue;
            var rest = key[Prefix.Length..];
            var dot = rest.LastIndexOf('.');
            if (dot <= 0) continue;
            var provider = rest[..dot];
            if (!values.TryGetValue(provider, out var fields)) values[provider] = fields = new(StringComparer.OrdinalIgnoreCase);
            fields[rest[(dot + 1)..]] = value.Trim();
        }
        var clients = new Dictionary<string, OAuthClientConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (provider, fields) in values)
        {
            if (!fields.TryGetValue("ClientId", out var id) || string.IsNullOrWhiteSpace(id)) continue;
            clients[provider] = new OAuthClientConfig
            {
                ClientId = id,
                ClientSecret = fields.GetValueOrDefault("ClientSecret"),
                Tenant = fields.GetValueOrDefault("Tenant"),
            };
        }
        return new BundledOAuthClients(clients);
    }

    public OAuthClientConfig? Get(string providerId) => _clients.GetValueOrDefault(providerId);

    public IReadOnlyCollection<string> Providers => _clients.Keys;
}

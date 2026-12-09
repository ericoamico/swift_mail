using SwiftMail.Infrastructure.Security;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using DnsClient;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Imap;

namespace SwiftMail.Infrastructure.Providers;

public sealed record SrvTarget(string Host, int Port, int Priority, int Weight);

public interface IDnsResolver
{
    Task<IReadOnlyList<SrvTarget>> QuerySrvAsync(string name, CancellationToken ct);
    Task<IReadOnlyList<string>> QueryMxAsync(string domain, CancellationToken ct);
}

public sealed class DnsClientResolver : IDnsResolver
{
    private readonly LookupClient _client = new(new LookupClientOptions { Timeout = TimeSpan.FromSeconds(4), Retries = 1, UseCache = true });

    public async Task<IReadOnlyList<SrvTarget>> QuerySrvAsync(string name, CancellationToken ct)
    {
        var result = await _client.QueryAsync(name, QueryType.SRV, cancellationToken: ct).ConfigureAwait(false);
        return result.Answers.SrvRecords()
            .Where(r => r.Target.Value != "." && r.Port > 0)
            .Select(r => new SrvTarget(r.Target.Value.TrimEnd('.'), r.Port, r.Priority, r.Weight))
            .OrderBy(r => r.Priority).ThenByDescending(r => r.Weight).ToList();
    }

    public async Task<IReadOnlyList<string>> QueryMxAsync(string domain, CancellationToken ct)
    {
        var result = await _client.QueryAsync(domain, QueryType.MX, cancellationToken: ct).ConfigureAwait(false);
        return result.Answers.MxRecords().OrderBy(r => r.Preference).Select(r => r.Exchange.Value.TrimEnd('.')).ToList();
    }
}

/// <summary>Mozilla Thunderbird autoconfig format (config-v1.1.xml), used by ISP autoconfig servers and the ISPDB.</summary>
public static class AutoconfigParser
{
    public static DiscoveryResult? Parse(string xml, string email, DiscoverySource source)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return null; }
        var provider = doc.Root?.Element("emailProvider");
        if (provider is null) return null;
        var domain = Email.AddressHelper.DomainOf(email);
        var local = Email.AddressHelper.LocalPartOf(email);

        string Expand(string? v) => (v ?? "").Replace("%EMAILADDRESS%", email).Replace("%EMAILLOCALPART%", local).Replace("%EMAILDOMAIN%", domain).Trim();

        (ServerEndpoint Endpoint, string Username, bool OAuth, bool Password)? Pick(string element, string type)
        {
            foreach (var s in provider.Elements(element).Where(e => (string?)e.Attribute("type") == type))
            {
                var socket = ((string?)s.Element("socketType") ?? "").Trim().ToUpperInvariant();
                ConnectionSecurity? security = socket switch { "SSL" => ConnectionSecurity.SslOnConnect, "STARTTLS" => ConnectionSecurity.StartTls, _ => null };
                if (security is null) continue; // never accept plain-text servers
                var host = Expand((string?)s.Element("hostname"));
                if (!int.TryParse((string?)s.Element("port"), out var port) || string.IsNullOrEmpty(host)) continue;
                var auths = s.Elements("authentication").Select(a => a.Value.Trim()).ToList();
                var oauth = auths.Contains("OAuth2", StringComparer.OrdinalIgnoreCase);
                var password = auths.Count == 0 || auths.Any(a => a.StartsWith("password", StringComparison.OrdinalIgnoreCase));
                return (new ServerEndpoint(host, port, security.Value), Expand((string?)s.Element("username")), oauth, password);
            }
            return null;
        }

        var imap = Pick("incomingServer", "imap");
        var smtp = Pick("outgoingServer", "smtp");
        if (imap is null || smtp is null) return null;
        var known = KnownProviders.All.FirstOrDefault(p => p.Imap.Host.Equals(imap.Value.Endpoint.Host, StringComparison.OrdinalIgnoreCase));
        return new DiscoveryResult
        {
            EmailAddress = email,
            Imap = imap.Value.Endpoint,
            Smtp = smtp.Value.Endpoint,
            Username = string.IsNullOrEmpty(imap.Value.Username) ? email : imap.Value.Username,
            Source = source,
            ProviderId = known?.Id,
            ProviderName = (string?)provider.Element("displayName") ?? known?.Name,
            OAuthProviderId = imap.Value.OAuth ? known?.OAuthProviderId ?? OAuthByHost(imap.Value.Endpoint.Host) : null,
            SupportsPassword = imap.Value.Password,
            ServerSavesSentCopy = known?.ServerSavesSentCopy ?? false,
            Notes = known?.Notes,
        };
    }

    internal static string? OAuthByHost(string host) => OAuth.OAuthProviderDefinition.BuiltIn
        .FirstOrDefault(p => p.MailHosts.Contains(host, StringComparer.OrdinalIgnoreCase))?.Id;
}

/// <summary>Microsoft Autodiscover (POX) — some servers publish IMAP/SMTP settings there without authentication.</summary>
public static class AutodiscoverParser
{
    public static string BuildRequest(string email) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<Autodiscover xmlns=\"http://schemas.microsoft.com/exchange/autodiscover/outlook/requestschema/2006\">" +
        $"<Request><EMailAddress>{System.Security.SecurityElement.Escape(email)}</EMailAddress>" +
        "<AcceptableResponseSchema>http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006a</AcceptableResponseSchema>" +
        "</Request></Autodiscover>";

    public static DiscoveryResult? Parse(string xml, string email)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return null; }
        var protocols = doc.Descendants().Where(e => e.Name.LocalName == "Protocol").ToList();
        ServerEndpoint? Get(string type, out string? login)
        {
            login = null;
            var p = protocols.FirstOrDefault(x => x.Elements().Any(e => e.Name.LocalName == "Type" && e.Value.Trim().Equals(type, StringComparison.OrdinalIgnoreCase)));
            if (p is null) return null;
            string? V(string n) => p.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value.Trim();
            var server = V("Server");
            if (string.IsNullOrEmpty(server) || !int.TryParse(V("Port"), out var port)) return null;
            login = V("LoginName");
            var ssl = !string.Equals(V("SSL"), "off", StringComparison.OrdinalIgnoreCase);
            var encryption = V("Encryption");
            ConnectionSecurity? sec = encryption?.ToUpperInvariant() switch
            {
                "TLS" => ConnectionSecurity.StartTls,
                "SSL" => ConnectionSecurity.SslOnConnect,
                "NONE" => null,
                _ => ssl ? (port is 993 or 465 ? ConnectionSecurity.SslOnConnect : ConnectionSecurity.StartTls) : null,
            };
            return sec is null ? null : new ServerEndpoint(server, port, sec.Value);
        }
        var imap = Get("IMAP", out var login);
        var smtp = Get("SMTP", out _);
        if (imap is null || smtp is null) return null;
        return new DiscoveryResult
        {
            EmailAddress = email,
            Imap = imap,
            Smtp = smtp,
            Username = string.IsNullOrEmpty(login) ? email : login,
            Source = DiscoverySource.Autodiscover,
        };
    }
}

/// <summary>Verifies that a host really speaks IMAP/SMTP with a valid TLS certificate (no credentials sent).</summary>
public interface IServerProber
{
    Task<bool> ProbeImapAsync(ServerEndpoint endpoint, CancellationToken ct);
    Task<bool> ProbeSmtpAsync(ServerEndpoint endpoint, CancellationToken ct);
}

public sealed class MailKitServerProber : IServerProber
{
    public async Task<bool> ProbeImapAsync(ServerEndpoint e, CancellationToken ct)
    {
        using var client = new ImapClient { Timeout = 6000 };
        var check = CertificateTrust.Shared.Attach(client, e.Host, e.Port, "IMAP");
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(e.Host, e.Port, MailKitImapSession.ToSocketOptions(e.Security), cts.Token).ConfigureAwait(false);
            var ok = client.IsSecure;
            await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
            return ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return check.Rejected is { CanBeTrusted: true }; }
    }

    public async Task<bool> ProbeSmtpAsync(ServerEndpoint e, CancellationToken ct)
    {
        using var client = new SmtpClient { Timeout = 6000 };
        var check = CertificateTrust.Shared.Attach(client, e.Host, e.Port, "SMTP");
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(e.Host, e.Port, MailKitImapSession.ToSocketOptions(e.Security), cts.Token).ConfigureAwait(false);
            var ok = client.IsSecure;
            await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
            return ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return check.Rejected is { CanBeTrusted: true }; }
    }
}

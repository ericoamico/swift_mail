using System.Text;
using Microsoft.Extensions.Logging;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;

namespace SwiftMail.Infrastructure.Providers;

/// <summary>
/// Automatic account configuration. Order: built-in provider list → ISP autoconfig (HTTPS) → Thunderbird ISPDB →
/// DNS SRV (RFC 6186/8314) → MX-based provider detection → Microsoft Autodiscover → TLS-verified host probing.
/// Returns null when nothing trustworthy was found; the UI then shows manual configuration.
/// </summary>
public sealed class DiscoveryService : IDiscoveryService
{
    private readonly HttpClient _http;
    private readonly IDnsResolver _dns;
    private readonly IServerProber _prober;
    private readonly ILogger<DiscoveryService> _log;

    public DiscoveryService(HttpClient http, IDnsResolver dns, IServerProber prober, ILogger<DiscoveryService> log)
    {
        _http = http;
        _dns = dns;
        _prober = prober;
        _log = log;
    }

    public async Task<DiscoveryResult?> DiscoverAsync(string emailAddress, IProgress<string>? progress, CancellationToken ct = default)
    {
        emailAddress = emailAddress.Trim();
        if (!AddressHelper.IsValidAddress(emailAddress)) throw new MailException(MailErrorKind.InvalidInput, "Informe um endereço de e-mail válido.");
        var domain = AddressHelper.DomainOf(emailAddress);

        progress?.Report("Verificando provedores conhecidos…");
        if (KnownProviders.ByDomain(domain) is { } known) return KnownProviders.ToResult(known, emailAddress, DiscoverySource.KnownProvider);

        progress?.Report("Consultando configuração automática do domínio…");
        var enc = Uri.EscapeDataString(emailAddress);
        foreach (var url in new[]
                 {
                     $"https://autoconfig.{domain}/mail/config-v1.1.xml?emailaddress={enc}",
                     $"https://{domain}/.well-known/autoconfig/mail/config-v1.1.xml?emailaddress={enc}",
                 })
        {
            if (await TryGetXmlAsync(url, ct).ConfigureAwait(false) is { } xml && AutoconfigParser.Parse(xml, emailAddress, DiscoverySource.Autoconfig) is { } r)
                return r;
        }

        progress?.Report("Consultando base de dados de provedores (ISPDB)…");
        if (await FromIspdbAsync(domain, emailAddress, ct).ConfigureAwait(false) is { } ispdb) return ispdb;

        progress?.Report("Consultando registros DNS SRV…");
        if (await FromSrvAsync(domain, emailAddress, ct).ConfigureAwait(false) is { } srv) return srv;

        progress?.Report("Consultando registros MX…");
        IReadOnlyList<string> mx = Array.Empty<string>();
        try { mx = await _dns.QueryMxAsync(domain, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogInformation("MX lookup failed: {Type}", ex.GetType().Name); }
        foreach (var host in mx)
        {
            if (KnownProviders.ByMxHost(host) is { } byMx)
            {
                var result = KnownProviders.ToResult(byMx, emailAddress, DiscoverySource.MxRecord);
                return result;
            }
        }
        foreach (var mxDomain in mx.Select(BaseDomain).Where(d => d is not null && !d.Equals(domain, StringComparison.OrdinalIgnoreCase)).Distinct().Take(2))
        {
            if (await FromIspdbAsync(mxDomain!, emailAddress, ct).ConfigureAwait(false) is { } viaMx) return viaMx;
        }

        progress?.Report("Consultando Autodiscover…");
        if (await FromAutodiscoverAsync(domain, emailAddress, ct).ConfigureAwait(false) is { } ad) return ad;

        progress?.Report("Testando servidores comuns (com verificação de certificado)…");
        return await ProbeAsync(domain, emailAddress, ct).ConfigureAwait(false);
    }

    internal static string? BaseDomain(string host)
    {
        var parts = host.TrimEnd('.').Split('.');
        if (parts.Length < 2) return null;
        // Handle common two-level public suffixes such as com.br / co.uk.
        var twoLevel = parts.Length >= 3 && parts[^2].Length <= 3 && parts[^1].Length == 2;
        return twoLevel ? string.Join('.', parts[^3..]) : string.Join('.', parts[^2..]);
    }

    private async Task<DiscoveryResult?> FromIspdbAsync(string domain, string email, CancellationToken ct)
    {
        var xml = await TryGetXmlAsync($"https://autoconfig.thunderbird.net/v1.1/{Uri.EscapeDataString(domain)}", ct).ConfigureAwait(false);
        return xml is null ? null : AutoconfigParser.Parse(xml, email, DiscoverySource.Ispdb);
    }

    private async Task<DiscoveryResult?> FromSrvAsync(string domain, string email, CancellationToken ct)
    {
        try
        {
            async Task<ServerEndpoint?> First(string svc, ConnectionSecurity sec)
            {
                var list = await _dns.QuerySrvAsync($"{svc}._tcp.{domain}", ct).ConfigureAwait(false);
                return list.Count == 0 ? null : new ServerEndpoint(list[0].Host, list[0].Port, sec);
            }
            var imap = await First("_imaps", ConnectionSecurity.SslOnConnect).ConfigureAwait(false) ?? await First("_imap", ConnectionSecurity.StartTls).ConfigureAwait(false);
            var smtp = await First("_submissions", ConnectionSecurity.SslOnConnect).ConfigureAwait(false) ?? await First("_submission", ConnectionSecurity.StartTls).ConfigureAwait(false);
            if (imap is null || smtp is null) return null;
            return new DiscoveryResult
            {
                EmailAddress = email,
                Imap = imap,
                Smtp = smtp,
                Username = email,
                Source = DiscoverySource.DnsSrv,
                OAuthProviderId = AutoconfigParser.OAuthByHost(imap.Host),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogInformation("SRV lookup failed: {Type}", ex.GetType().Name);
            return null;
        }
    }

    private async Task<DiscoveryResult?> FromAutodiscoverAsync(string domain, string email, CancellationToken ct)
    {
        foreach (var url in new[] { $"https://autodiscover.{domain}/autodiscover/autodiscover.xml", $"https://{domain}/autodiscover/autodiscover.xml" })
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));
                using var content = new StringContent(AutodiscoverParser.BuildRequest(email), Encoding.UTF8, "text/xml");
                using var response = await _http.PostAsync(url, content, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps) continue;
                var xml = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                if (AutodiscoverParser.Parse(xml, email) is { } r) return r;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
            }
        }
        return null;
    }

    private async Task<DiscoveryResult?> ProbeAsync(string domain, string email, CancellationToken ct)
    {
        var imapCandidates = new[]
        {
            new ServerEndpoint($"imap.{domain}", 993, ConnectionSecurity.SslOnConnect),
            new ServerEndpoint($"mail.{domain}", 993, ConnectionSecurity.SslOnConnect),
            new ServerEndpoint($"imap.{domain}", 143, ConnectionSecurity.StartTls),
            new ServerEndpoint($"mail.{domain}", 143, ConnectionSecurity.StartTls),
        };
        var smtpCandidates = new[]
        {
            new ServerEndpoint($"smtp.{domain}", 465, ConnectionSecurity.SslOnConnect),
            new ServerEndpoint($"smtp.{domain}", 587, ConnectionSecurity.StartTls),
            new ServerEndpoint($"mail.{domain}", 465, ConnectionSecurity.SslOnConnect),
            new ServerEndpoint($"mail.{domain}", 587, ConnectionSecurity.StartTls),
        };
        ServerEndpoint? imap = null, smtp = null;
        foreach (var c in imapCandidates)
            if (await _prober.ProbeImapAsync(c, ct).ConfigureAwait(false)) { imap = c; break; }
        if (imap is null) return null;
        foreach (var c in smtpCandidates)
            if (await _prober.ProbeSmtpAsync(c, ct).ConfigureAwait(false)) { smtp = c; break; }
        if (smtp is null) return null;
        return new DiscoveryResult
        {
            EmailAddress = email,
            Imap = imap,
            Smtp = smtp,
            Username = email,
            Source = DiscoverySource.Probe,
            Notes = "Servidores encontrados por teste de conexão. Confira as configurações antes de continuar.",
        };
    }

    private async Task<string?> TryGetXmlAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await _http.GetAsync(url, cts.Token).ConfigureAwait(false);
            // Never accept a configuration that ended up being served over plain HTTP after redirects.
            if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps) return null;
            if (response.Content.Headers.ContentLength > 1024 * 1024) return null;
            var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return text.Contains("<clientConfig", StringComparison.OrdinalIgnoreCase) ? text : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}

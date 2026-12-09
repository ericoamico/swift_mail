using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Providers;

namespace SwiftMail.Tests.Unit;

public class DiscoveryTests
{
    private sealed class FakeDns : IDnsResolver
    {
        public Dictionary<string, List<SrvTarget>> Srv { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> Mx { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Task<IReadOnlyList<SrvTarget>> QuerySrvAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SrvTarget>>(Srv.TryGetValue(name, out var l) ? l : new List<SrvTarget>());
        public Task<IReadOnlyList<string>> QueryMxAsync(string domain, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Mx.TryGetValue(domain, out var l) ? l : new List<string>());
    }

    private sealed class FakeProber(params ServerEndpoint[] reachable) : IServerProber
    {
        public List<ServerEndpoint> Probed { get; } = new();
        public Task<bool> ProbeImapAsync(ServerEndpoint e, CancellationToken ct) { Probed.Add(e); return Task.FromResult(reachable.Contains(e)); }
        public Task<bool> ProbeSmtpAsync(ServerEndpoint e, CancellationToken ct) { Probed.Add(e); return Task.FromResult(reachable.Contains(e)); }
    }

    private const string AutoconfigXml = """
        <clientConfig version="1.1">
          <emailProvider id="isp.test">
            <displayName>ISP de Teste</displayName>
            <incomingServer type="pop3"><hostname>pop.isp-hosting.test</hostname><port>995</port><socketType>SSL</socketType></incomingServer>
            <incomingServer type="imap"><hostname>plain.isp-hosting.test</hostname><port>143</port><socketType>plain</socketType><username>%EMAILADDRESS%</username><authentication>password-cleartext</authentication></incomingServer>
            <incomingServer type="imap"><hostname>imap.isp-hosting.test</hostname><port>993</port><socketType>SSL</socketType><username>%EMAILLOCALPART%</username><authentication>password-cleartext</authentication></incomingServer>
            <outgoingServer type="smtp"><hostname>smtp.isp-hosting.test</hostname><port>587</port><socketType>STARTTLS</socketType><username>%EMAILADDRESS%</username><authentication>password-cleartext</authentication></outgoingServer>
          </emailProvider>
        </clientConfig>
        """;

    private static DiscoveryService Create(FakeHttpHandler http, FakeDns? dns = null, FakeProber? prober = null) =>
        new(new HttpClient(http), dns ?? new FakeDns(), prober ?? new FakeProber(), NullLogger<DiscoveryService>.Instance);

    private static FakeHttpHandler NoHttp() => new((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));

    [Fact]
    public async Task KnownProvider_IsUsedFirst()
    {
        var http = NoHttp();
        var r = (await Create(http).DiscoverAsync("alguem@gmail.com", null))!;
        Assert.Equal(DiscoverySource.KnownProvider, r.Source);
        Assert.Equal("imap.gmail.com", r.Imap.Host);
        Assert.Equal("google", r.OAuthProviderId);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Autoconfig_UsesServerHostsFromConfig_NotTheEmailDomain_AndSkipsPlainText()
    {
        var http = new FakeHttpHandler((req, _) => req.RequestUri!.Host == "autoconfig.exemplo.test"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AutoconfigXml) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var r = (await Create(http).DiscoverAsync("joao@exemplo.test", null))!;
        Assert.Equal(DiscoverySource.Autoconfig, r.Source);
        Assert.Equal(new ServerEndpoint("imap.isp-hosting.test", 993, ConnectionSecurity.SslOnConnect), r.Imap);
        Assert.Equal(new ServerEndpoint("smtp.isp-hosting.test", 587, ConnectionSecurity.StartTls), r.Smtp);
        Assert.Equal("joao", r.Username);
    }

    [Fact]
    public void AutoconfigParser_ReturnsNullWhenOnlyPlainTextServersExist()
    {
        var xml = AutoconfigXml.Replace("<socketType>SSL</socketType></incomingServer>\n", "").Replace("imap.isp-hosting.test</hostname><port>993</port><socketType>SSL", "imap.isp-hosting.test</hostname><port>993</port><socketType>plain");
        Assert.Null(AutoconfigParser.Parse(xml, "a@exemplo.test", DiscoverySource.Autoconfig));
    }

    [Fact]
    public async Task Srv_IsUsedWhenNoAutoconfig()
    {
        var dns = new FakeDns();
        dns.Srv["_imaps._tcp.empresa.test"] = new() { new SrvTarget("mx1.hospedagem.test", 993, 0, 1) };
        dns.Srv["_submission._tcp.empresa.test"] = new() { new SrvTarget("smtp.hospedagem.test", 587, 0, 1) };
        var r = (await Create(NoHttp(), dns).DiscoverAsync("ana@empresa.test", null))!;
        Assert.Equal(DiscoverySource.DnsSrv, r.Source);
        Assert.Equal("mx1.hospedagem.test", r.Imap.Host);
        Assert.Equal(ConnectionSecurity.StartTls, r.Smtp.Security);
    }

    [Fact]
    public async Task Mx_IdentifiesMicrosoft365CustomDomain()
    {
        var dns = new FakeDns();
        dns.Mx["contoso.test"] = new() { "contoso-test.mail.protection.outlook.com" };
        var r = (await Create(NoHttp(), dns).DiscoverAsync("ti@contoso.test", null))!;
        Assert.Equal(DiscoverySource.MxRecord, r.Source);
        Assert.Equal("outlook.office365.com", r.Imap.Host);
        Assert.Equal("microsoft", r.OAuthProviderId);
    }

    [Fact]
    public async Task Autodiscover_IsParsed()
    {
        const string xml = """
            <Autodiscover xmlns="http://schemas.microsoft.com/exchange/autodiscover/responseschema/2006">
              <Response xmlns="http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006a">
                <Account><Protocol><Type>IMAP</Type><Server>imap.corp-mail.test</Server><Port>993</Port><SSL>on</SSL><LoginName>u1</LoginName></Protocol>
                <Protocol><Type>SMTP</Type><Server>smtp.corp-mail.test</Server><Port>587</Port><Encryption>TLS</Encryption></Protocol></Account>
              </Response>
            </Autodiscover>
            """;
        var http = new FakeHttpHandler((req, _) => req.Method == HttpMethod.Post && req.RequestUri!.Host == "autodiscover.corp.test"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var r = (await Create(http).DiscoverAsync("x@corp.test", null))!;
        Assert.Equal(DiscoverySource.Autodiscover, r.Source);
        Assert.Equal(new ServerEndpoint("imap.corp-mail.test", 993, ConnectionSecurity.SslOnConnect), r.Imap);
        Assert.Equal(ConnectionSecurity.StartTls, r.Smtp.Security);
    }

    [Fact]
    public async Task Probe_IsLastResort_AndOnlyTriesTlsEndpoints()
    {
        var imap = new ServerEndpoint("mail.pequena.test", 993, ConnectionSecurity.SslOnConnect);
        var smtp = new ServerEndpoint("smtp.pequena.test", 587, ConnectionSecurity.StartTls);
        var prober = new FakeProber(imap, smtp);
        var r = (await Create(NoHttp(), prober: prober).DiscoverAsync("a@pequena.test", null))!;
        Assert.Equal(DiscoverySource.Probe, r.Source);
        Assert.Equal(imap, r.Imap);
        Assert.Equal(smtp, r.Smtp);
        Assert.All(prober.Probed, e => Assert.True(e.Port is 993 or 143 or 465 or 587));
    }

    [Fact]
    public async Task ReturnsNullWhenNothingFound()
    {
        Assert.Null(await Create(NoHttp()).DiscoverAsync("a@nada.test", null));
    }

    [Fact]
    public async Task RejectsInvalidAddress()
    {
        await Assert.ThrowsAsync<MailException>(() => Create(NoHttp()).DiscoverAsync("sem-arroba", null));
    }

    [Theory]
    [InlineData("mx1.mail.example.com.br", "example.com.br")]
    [InlineData("aspmx.l.google.com", "google.com")]
    [InlineData("localhost", null)]
    public void BaseDomain(string host, string? expected) => Assert.Equal(expected, DiscoveryService.BaseDomain(host));
}

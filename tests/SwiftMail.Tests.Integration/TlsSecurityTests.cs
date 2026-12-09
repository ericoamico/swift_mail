using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;
using SwiftMail.Infrastructure.Security;
using SwiftMail.Infrastructure.Smtp;

namespace SwiftMail.Tests.Integration;

/// <summary>
/// Security behaviour against hostile/misconfigured servers simulated in-process on the loopback interface.
/// These run everywhere (no external servers needed).
/// </summary>
public class TlsSecurityTests
{
    private static Account AccountFor(int port, ConnectionSecurity security) => new()
    {
        Id = 1, EmailAddress = "teste@localhost", ImapHost = "localhost", ImapPort = port, ImapSecurity = security, ImapUsername = "teste",
        SmtpHost = "localhost", SmtpPort = port, SmtpSecurity = security, SmtpUsername = "teste", AuthMethod = AuthMethod.Password,
    };

    private static readonly MailCredentials Creds = new() { Username = "teste", Password = "senha-de-teste" };

    /// <summary>Plain-text server that never offers STARTTLS. Records everything the client sends.</summary>
    private sealed class PlainServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        public StringBuilder Received { get; } = new();
        public int Port { get; }
        private readonly Task _loop;

        public PlainServer(string greeting, Func<string, string?> respond)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(async () =>
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream, Encoding.ASCII);
                    var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                    await writer.WriteLineAsync(greeting);
                    while (await reader.ReadLineAsync(_cts.Token) is { } line)
                    {
                        lock (Received) Received.AppendLine(line);
                        var reply = respond(line);
                        if (reply is null) break;
                        await writer.WriteAsync(reply.Replace("\n", "\r\n"));
                    }
                }
                catch (Exception) { /* client hung up */ }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
        }
    }

    [Fact]
    public async Task Imap_StartTlsRequired_ButServerDoesNotOfferIt_FailsWithoutSendingCredentials()
    {
        await using var server = new PlainServer("* OK [CAPABILITY IMAP4rev1 AUTH=PLAIN] servidor sem TLS", line =>
        {
            var tag = line.Split(' ')[0];
            return line.Contains("CAPABILITY", StringComparison.OrdinalIgnoreCase)
                ? $"* CAPABILITY IMAP4rev1 AUTH=PLAIN\n{tag} OK CAPABILITY completed\n"
                : $"{tag} BAD não suportado\n";
        });
        var ex = await Assert.ThrowsAsync<MailException>(() => MailKitImapSession.ConnectAsync(AccountFor(server.Port, ConnectionSecurity.StartTls), Creds, default));
        Assert.Equal(MailErrorKind.TlsNotSupported, ex.Kind);
        var sent = server.Received.ToString();
        Assert.DoesNotContain("senha-de-teste", sent);
        Assert.DoesNotContain("LOGIN", sent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AUTHENTICATE", sent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Smtp_StartTlsRequired_ButServerDoesNotOfferIt_FailsWithoutSending()
    {
        await using var server = new PlainServer("220 localhost ESMTP sem TLS", line =>
            line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase) ? "250-localhost\n250-AUTH PLAIN LOGIN\n250 8BITMIME\n"
            : line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase) ? "221 bye\n" : "502 não\n");
        var sender = new SmtpMailSender(new StaticCredentials(), new MimeMessageBuilder(new HtmlSanitizerService()), NullLogger<SmtpMailSender>.Instance);
        var states = new List<SendState>();
        var ex = await Assert.ThrowsAsync<MailException>(() => sender.SendAsync(new OutgoingMessage
        {
            Account = AccountFor(server.Port, ConnectionSecurity.StartTls), To = "destino@example.com", Subject = "x", Body = "conteúdo privado",
        }, new InlineProgress<SendProgress>(p => states.Add(p.State))));
        Assert.Equal(MailErrorKind.TlsNotSupported, ex.Kind);
        Assert.DoesNotContain(SendState.Sent, states);
        Assert.Equal(SendState.Failed, states.Last());
        var sent = server.Received.ToString();
        Assert.DoesNotContain("AUTH", sent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MAIL FROM", sent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("conteúdo privado", sent);
    }

    private static X509Certificate2 SelfSigned(string cn)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        using var ephemeral = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    /// <summary>IMAPS server presenting the given certificates (one per connection, in order) and refusing every login.</summary>
    private sealed class TlsImapServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _loop;
        public int Port { get; }
        public int LoginAttempts;

        public TlsImapServer(params X509Certificate2[] certificates)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(async () =>
            {
                foreach (var cert in certificates)
                {
                    try
                    {
                        using var client = await _listener.AcceptTcpClientAsync();
                        await using var ssl = new SslStream(client.GetStream());
                        await ssl.AuthenticateAsServerAsync(cert);
                        var reader = new StreamReader(ssl, Encoding.ASCII);
                        var writer = new StreamWriter(ssl, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                        await writer.WriteLineAsync("* OK [CAPABILITY IMAP4rev1 AUTH=PLAIN] pronto");
                        while (await reader.ReadLineAsync() is { } line)
                        {
                            var tag = line.Split(' ')[0];
                            if (line.Contains("AUTHENTICATE", StringComparison.OrdinalIgnoreCase) || line.Contains("LOGIN", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Increment(ref LoginAttempts);
                                await writer.WriteLineAsync($"{tag} NO [AUTHENTICATIONFAILED] credenciais invalidas");
                            }
                            else if (line.Contains("CAPABILITY", StringComparison.OrdinalIgnoreCase))
                                await writer.WriteLineAsync($"* CAPABILITY IMAP4rev1 AUTH=PLAIN\r\n{tag} OK feito");
                            else await writer.WriteLineAsync($"{tag} BAD nao suportado");
                        }
                    }
                    catch (Exception) { /* client aborted the handshake or hung up */ }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
        }
    }

    [Fact]
    public async Task UntrustedCertificate_IsRejected_ThenOnlyThatExactCertificateCanBeTrusted()
    {
        using var cert = SelfSigned("servidor-interno");
        using var other = SelfSigned("impostor");
        var previous = CertificateTrust.Shared;
        var trust = new CertificateTrust(null);
        CertificateTrust.Shared = trust;
        try
        {
            await using var server = new TlsImapServer(cert, cert, other);
            var account = AccountFor(server.Port, ConnectionSecurity.SslOnConnect);

            // 1. Refused, without sending credentials, and described for the user.
            var ex = await Assert.ThrowsAsync<CertificateRejectedException>(() => MailKitImapSession.ConnectAsync(account, Creds, default));
            Assert.Equal(MailErrorKind.Certificate, ex.Kind);
            Assert.Equal(0, server.LoginAttempts);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(cert.RawData)), ex.Details.Sha256);
            Assert.Equal(server.Port, ex.Details.Port);
            Assert.Equal("IMAP", ex.Details.Protocol);
            Assert.Contains("servidor-interno", ex.Details.Subject);
            Assert.True(ex.Details.CanBeTrusted);
            Assert.Contains(ex.Details.Problems, p => p.Contains("autoridade"));

            // 2. After the user trusts it, TLS succeeds and the client reaches the login step.
            await trust.TrustAsync(ex.Details);
            var login = await Assert.ThrowsAsync<MailException>(() => MailKitImapSession.ConnectAsync(account, Creds, default));
            Assert.Equal(MailErrorKind.AuthenticationFailed, login.Kind);
            var attempts = server.LoginAttempts;
            Assert.True(attempts >= 1);

            // 3. A different certificate on the same server is refused again (no blanket acceptance).
            var swapped = await Assert.ThrowsAsync<CertificateRejectedException>(() => MailKitImapSession.ConnectAsync(account, Creds, default));
            Assert.Contains("impostor", swapped.Details.Subject);
            Assert.Equal(attempts, server.LoginAttempts);
        }
        finally
        {
            CertificateTrust.Shared = previous;
        }
    }

    [Fact]
    public void SocketOptions_NeverAllowOpportunisticOrPlainText()
    {
        Assert.Equal(MailKit.Security.SecureSocketOptions.SslOnConnect, MailKitImapSession.ToSocketOptions(ConnectionSecurity.SslOnConnect));
        Assert.Equal(MailKit.Security.SecureSocketOptions.StartTls, MailKitImapSession.ToSocketOptions(ConnectionSecurity.StartTls));
        Assert.DoesNotContain(Enum.GetNames<ConnectionSecurity>(), n => n.Contains("None", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class StaticCredentials : Core.Interfaces.ICredentialProvider
    {
        public Task<MailCredentials> GetCredentialsAsync(Account account, bool forSmtp, bool forceRefresh, CancellationToken ct = default) => Task.FromResult(Creds);
    }
}

public sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

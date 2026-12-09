using SwiftMail.Infrastructure.Security;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging;
using MimeKit;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Imap;

namespace SwiftMail.Infrastructure.Smtp;

public sealed class SmtpMailSender(ICredentialProvider credentials, MimeMessageBuilder builder, ILogger<SmtpMailSender> log) : IMailSender
{
    public async Task SendAsync(OutgoingMessage message, IProgress<SendProgress>? progress, CancellationToken ct = default)
    {
        progress?.Report(new SendProgress(SendState.Preparing, "Preparando mensagem…"));
        var mime = builder.Build(message);
        await SendMimeAsync(message.Account, mime, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Sends an already built message. Returns only after the server accepted it (250 after DATA).</summary>
    public async Task SendMimeAsync(Account account, MimeMessage mime, IProgress<SendProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new SendProgress(SendState.Connecting, $"Conectando a {account.SmtpHost}…"));
        using var client = new SmtpClient { Timeout = 120_000 };
        var check = CertificateTrust.Shared.Attach(client, account.SmtpHost, account.SmtpPort, "SMTP");
        try
        {
            await client.ConnectAsync(account.SmtpHost, account.SmtpPort, MailKitImapSession.ToSocketOptions(account.SmtpSecurity), ct).ConfigureAwait(false);
            if (!client.IsSecure) throw new MailException(MailErrorKind.TlsNotSupported, $"A conexão com {account.SmtpHost} não está criptografada. Envio cancelado.");
            if (account.SmtpRequiresAuth)
            {
                var creds = await credentials.GetCredentialsAsync(account, forSmtp: true, forceRefresh: false, ct).ConfigureAwait(false);
                try
                {
                    await MailKitImapSession.AuthenticateAsync(client, creds, ct).ConfigureAwait(false);
                }
                catch (MailKit.Security.AuthenticationException) when (account.AuthMethod == AuthMethod.OAuth2)
                {
                    log.LogInformation("SMTP OAuth login rejected for account {AccountId}; refreshing token", account.Id);
                    creds = await credentials.GetCredentialsAsync(account, forSmtp: true, forceRefresh: true, ct).ConfigureAwait(false);
                    await MailKitImapSession.AuthenticateAsync(client, creds, ct).ConfigureAwait(false);
                }
            }
            progress?.Report(new SendProgress(SendState.Sending, "Enviando…"));
            await client.SendAsync(mime, ct).ConfigureAwait(false);
            progress?.Report(new SendProgress(SendState.Sent, "Mensagem enviada."));
            try { await client.DisconnectAsync(true, ct).ConfigureAwait(false); } catch { /* already sent */ }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var mapped = MailErrorMapper.Map(ex, account.SmtpHost, "SMTP", check);
            progress?.Report(new SendProgress(SendState.Failed, mapped.Message));
            throw mapped;
        }
    }

    /// <summary>Connects and authenticates without sending (account validation).</summary>
    public async Task TestAsync(Account account, MailCredentials creds, CancellationToken ct)
    {
        using var client = new SmtpClient { Timeout = 60_000 };
        var check = CertificateTrust.Shared.Attach(client, account.SmtpHost, account.SmtpPort, "SMTP");
        try
        {
            await client.ConnectAsync(account.SmtpHost, account.SmtpPort, MailKitImapSession.ToSocketOptions(account.SmtpSecurity), ct).ConfigureAwait(false);
            if (!client.IsSecure) throw new MailException(MailErrorKind.TlsNotSupported, $"A conexão com {account.SmtpHost} não está criptografada.");
            if (account.SmtpRequiresAuth) await MailKitImapSession.AuthenticateAsync(client, creds, ct).ConfigureAwait(false);
            await client.DisconnectAsync(true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw MailErrorMapper.Map(ex, account.SmtpHost, "SMTP", check);
        }
    }
}

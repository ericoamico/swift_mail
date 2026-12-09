using System.Net.Sockets;
using MailKit;
using MailKit.Security;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Imap;

/// <summary>Translates transport/protocol exceptions into user-facing Portuguese messages without leaking secrets.</summary>
public static class MailErrorMapper
{
    public static Exception Map(Exception ex, string host, string protocol, Security.CertificateCheck? check = null)
    {
        if (check?.Rejected is { } rejected && ex is not MailException and not OperationCanceledException)
        {
            var hint = rejected.CanBeTrusted
                ? " Se você conhece este servidor (por exemplo, um certificado interno da empresa), abra Contas > Editar e use \"Testar conexão\" para revisar o certificado e confiar nele."
                : "";
            return new CertificateRejectedException(rejected,
                $"O certificado de {host} ({protocol}) não é válido: {string.Join(" ", rejected.Problems)}{hint}", ex);
        }
        switch (ex)
        {
            case MailException:
            case OperationCanceledException:
                return ex;
            case SslHandshakeException:
                return new MailException(MailErrorKind.Certificate,
                    $"Não foi possível estabelecer uma conexão segura com {host} ({protocol}). O certificado do servidor é inválido, expirou, não corresponde ao nome do servidor ou a porta/segurança configurada está incorreta. Por segurança, a conexão foi recusada.", ex);
            case System.Security.Authentication.AuthenticationException ae when ae.InnerException is not null:
                return new MailException(MailErrorKind.Certificate, $"Falha na negociação TLS com {host} ({protocol}).", ex);
            case MailKit.Security.AuthenticationException:
                return new MailException(MailErrorKind.AuthenticationFailed,
                    $"O servidor {host} recusou o login ({protocol}). Verifique usuário e senha, ou autorize a conta novamente. Alguns provedores exigem senha de aplicativo ou OAuth.", ex);
            case NotSupportedException nse when nse.Message.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase):
                return new MailException(MailErrorKind.TlsNotSupported,
                    $"O servidor {host} não oferece STARTTLS ({protocol}). O SwiftMail não envia dados sem criptografia. Tente a segurança SSL/TLS (porta 993 para IMAP ou 465 para SMTP).", ex);
            case SocketException se:
                return se.SocketErrorCode switch
                {
                    SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain =>
                        new MailException(MailErrorKind.Dns, $"Servidor {host} não encontrado. Verifique o endereço do servidor e sua conexão com a internet.", ex),
                    SocketError.ConnectionRefused =>
                        new MailException(MailErrorKind.Network, $"O servidor {host} recusou a conexão ({protocol}). Verifique a porta configurada.", ex),
                    SocketError.TimedOut =>
                        new MailException(MailErrorKind.Timeout, $"Tempo esgotado ao conectar a {host} ({protocol}).", ex),
                    SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown =>
                        new MailException(MailErrorKind.Network, "Sem conexão com a rede.", ex),
                    _ => new MailException(MailErrorKind.Network, $"Erro de rede ao conectar a {host} ({protocol}): {se.SocketErrorCode}.", ex),
                };
            case TimeoutException:
                return new MailException(MailErrorKind.Timeout, $"Tempo esgotado na comunicação com {host} ({protocol}).", ex);
            case ImapCommandException ice:
                return new MailException(MailErrorKind.ServerRejected, $"O servidor IMAP rejeitou a operação: {ice.ResponseText}", ex);
            case SmtpCommandException sce:
                return new MailException(MailErrorKind.ServerRejected, DescribeSmtp(sce), ex);
            case SmtpProtocolException:
            case ImapProtocolException:
            case ServiceNotConnectedException:
            case IOException:
                return new MailException(MailErrorKind.Network, $"A conexão com {host} ({protocol}) foi interrompida.", ex);
            default:
                return new MailException(MailErrorKind.Unknown, $"Erro inesperado ao comunicar com {host} ({protocol}): {ex.GetType().Name}.", ex);
        }
    }

    private static string DescribeSmtp(SmtpCommandException ex) => ex.ErrorCode switch
    {
        SmtpErrorCode.RecipientNotAccepted => $"O servidor recusou o destinatário {ex.Mailbox?.Address}: {ex.Message}",
        SmtpErrorCode.SenderNotAccepted => $"O servidor recusou o remetente {ex.Mailbox?.Address}: {ex.Message}",
        SmtpErrorCode.MessageNotAccepted => $"O servidor recusou a mensagem: {ex.Message}",
        _ => $"O servidor SMTP retornou um erro ({(int)ex.StatusCode}): {ex.Message}",
    };

    /// <summary>True for errors after which the connection should be discarded and retried.</summary>
    public static bool IsConnectionBroken(Exception ex) => ex is IOException or ImapProtocolException or ServiceNotConnectedException or SocketException
        || (ex is MailException me && me.Kind is MailErrorKind.Network or MailErrorKind.Timeout)
        || (ex.InnerException is not null && IsConnectionBroken(ex.InnerException));
}

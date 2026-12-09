using MimeKit;
using MimeKit.Utils;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Email;

public sealed class MimeMessageBuilder(IHtmlSanitizerService html)
{
    public const string DraftIdHeader = "X-SwiftMail-Draft-Id";
    public const string DraftRevisionHeader = "X-SwiftMail-Draft-Revision";

    /// <summary>Builds the MIME message. When <paramref name="forDraft"/> is false, at least one recipient is required.</summary>
    public MimeMessage Build(OutgoingMessage m, bool forDraft = false)
    {
        var to = AddressHelper.ParseList(m.To, "Para");
        var cc = AddressHelper.ParseList(m.Cc, "Cc");
        var bcc = AddressHelper.ParseList(m.Bcc, "Cco");
        if (!forDraft && to.Count + cc.Count + bcc.Count == 0)
            throw new MailException(MailErrorKind.InvalidInput, "Informe pelo menos um destinatário.");
        if (!forDraft) AttachmentPolicy.ThrowIfInvalid(m.AttachmentPaths);

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(string.IsNullOrWhiteSpace(m.Account.SenderName) ? null : m.Account.SenderName, m.Account.EmailAddress));
        message.To.AddRange(to);
        message.Cc.AddRange(cc);
        message.Bcc.AddRange(bcc);
        message.Subject = m.Subject ?? "";
        message.Date = DateTimeOffset.Now;
        var domain = AddressHelper.DomainOf(m.Account.EmailAddress);
        message.MessageId = MimeUtils.GenerateMessageId(string.IsNullOrEmpty(domain) ? "swiftmail.local" : domain);
        if (!string.IsNullOrWhiteSpace(m.InReplyTo)) message.InReplyTo = m.InReplyTo.Trim().Trim('<', '>');
        if (!string.IsNullOrWhiteSpace(m.References))
            foreach (var r in m.References.Split(' ', StringSplitOptions.RemoveEmptyEntries)) message.References.Add(r.Trim('<', '>'));
        message.Headers.Add("X-Mailer", "SwiftMail");
        if (forDraft && m.DraftKey is not null)
        {
            message.Headers.Add(DraftIdHeader, m.DraftKey);
            message.Headers.Add(DraftRevisionHeader, m.DraftRevision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var builder = new BodyBuilder();
        if (m.IsHtml)
        {
            builder.HtmlBody = m.Body;
            builder.TextBody = html.HtmlToText(m.Body);
        }
        else
        {
            builder.TextBody = m.Body ?? "";
        }
        foreach (var path in m.AttachmentPaths)
        {
            if (forDraft && !File.Exists(path)) continue;
            var entity = builder.Attachments.Add(path);
            // Base64 keeps attachments byte-for-byte (text encodings would canonicalise line endings of e.g. CSV files).
            if (entity is MimePart part) part.ContentTransferEncoding = ContentEncoding.Base64;
        }
        message.Body = builder.ToMessageBody();
        return message;
    }
}

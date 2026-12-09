using MimeKit;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;

namespace SwiftMail.Tests.Unit;

public class MimeMessageBuilderTests
{
    private readonly MimeMessageBuilder _builder = new(new HtmlSanitizerService());
    private static readonly Account Acc = new() { EmailAddress = "eu@example.org", SenderName = "Eu Mesmo" };

    [Fact]
    public void BuildsHeadersAndRecipients()
    {
        var m = _builder.Build(new OutgoingMessage
        {
            Account = Acc, To = "Ana <ana@example.com>, bob@example.net", Cc = "c@example.com", Bcc = "oculto@example.com",
            Subject = "Assunto ç", Body = "Olá", InReplyTo = "<orig@x>", References = "<a@x> <orig@x>",
        });
        Assert.Equal("eu@example.org", m.From.Mailboxes.Single().Address);
        Assert.Equal("Eu Mesmo", m.From.Mailboxes.Single().Name);
        Assert.Equal(2, m.To.Count);
        Assert.Single(m.Cc);
        Assert.Single(m.Bcc);
        Assert.Equal("Assunto ç", m.Subject);
        Assert.Equal("orig@x", m.InReplyTo);
        Assert.Equal(new[] { "a@x", "orig@x" }, m.References.ToArray());
        Assert.EndsWith("@example.org", m.MessageId);
        Assert.Equal("Olá", m.TextBody.Trim());
    }

    [Fact]
    public void HtmlMessages_IncludePlainTextAlternative()
    {
        var m = _builder.Build(new OutgoingMessage { Account = Acc, To = "a@example.com", Body = "<p>Olá <b>mundo</b></p>", IsHtml = true });
        Assert.NotNull(m.HtmlBody);
        Assert.Contains("Olá mundo", m.TextBody);
        Assert.IsType<MultipartAlternative>(m.Body);
    }

    [Fact]
    public void RequiresRecipient_ExceptForDrafts()
    {
        var ex = Assert.Throws<MailException>(() => _builder.Build(new OutgoingMessage { Account = Acc, Body = "x" }));
        Assert.Equal(MailErrorKind.InvalidInput, ex.Kind);
        var draft = _builder.Build(new OutgoingMessage { Account = Acc, Body = "x", DraftKey = "k1", DraftRevision = 3 }, forDraft: true);
        Assert.Equal("k1", draft.Headers[MimeMessageBuilder.DraftIdHeader]);
        Assert.Equal("3", draft.Headers[MimeMessageBuilder.DraftRevisionHeader]);
    }

    [Fact]
    public void RejectsInvalidAddresses()
    {
        var ex = Assert.Throws<MailException>(() => _builder.Build(new OutgoingMessage { Account = Acc, To = "nao é email", Body = "x" }));
        Assert.Equal(MailErrorKind.InvalidInput, ex.Kind);
    }

    [Fact]
    public void AddsAttachments()
    {
        var file = Path.Combine(Path.GetTempPath(), $"swiftmail-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "linha1\nlinha2\n");
        try
        {
            var m = _builder.Build(new OutgoingMessage { Account = Acc, To = "a@example.com", Body = "x", AttachmentPaths = new[] { file } });
            var att = (MimePart)Assert.Single(m.Attachments);
            Assert.Equal(Path.GetFileName(file), att.ContentDisposition.FileName);
            Assert.Equal(ContentEncoding.Base64, att.ContentTransferEncoding);
            // Round trip through serialisation keeps the bytes (LF line endings) intact.
            using var ms = new MemoryStream();
            m.WriteTo(ms);
            ms.Position = 0;
            var parsed = MimeMessage.Load(ms);
            using var decoded = new MemoryStream();
            ((MimePart)parsed.Attachments.Single()).Content.DecodeTo(decoded);
            Assert.Equal("linha1\nlinha2\n", System.Text.Encoding.UTF8.GetString(decoded.ToArray()));
        }
        finally { File.Delete(file); }
    }
}

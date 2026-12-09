using SwiftMail.Core.Entities;
using SwiftMail.Infrastructure.Email;

namespace SwiftMail.Tests.Unit;

public class ComposeHelpersTests
{
    private static Message Original() => new()
    {
        FromName = "Ana", FromAddress = "ana@example.com",
        To = "Eu <me@example.org>, Bruno <bruno@example.net>",
        Cc = "carla@example.com, ME@EXAMPLE.ORG",
        Subject = "Reunião", MessageIdHeader = "abc@example.com", References = "<r1@x> <r2@x>",
        Date = new DateTimeOffset(2025, 3, 4, 10, 30, 0, TimeSpan.Zero),
    };

    [Theory]
    [InlineData("Olá", "Re: Olá")]
    [InlineData("Re: Olá", "Re: Olá")]
    [InlineData("RES: Olá", "RES: Olá")]
    [InlineData("", "Re: ")]
    public void ReplySubject_AddsPrefixOnce(string input, string expected) => Assert.Equal(expected, ComposeHelpers.ReplySubject(input));

    [Theory]
    [InlineData("Olá", "Fwd: Olá")]
    [InlineData("ENC: Olá", "ENC: Olá")]
    [InlineData("fw: x", "fw: x")]
    public void ForwardSubject_AddsPrefixOnce(string input, string expected) => Assert.Equal(expected, ComposeHelpers.ForwardSubject(input));

    [Fact]
    public void Reply_GoesToSenderOnly()
    {
        var (to, cc) = ComposeHelpers.ReplyRecipients(Original(), new[] { "me@example.org" }, replyAll: false);
        Assert.Equal("Ana <ana@example.com>", to);
        Assert.Equal("", cc);
    }

    [Fact]
    public void ReplyAll_ExcludesOwnAddressesAndDuplicates()
    {
        var (to, cc) = ComposeHelpers.ReplyRecipients(Original(), new[] { "me@example.org" }, replyAll: true);
        Assert.Equal("Ana <ana@example.com>", to);
        Assert.Contains("bruno@example.net", cc);
        Assert.Contains("carla@example.com", cc);
        Assert.DoesNotContain("me@example.org", cc, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Reply_UsesReplyToWhenPresent()
    {
        var m = Original();
        m.ReplyTo = "lista@example.com";
        var (to, _) = ComposeHelpers.ReplyRecipients(m, Array.Empty<string>(), false);
        Assert.Equal("lista@example.com", to);
    }

    [Fact]
    public void Reply_ToOwnSentMessage_AnswersOriginalRecipients()
    {
        var m = new Message { FromAddress = "me@example.org", To = "bob@example.net" };
        var (to, _) = ComposeHelpers.ReplyRecipients(m, new[] { "me@example.org" }, false);
        Assert.Equal("bob@example.net", to);
    }

    [Fact]
    public void References_AppendsMessageId()
    {
        Assert.Equal("<r1@x> <r2@x> <abc@example.com>", ComposeHelpers.BuildReferences(Original()));
    }

    [Fact]
    public void QuoteForReplyText_PrefixesEveryLine()
    {
        var quoted = ComposeHelpers.QuoteForReplyText(Original(), "linha 1\nlinha 2");
        Assert.Contains("> linha 1\n> linha 2", quoted);
        Assert.Contains("Ana <ana@example.com> escreveu:", quoted);
    }

    [Fact]
    public void QuoteForReplyHtml_EncodesPlainText()
    {
        var html = ComposeHelpers.QuoteForReplyHtml(Original(), null, "<script>x</script>");
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void MakePreview_CollapsesWhitespaceAndTruncates()
    {
        Assert.Equal("a b c", ComposeHelpers.MakePreview("a\r\n\t b   c"));
        Assert.True(ComposeHelpers.MakePreview(new string('x', 500), 50).Length <= 51);
    }
}

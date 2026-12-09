using SwiftMail.Infrastructure.Email;

namespace SwiftMail.Tests.Unit;

public class HtmlSanitizerTests
{
    private readonly HtmlSanitizerService _s = new();

    [Fact]
    public void RemovesScriptsEventHandlersAndActiveContent()
    {
        var (html, _) = _s.Sanitize("<p onclick=\"steal()\">Oi</p><script>alert(1)</script><iframe src=\"https://x\"></iframe>" +
                                    "<form action=\"https://x\"><input name=a></form><a href=\"javascript:alert(1)\">x</a><object data=x></object>", false);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<iframe", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<form", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<input", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<object", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Oi", html);
    }

    [Fact]
    public void BlocksRemoteImagesByDefault_AndReportsIt()
    {
        var (html, blocked) = _s.Sanitize("<p>x</p><img src=\"https://tracker.example/pixel.gif\">", allowRemoteContent: false);
        Assert.True(blocked);
        Assert.DoesNotContain("tracker.example", html);
        Assert.Contains("img-src data:;", html);
    }

    [Fact]
    public void AllowsRemoteImagesWhenRequested()
    {
        var (html, blocked) = _s.Sanitize("<img src=\"https://cdn.example/logo.png\">", allowRemoteContent: true);
        Assert.False(blocked);
        Assert.Contains("https://cdn.example/logo.png", html);
    }

    [Fact]
    public void BlocksRemoteCssBackgrounds()
    {
        var (html, _) = _s.Sanitize("<div style=\"background-image:url(https://t.example/a.png)\">x</div><table background=\"https://t.example/b.png\"><tr><td>y</td></tr></table>", false);
        Assert.DoesNotContain("t.example", html);
    }

    [Fact]
    public void ReplacesCidImagesWithInlineData()
    {
        var inline = new Dictionary<string, string> { ["logo@x"] = "data:image/png;base64,AAAA" };
        var (html, _) = _s.Sanitize("<img src=\"cid:logo@x\"><img src=\"cid:missing\">", false, inline);
        Assert.Contains("data:image/png;base64,AAAA", html);
        Assert.DoesNotContain("cid:", html);
    }

    [Fact]
    public void RejectsNonImageDataUris()
    {
        var (html, _) = _s.Sanitize("<img src=\"data:text/html;base64,PHNjcmlwdD4=\"><a href=\"data:text/html,x\">l</a>", false);
        Assert.DoesNotContain("data:text/html", html);
    }

    [Fact]
    public void LinksGetNoopenerAndNoTarget()
    {
        var (html, _) = _s.Sanitize("<a href=\"https://example.com\" target=\"_blank\">site</a>", false);
        Assert.Contains("rel=\"noopener noreferrer\"", html);
        Assert.DoesNotContain("target=", html);
    }

    [Fact]
    public void AddsRestrictiveContentSecurityPolicy()
    {
        var (html, _) = _s.Sanitize("<p>x</p>", false);
        Assert.Contains("Content-Security-Policy", html);
        Assert.Contains("script-src 'none'", html);
        Assert.Contains("default-src 'none'", html);
    }

    [Fact]
    public void HtmlToText_KeepsStructure()
    {
        var text = _s.HtmlToText("<p>Olá <b>mundo</b></p><p>Linha 2<br>Linha 3</p><script>x()</script>");
        Assert.Contains("Olá mundo", text);
        Assert.Contains("Linha 2\nLinha 3", text);
        Assert.DoesNotContain("x()", text);
    }
}

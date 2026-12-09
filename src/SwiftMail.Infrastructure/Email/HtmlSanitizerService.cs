using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.Infrastructure.Email;

/// <summary>
/// Treats incoming HTML as untrusted: strips scripts, event handlers, forms, frames, objects and any active content;
/// blocks remote resources (tracking pixels, remote CSS) unless explicitly allowed; and adds a restrictive CSP.
/// </summary>
public sealed partial class HtmlSanitizerService : IHtmlSanitizerService
{
    private static readonly string[] ForbiddenTags =
    {
        "script", "iframe", "frame", "frameset", "object", "embed", "applet", "form", "input", "button", "select", "textarea",
        "option", "base", "link", "meta", "svg", "math", "audio", "video", "source", "track", "canvas", "template", "noscript",
    };

    private static readonly string[] AllowedDataImageTypes = { "image/png", "image/jpeg", "image/jpg", "image/gif", "image/webp", "image/bmp" };

    public (string Html, bool BlockedRemoteContent) Sanitize(string html, bool allowRemoteContent, IReadOnlyDictionary<string, string>? inlineImages = null)
    {
        var blocked = false;
        var sanitizer = new HtmlSanitizer();
        foreach (var tag in ForbiddenTags) sanitizer.AllowedTags.Remove(tag);
        sanitizer.AllowedTags.Add("style");
        sanitizer.AllowedTags.Add("center");
        sanitizer.AllowedTags.Add("font");
        sanitizer.AllowedAttributes.Add("bgcolor");
        sanitizer.AllowedAttributes.Add("color");
        sanitizer.AllowedAttributes.Add("face");
        sanitizer.AllowedAttributes.Add("background");
        sanitizer.AllowedAttributes.Remove("srcset");
        sanitizer.UriAttributes.Add("background");
        sanitizer.AllowedAtRules.Add(AngleSharp.Css.Dom.CssRuleType.Media);
        sanitizer.AllowDataAttributes = false;
        sanitizer.AllowedSchemes.Clear();
        foreach (var scheme in new[] { "http", "https", "mailto", "cid", "data" }) sanitizer.AllowedSchemes.Add(scheme);
        sanitizer.KeepChildNodes = true;

        sanitizer.FilterUrl += (_, e) =>
        {
            var url = (e.SanitizedUrl ?? e.OriginalUrl ?? "").Trim();
            var tagName = e.Tag?.LocalName ?? "";
            var isLink = tagName is "a" or "area";

            if (url.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
            {
                var cid = url[4..].Trim('<', '>');
                e.SanitizedUrl = inlineImages is not null && inlineImages.TryGetValue(cid, out var dataUri) ? dataUri : null;
                return;
            }

            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var ok = !isLink && AllowedDataImageTypes.Any(t => url.StartsWith("data:" + t + ";", StringComparison.OrdinalIgnoreCase)
                                                                 || url.StartsWith("data:" + t + ",", StringComparison.OrdinalIgnoreCase));
                e.SanitizedUrl = ok ? url : null;
                return;
            }

            if (url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                e.SanitizedUrl = isLink ? url : null;
                return;
            }

            var isRemote = url.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
                           || url.StartsWith("//", StringComparison.Ordinal);
            if (isLink)
            {
                // Hyperlinks are kept; the viewer opens them in the system browser only after the user activates them.
                e.SanitizedUrl = isRemote && !url.StartsWith("//") ? url : null;
                return;
            }

            if (isRemote && !allowRemoteContent)
            {
                blocked = true;
                e.SanitizedUrl = null;
                return;
            }

            if (isRemote && url.StartsWith("//")) e.SanitizedUrl = "https:" + url;
        };

        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is IElement { LocalName: "a" } anchor && anchor.HasAttribute("href"))
            {
                anchor.SetAttribute("rel", "noopener noreferrer");
                anchor.RemoveAttribute("target");
            }
        };

        var output = sanitizer.SanitizeDocument(html);
        return (InjectPolicy(output, allowRemoteContent), blocked);
    }

    internal static string InjectPolicy(string documentHtml, bool allowRemoteContent)
    {
        var img = allowRemoteContent ? "data: https: http:" : "data:";
        var style = allowRemoteContent ? "'unsafe-inline' https:" : "'unsafe-inline'";
        var font = allowRemoteContent ? "data: https:" : "data:";
        var meta = $"<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src {img}; style-src {style}; font-src {font}; script-src 'none'; object-src 'none'; frame-src 'none'; form-action 'none'; base-uri 'none'\">"
                   + "<meta charset=\"utf-8\"><meta name=\"referrer\" content=\"no-referrer\">";
        var idx = documentHtml.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return documentHtml.Insert(idx + "<head>".Length, meta);
        return "<!DOCTYPE html><html><head>" + meta + "</head><body>" + documentHtml + "</body></html>";
    }

    public string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var parser = new HtmlParser();
        var doc = parser.ParseDocument(html);
        var sb = new StringBuilder();
        if (doc.Body is not null) AppendText(doc.Body, sb);
        var text = sb.ToString();
        text = MultipleBlankLines().Replace(text, "\n\n");
        return string.Join('\n', text.Split('\n').Select(l => l.TrimEnd())).Trim();
    }

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "tr", "table", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "blockquote", "pre", "section", "article", "header", "footer", "hr",
    };

    private static void AppendText(INode node, StringBuilder sb)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    var t = WebUtility.HtmlDecode(text.Data);
                    t = Whitespace().Replace(t, " ");
                    if (sb.Length > 0 && sb[^1] == '\n') t = t.TrimStart();
                    sb.Append(t);
                    break;
                case IElement el:
                    var name = el.LocalName;
                    if (name is "script" or "style" or "head" or "title") continue;
                    if (name == "br") { sb.Append('\n'); continue; }
                    if (name == "li") sb.Append("\n• ");
                    if (BlockTags.Contains(name) && sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                    if (name is "td" or "th" && sb.Length > 0 && sb[^1] is not '\n' and not ' ') sb.Append('\t');
                    AppendText(el, sb);
                    if (name == "a" && el.GetAttribute("href") is { } href && href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        && !el.TextContent.Contains(href, StringComparison.OrdinalIgnoreCase))
                        sb.Append(" <").Append(href).Append('>');
                    if (name == "img" && el.GetAttribute("alt") is { Length: > 0 } alt) sb.Append('[').Append(alt).Append(']');
                    if (BlockTags.Contains(name) && sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                    break;
            }
        }
    }

    [GeneratedRegex(@"[ \t\r\f\v\u00A0]+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\n\s*\n(\s*\n)+")]
    private static partial Regex MultipleBlankLines();
}

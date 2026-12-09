using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using AngleSharp.Html.Parser;
using AngleSharp.Dom;

namespace SwiftMail.App.Helpers;

/// <summary>
/// Converts between a WPF FlowDocument (the HTML compose editor) and a small, safe HTML subset:
/// paragraphs, line breaks, bold, italic, underline, lists, block quotes and links.
/// </summary>
public static class FlowDocumentHtml
{
    public static string ToHtml(FlowDocument doc)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body style=\"font-family:Segoe UI,Arial,sans-serif;font-size:11pt\">");
        foreach (var block in doc.Blocks) WriteBlock(sb, block);
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static void WriteBlock(StringBuilder sb, Block block)
    {
        switch (block)
        {
            case Paragraph p:
                sb.Append("<p style=\"margin:0 0 8px 0\">");
                foreach (var inline in p.Inlines) WriteInline(sb, inline);
                if (p.Inlines.Count == 0) sb.Append("<br>");
                sb.Append("</p>");
                break;
            case List list:
                var tag = list.MarkerStyle is TextMarkerStyle.Decimal or TextMarkerStyle.LowerLatin or TextMarkerStyle.UpperLatin
                    or TextMarkerStyle.LowerRoman or TextMarkerStyle.UpperRoman ? "ol" : "ul";
                sb.Append('<').Append(tag).Append('>');
                foreach (var item in list.ListItems)
                {
                    sb.Append("<li>");
                    foreach (var b in item.Blocks)
                    {
                        if (b is Paragraph ip) foreach (var inline in ip.Inlines) WriteInline(sb, inline);
                        else WriteBlock(sb, b);
                    }
                    sb.Append("</li>");
                }
                sb.Append("</").Append(tag).Append('>');
                break;
            case Section s:
                var quote = s.Tag as string == "blockquote";
                sb.Append(quote ? "<blockquote style=\"margin:0 0 0 8px;padding-left:8px;border-left:2px solid #999\">" : "<div>");
                foreach (var b in s.Blocks) WriteBlock(sb, b);
                sb.Append(quote ? "</blockquote>" : "</div>");
                break;
            default:
                sb.Append("<p>").Append(Encode(new TextRange(block.ContentStart, block.ContentEnd).Text)).Append("</p>");
                break;
        }
    }

    private static void WriteInline(StringBuilder sb, Inline inline)
    {
        // Bold/Italic/Underline elements carry their style as metadata defaults; other formatting is emitted only when set locally: nested elements inherit from their parent tag in HTML too.
        var open = new List<string>();
        if (inline is Bold || (inline.ReadLocalValue(TextElement.FontWeightProperty) is FontWeight fw && fw >= FontWeights.SemiBold)) open.Add("b");
        if (inline is Italic || (inline.ReadLocalValue(TextElement.FontStyleProperty) is FontStyle fs && fs == FontStyles.Italic)) open.Add("i");
        if (inline is Underline || (inline is not Hyperlink && inline.ReadLocalValue(Inline.TextDecorationsProperty) is TextDecorationCollection td
            && td.Any(d => d.Location == TextDecorationLocation.Underline))) open.Add("u");
        foreach (var t in open) sb.Append('<').Append(t).Append('>');
        switch (inline)
        {
            case Run r: sb.Append(Encode(r.Text)); break;
            case LineBreak: sb.Append("<br>"); break;
            case Hyperlink h:
                var uri = h.NavigateUri;
                var safe = uri is not null && uri.IsAbsoluteUri && uri.Scheme is "http" or "https" or "mailto";
                if (safe) sb.Append("<a href=\"").Append(Escape(uri!.AbsoluteUri)).Append("\">");
                foreach (var child in h.Inlines) WriteInline(sb, child);
                if (safe) sb.Append("</a>");
                break;
            case Span s: foreach (var child in s.Inlines) WriteInline(sb, child); break;
            case InlineUIContainer: break;
        }
        for (var i = open.Count - 1; i >= 0; i--) sb.Append("</").Append(open[i]).Append('>');
    }

    /// <summary>Escapes only the HTML-significant characters; the document is UTF-8, so accented text stays readable.</summary>
    private static string Encode(string text) => Escape(text).Replace("\r\n", "<br>").Replace("\n", "<br>");

    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            sb.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\u00A0' => "&nbsp;",
                _ => c.ToString(),
            });
        }
        return sb.ToString();
    }

    public static FlowDocument FromPlainText(string text)
    {
        var doc = new FlowDocument();
        foreach (var para in text.Replace("\r\n", "\n").Split("\n\n"))
        {
            var p = new Paragraph();
            var lines = para.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) p.Inlines.Add(new LineBreak());
                p.Inlines.Add(new Run(lines[i]));
            }
            doc.Blocks.Add(p);
        }
        return doc;
    }

    /// <summary>Builds an editable document from (already sanitized or self-produced) HTML. Unknown elements keep only their text.</summary>
    public static FlowDocument FromHtml(string html)
    {
        var parser = new HtmlParser();
        var dom = parser.ParseDocument(html);
        var doc = new FlowDocument();
        var body = dom.Body;
        if (body is null) return doc;
        AddBlocks(doc.Blocks, body.ChildNodes);
        if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph());
        return doc;
    }

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
        { "P", "DIV", "UL", "OL", "BLOCKQUOTE", "H1", "H2", "H3", "H4", "H5", "H6", "TABLE", "PRE", "HR" };

    private static void AddBlocks(BlockCollection blocks, INodeList nodes)
    {
        Paragraph? pending = null;
        foreach (var node in nodes)
        {
            if (node is IElement el && BlockTags.Contains(el.TagName))
            {
                pending = null;
                switch (el.TagName)
                {
                    case "UL":
                    case "OL":
                        var list = new List { MarkerStyle = el.TagName == "OL" ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc };
                        foreach (var li in el.Children.Where(c => c.TagName == "LI"))
                        {
                            var p = new Paragraph();
                            AddInlines(p.Inlines, li.ChildNodes);
                            list.ListItems.Add(new ListItem(p));
                        }
                        blocks.Add(list);
                        break;
                    case "BLOCKQUOTE":
                        var section = new Section { Tag = "blockquote", BorderBrush = Brushes.Gray, BorderThickness = new Thickness(2, 0, 0, 0), Padding = new Thickness(8, 0, 0, 0) };
                        AddBlocks(section.Blocks, el.ChildNodes);
                        blocks.Add(section);
                        break;
                    case "DIV":
                        if (el.Children.Any(c => BlockTags.Contains(c.TagName))) AddBlocks(blocks, el.ChildNodes);
                        else { var p = new Paragraph(); AddInlines(p.Inlines, el.ChildNodes); blocks.Add(p); }
                        break;
                    case "HR":
                        blocks.Add(new Paragraph(new Run("────────────")));
                        break;
                    default:
                        var para = new Paragraph();
                        if (el.TagName.StartsWith('H')) para.FontWeight = FontWeights.Bold;
                        if (el.TagName == "TABLE" || el.TagName == "PRE") para.Inlines.Add(new Run(el.TextContent));
                        else AddInlines(para.Inlines, el.ChildNodes);
                        blocks.Add(para);
                        break;
                }
                continue;
            }
            if (node is IText t && string.IsNullOrWhiteSpace(t.Data) && pending is null) continue;
            if (pending is null) { pending = new Paragraph(); blocks.Add(pending); }
            AddInline(pending.Inlines, node);
        }
    }

    private static void AddInlines(InlineCollection inlines, INodeList nodes)
    {
        foreach (var node in nodes) AddInline(inlines, node);
    }

    private static void AddInline(InlineCollection inlines, INode node)
    {
        switch (node)
        {
            case IText text:
                var data = System.Text.RegularExpressions.Regex.Replace(text.Data, @"\s+", " ");
                if (data.Length > 0) inlines.Add(new Run(data));
                break;
            case IElement el:
                switch (el.TagName)
                {
                    case "BR": inlines.Add(new LineBreak()); break;
                    case "B": case "STRONG": var b = new Bold(); AddInlines(b.Inlines, el.ChildNodes); inlines.Add(b); break;
                    case "I": case "EM": var i = new Italic(); AddInlines(i.Inlines, el.ChildNodes); inlines.Add(i); break;
                    case "U": var u = new Underline(); AddInlines(u.Inlines, el.ChildNodes); inlines.Add(u); break;
                    case "A":
                        var h = new Hyperlink();
                        if (Uri.TryCreate(el.GetAttribute("href"), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto") h.NavigateUri = uri;
                        AddInlines(h.Inlines, el.ChildNodes);
                        inlines.Add(h);
                        break;
                    case "IMG":
                        var alt = el.GetAttribute("alt");
                        if (!string.IsNullOrWhiteSpace(alt)) inlines.Add(new Run($"[{alt}]"));
                        break;
                    case "SCRIPT": case "STYLE": case "HEAD": case "TITLE": break;
                    default:
                        if (BlockTags.Contains(el.TagName)) { inlines.Add(new LineBreak()); AddInlines(inlines, el.ChildNodes); inlines.Add(new LineBreak()); }
                        else AddInlines(inlines, el.ChildNodes);
                        break;
                }
                break;
        }
    }
}

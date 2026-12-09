using System.Globalization;
using System.Net;
using System.Text;
using MimeKit;
using SwiftMail.Core.Entities;

namespace SwiftMail.Infrastructure.Email;

/// <summary>Pure helpers for reply / reply-all / forward.</summary>
public static class ComposeHelpers
{
    private static readonly string[] ReplyPrefixes = { "re:", "res:", "aw:", "sv:", "r:" };
    private static readonly string[] ForwardPrefixes = { "fwd:", "fw:", "enc:", "tr:", "wg:" };

    public static string ReplySubject(string? subject)
    {
        subject = (subject ?? "").Trim();
        return ReplyPrefixes.Any(p => subject.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ? subject : "Re: " + subject;
    }

    public static string ForwardSubject(string? subject)
    {
        subject = (subject ?? "").Trim();
        return ForwardPrefixes.Any(p => subject.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ? subject : "Fwd: " + subject;
    }

    /// <summary>Computes To/Cc for a reply. Own addresses are never included in reply-all.</summary>
    public static (string To, string Cc) ReplyRecipients(Message original, IEnumerable<string> ownAddresses, bool replyAll)
    {
        var own = new HashSet<string>(ownAddresses.Select(a => a.Trim()), StringComparer.OrdinalIgnoreCase);
        var replyTo = AddressHelper.ParseStored(original.ReplyTo);
        var to = new List<MailboxAddress>();
        if (replyTo.Count > 0) to.AddRange(replyTo);
        else if (!string.IsNullOrWhiteSpace(original.FromAddress)) to.Add(new MailboxAddress(original.FromName, original.FromAddress));

        // Replying to a message we sent ourselves: answer its original recipients instead.
        if (to.All(m => own.Contains(m.Address)))
        {
            var originalTo = AddressHelper.ParseStored(original.To).Where(m => !own.Contains(m.Address)).ToList();
            if (originalTo.Count > 0) to = originalTo;
        }

        var cc = new List<MailboxAddress>();
        if (replyAll)
        {
            foreach (var mb in AddressHelper.ParseStored(original.To).Concat(AddressHelper.ParseStored(original.Cc)))
            {
                if (own.Contains(mb.Address)) continue;
                if (to.Any(t => t.Address.Equals(mb.Address, StringComparison.OrdinalIgnoreCase))) continue;
                if (cc.Any(t => t.Address.Equals(mb.Address, StringComparison.OrdinalIgnoreCase))) continue;
                cc.Add(mb);
            }
        }
        return (AddressHelper.Format(to), AddressHelper.Format(cc));
    }

    public static string BuildReferences(Message original)
    {
        var refs = (original.References ?? "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        var id = NormalizeMessageId(original.MessageIdHeader);
        if (id is not null && !refs.Contains(id)) refs.Add(id);
        // RFC 5322 allows trimming; keep the first and the most recent ones to bound header length.
        if (refs.Count > 20) refs = refs.Take(1).Concat(refs.Skip(refs.Count - 19)).ToList();
        return string.Join(' ', refs);
    }

    public static string? NormalizeMessageId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        id = id.Trim();
        return id.StartsWith('<') ? id : $"<{id}>";
    }

    public static string QuoteForReplyText(Message original, string? originalText)
    {
        var date = original.Date.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.GetCultureInfo("pt-BR"));
        var sb = new StringBuilder();
        sb.Append("\n\nEm ").Append(date).Append(", ").Append(SenderLabel(original)).Append(" escreveu:\n");
        foreach (var line in (originalText ?? "").Replace("\r\n", "\n").Split('\n'))
            sb.Append(line.StartsWith('>') ? ">" : "> ").Append(line).Append('\n');
        return sb.ToString();
    }

    public static string QuoteForReplyHtml(Message original, string? safeOriginalHtmlBody, string? originalText)
    {
        var date = original.Date.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.GetCultureInfo("pt-BR"));
        var inner = safeOriginalHtmlBody ?? "<pre>" + WebUtility.HtmlEncode(originalText ?? "") + "</pre>";
        return $"<p><br></p><p>Em {WebUtility.HtmlEncode(date)}, {WebUtility.HtmlEncode(SenderLabel(original))} escreveu:</p>"
               + $"<blockquote style=\"margin:0 0 0 .8ex;border-left:2px solid #ccc;padding-left:1ex\">{inner}</blockquote>";
    }

    public static string ForwardHeaderText(Message original)
    {
        var sb = new StringBuilder();
        sb.Append("\n\n---------- Mensagem encaminhada ----------\n");
        sb.Append("De: ").Append(SenderLabel(original)).Append('\n');
        sb.Append("Data: ").Append(original.Date.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.GetCultureInfo("pt-BR"))).Append('\n');
        sb.Append("Assunto: ").Append(original.Subject).Append('\n');
        if (!string.IsNullOrWhiteSpace(original.To)) sb.Append("Para: ").Append(original.To).Append('\n');
        if (!string.IsNullOrWhiteSpace(original.Cc)) sb.Append("Cc: ").Append(original.Cc).Append('\n');
        sb.Append('\n');
        return sb.ToString();
    }

    private static string SenderLabel(Message m)
        => string.IsNullOrWhiteSpace(m.FromName) ? m.FromAddress : $"{m.FromName} <{m.FromAddress}>";

    public static string MakePreview(string? text, int max = 200)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, max + 10));
        var lastSpace = false;
        foreach (var ch in text)
        {
            if (sb.Length >= max) break;
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (!lastSpace && sb.Length > 0) sb.Append(' ');
                lastSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }
        }
        return sb.ToString().Trim();
    }
}

using MimeKit;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Email;

public static class AddressHelper
{
    /// <summary>Parses a user-entered list ("a@b.com; Name &lt;c@d.com&gt;, ...") into mailboxes.</summary>
    public static IReadOnlyList<MailboxAddress> ParseList(string? input, string fieldName)
    {
        var result = new List<MailboxAddress>();
        if (string.IsNullOrWhiteSpace(input)) return result;
        var normalized = input.Replace(';', ',').Replace('\n', ',').Replace('\r', ',');
        if (!InternetAddressList.TryParse(ParserOptions.Default, normalized, out var list))
        {
            // Fall back to parsing each entry so we can tell the user which one is wrong.
            foreach (var part in normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!MailboxAddress.TryParse(part, out var single) || !IsValidAddress(single.Address))
                    throw new MailException(MailErrorKind.InvalidInput, $"Endereço inválido no campo {fieldName}: \"{part}\"");
                result.Add(single);
            }
            return result;
        }
        foreach (var mb in list.Mailboxes)
        {
            if (!IsValidAddress(mb.Address))
                throw new MailException(MailErrorKind.InvalidInput, $"Endereço inválido no campo {fieldName}: \"{mb.Address}\"");
            if (!result.Any(r => r.Address.Equals(mb.Address, StringComparison.OrdinalIgnoreCase))) result.Add(mb);
        }
        return result;
    }

    public static bool IsValidAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        var at = address.LastIndexOf('@');
        if (at <= 0 || at == address.Length - 1) return false;
        var domain = address[(at + 1)..];
        if (domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains("..")) return false;
        if (!domain.Contains('.') && !domain.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return false;
        return !address.Any(char.IsWhiteSpace);
    }

    public static string Format(IEnumerable<InternetAddress>? addresses)
        => addresses is null ? "" : string.Join(", ", addresses.OfType<MailboxAddress>().Select(Format));

    public static string Format(MailboxAddress mb) => string.IsNullOrWhiteSpace(mb.Name) ? mb.Address : $"{mb.Name} <{mb.Address}>";

    public static string DomainOf(string email)
    {
        var at = email.LastIndexOf('@');
        return at < 0 ? "" : email[(at + 1)..].Trim().ToLowerInvariant();
    }

    public static string LocalPartOf(string email)
    {
        var at = email.LastIndexOf('@');
        return at < 0 ? email : email[..at];
    }

    /// <summary>Lenient parse used for display/reply computations of stored address lists.</summary>
    public static List<MailboxAddress> ParseStored(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return new();
        return InternetAddressList.TryParse(stored, out var list) ? list.Mailboxes.ToList() : new();
    }
}

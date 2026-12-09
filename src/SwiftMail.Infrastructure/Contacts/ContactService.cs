using System.Text;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;

namespace SwiftMail.Infrastructure.Contacts;

/// <summary>Local address book (SQLite, works offline). Import/export as CSV or vCard 3.0.</summary>
public sealed class ContactService(IContactRepository contacts, IMessageRepository messages) : IContactService
{
    public Task<IReadOnlyList<Contact>> GetAllAsync(CancellationToken ct = default) => contacts.GetAllAsync(ct);

    public Task<IReadOnlyList<Contact>> SearchAsync(string query, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(query) ? contacts.GetAllAsync(ct) : contacts.SearchAsync(query, 500, ct);

    public async Task<Contact> SaveAsync(Contact contact, CancellationToken ct = default)
    {
        contact.Email = contact.Email.Trim();
        contact.Name = contact.Name.Trim();
        if (!AddressHelper.IsValidAddress(contact.Email)) throw new MailException(MailErrorKind.InvalidInput, "Informe um endereço de e-mail válido.");
        var existing = await contacts.GetByEmailAsync(contact.Email, ct);
        if (existing is not null && existing.Id != contact.Id)
            throw new MailException(MailErrorKind.InvalidInput, $"Já existe um contato com o endereço {contact.Email}.");
        if (contact.Id == 0) await contacts.InsertAsync(contact, ct);
        else await contacts.UpdateAsync(contact, ct);
        return contact;
    }

    public Task DeleteAsync(long id, CancellationToken ct = default) => contacts.DeleteAsync(id, ct);

    public async Task<IReadOnlyList<Contact>> SuggestAsync(string prefix, int limit, CancellationToken ct = default)
    {
        prefix = prefix.Trim();
        if (prefix.Length == 0) return Array.Empty<Contact>();
        var result = (await contacts.SearchAsync(prefix, limit, ct)).ToList();
        if (result.Count < limit)
        {
            foreach (var (name, address, _) in await messages.GetFrequentCorrespondentsAsync(prefix, limit, ct))
            {
                if (result.Count >= limit) break;
                if (result.Any(r => r.Email.Equals(address, StringComparison.OrdinalIgnoreCase))) continue;
                result.Add(new Contact { Name = name, Email = address });
            }
        }
        return result;
    }

    public async Task<Contact> AddFromAddressAsync(string name, string email, CancellationToken ct = default)
    {
        var existing = await contacts.GetByEmailAsync(email, ct);
        if (existing is not null)
        {
            if (string.IsNullOrWhiteSpace(existing.Name) && !string.IsNullOrWhiteSpace(name))
            {
                existing.Name = name.Trim();
                await contacts.UpdateAsync(existing, ct);
            }
            return existing;
        }
        return await SaveAsync(new Contact { Name = name, Email = email }, ct);
    }

    public async Task<int> ImportAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new MailException(MailErrorKind.InvalidInput, "Arquivo não encontrado.");
        var info = new FileInfo(path);
        if (info.Length > 20 * 1024 * 1024) throw new MailException(MailErrorKind.InvalidInput, "Arquivo de contatos muito grande (limite de 20 MB).");
        var text = await File.ReadAllTextAsync(path, ct);
        var parsed = Path.GetExtension(path).Equals(".vcf", StringComparison.OrdinalIgnoreCase) || text.TrimStart().StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase)
            ? ParseVCards(text)
            : ParseCsv(text);
        var imported = 0;
        foreach (var c in parsed)
        {
            ct.ThrowIfCancellationRequested();
            if (!AddressHelper.IsValidAddress(c.Email)) continue;
            var existing = await contacts.GetByEmailAsync(c.Email, ct);
            if (existing is null)
            {
                await contacts.InsertAsync(c, ct);
                imported++;
            }
            else
            {
                existing.Name = string.IsNullOrWhiteSpace(c.Name) ? existing.Name : c.Name;
                existing.Company = c.Company ?? existing.Company;
                existing.Phone = c.Phone ?? existing.Phone;
                existing.Notes = c.Notes ?? existing.Notes;
                await contacts.UpdateAsync(existing, ct);
                imported++;
            }
        }
        return imported;
    }

    public async Task ExportAsync(string path, CancellationToken ct = default)
    {
        var all = await contacts.GetAllAsync(ct);
        var content = Path.GetExtension(path).Equals(".vcf", StringComparison.OrdinalIgnoreCase) ? ToVCards(all) : ToCsv(all);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(true), ct);
    }

    // ---- CSV (RFC 4180) ----

    internal static string ToCsv(IEnumerable<Contact> list)
    {
        var sb = new StringBuilder("Nome,Email,Empresa,Telefone,Observacoes\r\n");
        foreach (var c in list)
            sb.Append(string.Join(',', new[] { c.Name, c.Email, c.Company, c.Phone, c.Notes }.Select(CsvEscape))).Append("\r\n");
        return sb.ToString();
    }

    private static string CsvEscape(string? v)
    {
        v ??= "";
        // Neutralise spreadsheet formula injection.
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@') v = "'" + v;
        return v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    internal static List<Contact> ParseCsv(string text)
    {
        var rows = ReadCsvRows(text).ToList();
        if (rows.Count == 0) return new();
        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        int Col(params string[] names) => header.FindIndex(h => names.Contains(h));
        var iName = Col("nome", "name", "display name", "full name");
        var iEmail = Col("email", "e-mail", "e-mail address", "email address", "primary email", "e-mail 1 - value");
        var iCompany = Col("empresa", "company", "organization", "organization 1 - name");
        var iPhone = Col("telefone", "phone", "mobile phone", "phone 1 - value");
        var iNotes = Col("observacoes", "observações", "notes");
        var start = 1;
        if (iEmail < 0)
        {
            // No header: assume "name,email" or "email".
            start = 0;
            iEmail = rows[0].Count > 1 ? 1 : 0;
            iName = rows[0].Count > 1 ? 0 : -1;
        }
        string? Get(List<string> row, int i) => i >= 0 && i < row.Count && !string.IsNullOrWhiteSpace(row[i]) ? row[i].Trim() : null;
        return rows.Skip(start).Select(r => new Contact
        {
            Name = Get(r, iName) ?? "",
            Email = Get(r, iEmail) ?? "",
            Company = Get(r, iCompany),
            Phone = Get(r, iPhone),
            Notes = Get(r, iNotes),
        }).Where(c => c.Email.Length > 0).ToList();
    }

    private static IEnumerable<List<string>> ReadCsvRows(string text)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var delimiter = text.Split('\n').FirstOrDefault() is { } first && first.Count(c => c == ';') > first.Count(c => c == ',') ? ';' : ',';
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (ch == '"') inQuotes = false;
                else field.Append(ch);
            }
            else if (ch == '"') inQuotes = true;
            else if (ch == delimiter) { row.Add(field.ToString()); field.Clear(); }
            else if (ch == '\n')
            {
                row.Add(field.ToString().TrimEnd('\r'));
                field.Clear();
                if (row.Any(f => f.Length > 0)) yield return row;
                row = new List<string>();
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString().TrimEnd('\r'));
            if (row.Any(f => f.Length > 0)) yield return row;
        }
    }

    // ---- vCard 3.0 ----

    internal static string ToVCards(IEnumerable<Contact> list)
    {
        var sb = new StringBuilder();
        foreach (var c in list)
        {
            sb.Append("BEGIN:VCARD\r\nVERSION:3.0\r\n");
            sb.Append("FN:").Append(VEscape(string.IsNullOrWhiteSpace(c.Name) ? c.Email : c.Name)).Append("\r\n");
            sb.Append("EMAIL;TYPE=INTERNET:").Append(VEscape(c.Email)).Append("\r\n");
            if (!string.IsNullOrWhiteSpace(c.Company)) sb.Append("ORG:").Append(VEscape(c.Company)).Append("\r\n");
            if (!string.IsNullOrWhiteSpace(c.Phone)) sb.Append("TEL:").Append(VEscape(c.Phone)).Append("\r\n");
            if (!string.IsNullOrWhiteSpace(c.Notes)) sb.Append("NOTE:").Append(VEscape(c.Notes)).Append("\r\n");
            sb.Append("END:VCARD\r\n");
        }
        return sb.ToString();
    }

    private static string VEscape(string v) => v.Replace("\\", "\\\\").Replace(",", "\\,").Replace(";", "\\;").Replace("\r\n", "\\n").Replace("\n", "\\n");

    private static string VUnescape(string v) => v.Replace("\\n", "\n").Replace("\\N", "\n").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");

    internal static List<Contact> ParseVCards(string text)
    {
        // Unfold continuation lines (RFC 6350 §3.2).
        var unfolded = text.Replace("\r\n ", "").Replace("\r\n\t", "").Replace("\n ", "").Replace("\n\t", "");
        var result = new List<Contact>();
        Contact? current = null;
        foreach (var raw in unfolded.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Equals("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase)) { current = new Contact(); continue; }
            if (line.Equals("END:VCARD", StringComparison.OrdinalIgnoreCase))
            {
                if (current is not null && current.Email.Length > 0) result.Add(current);
                current = null;
                continue;
            }
            if (current is null) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Split(';')[0].ToUpperInvariant();
            if (key.Contains('.')) key = key[(key.LastIndexOf('.') + 1)..];
            var value = VUnescape(line[(colon + 1)..]).Trim();
            switch (key)
            {
                case "FN": current.Name = value; break;
                case "N" when string.IsNullOrWhiteSpace(current.Name):
                    var n = value.Split(';');
                    current.Name = string.Join(' ', new[] { n.ElementAtOrDefault(1), n.ElementAtOrDefault(0) }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    break;
                case "EMAIL" when current.Email.Length == 0: current.Email = value; break;
                case "ORG": current.Company = value.Split(';')[0]; break;
                case "TEL" when current.Phone is null: current.Phone = value; break;
                case "NOTE": current.Notes = value; break;
            }
        }
        return result;
    }
}

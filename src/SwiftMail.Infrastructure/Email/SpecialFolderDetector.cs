using SwiftMail.Core.Enums;

namespace SwiftMail.Infrastructure.Email;

/// <summary>
/// Name-based fallback for servers without SPECIAL-USE (RFC 6154). Only applied when no folder of the account
/// already carries the corresponding attribute.
/// </summary>
public static class SpecialFolderDetector
{
    private static readonly (SpecialFolder Role, string[] Names)[] Known =
    {
        (SpecialFolder.Sent, new[] { "sent", "sent items", "sent messages", "sent mail", "enviados", "itens enviados", "mensagens enviadas", "enviadas", "gesendet", "envoyés", "elementos enviados" }),
        (SpecialFolder.Drafts, new[] { "drafts", "draft", "rascunhos", "rascunho", "entwürfe", "brouillons", "borradores" }),
        (SpecialFolder.Archive, new[] { "archive", "archives", "arquivo", "arquivos", "arquivados", "arquivadas", "archiv", "archivo" }),
        (SpecialFolder.Junk, new[] { "junk", "spam", "junk e-mail", "junk email", "lixo eletrônico", "lixo eletronico", "bulk mail", "correo no deseado" }),
        (SpecialFolder.Trash, new[] { "trash", "deleted items", "deleted messages", "bin", "lixeira", "itens excluídos", "itens excluidos", "papierkorb", "corbeille", "papelera" }),
    };

    public static SpecialFolder FromName(string fullName, string name)
    {
        if (fullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) return SpecialFolder.Inbox;
        var n = name.Trim().ToLowerInvariant();
        foreach (var (role, names) in Known)
            if (names.Contains(n)) return role;
        return SpecialFolder.None;
    }

    /// <summary>
    /// Given (fullName, name, attributeRole) tuples, returns the final role per folder: attributes win,
    /// names are used only for roles that no folder declares; at most one folder per fallback role.
    /// </summary>
    public static IReadOnlyDictionary<string, SpecialFolder> Resolve(IEnumerable<(string FullName, string Name, SpecialFolder AttributeRole)> folders)
    {
        var list = folders.ToList();
        var result = new Dictionary<string, SpecialFolder>(StringComparer.Ordinal);
        var declared = list.Where(f => f.AttributeRole != SpecialFolder.None).Select(f => f.AttributeRole).ToHashSet();
        foreach (var f in list) result[f.FullName] = f.AttributeRole;
        var assigned = new HashSet<SpecialFolder>(declared);
        // Prefer top-level folders for name matching.
        foreach (var f in list.OrderBy(f => f.FullName.Count(c => c is '/' or '.')))
        {
            if (result[f.FullName] != SpecialFolder.None) continue;
            var role = FromName(f.FullName, f.Name);
            if (role == SpecialFolder.None || assigned.Contains(role)) continue;
            result[f.FullName] = role;
            assigned.Add(role);
        }
        return result;
    }
}

using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Email;

/// <summary>Validation of outgoing attachment paths and safe handling of incoming attachment names.</summary>
public static class AttachmentPolicy
{
    public const long MaxAttachmentBytes = 25L * 1024 * 1024;
    public const long MaxTotalBytes = 35L * 1024 * 1024;

    private static readonly HashSet<string> DangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".scr", ".pif", ".msi", ".msp", ".mst", ".js", ".jse", ".vbs", ".vbe", ".wsf", ".wsh", ".ps1", ".psm1",
        ".hta", ".cpl", ".jar", ".lnk", ".reg", ".dll", ".sys", ".inf", ".application", ".gadget", ".msc", ".scf", ".url", ".iso", ".img", ".vhd", ".vhdx",
        ".appx", ".msix", ".appinstaller", ".chm", ".xll", ".docm", ".xlsm", ".pptm",
    };

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Returns a list of user-facing problems; empty means all files can be attached.</summary>
    public static IReadOnlyList<string> Validate(IEnumerable<string> paths)
    {
        var errors = new List<string>();
        long total = 0;
        foreach (var path in paths)
        {
            var problem = ValidateSingle(path, out var size);
            if (problem is not null) errors.Add(problem);
            else total += size;
        }
        if (total > MaxTotalBytes)
            errors.Add($"O tamanho total dos anexos ({FormatSize(total)}) excede o limite de {FormatSize(MaxTotalBytes)}.");
        return errors;
    }

    public static string? ValidateSingle(string path, out long size)
    {
        size = 0;
        if (string.IsNullOrWhiteSpace(path)) return "Caminho de anexo vazio.";
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.Contains('\0')) return $"Caminho inválido: {path}";
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return $"Caminhos de dispositivo não são permitidos: {path}";
        if (!Path.IsPathFullyQualified(path)) return $"O caminho do anexo precisa ser absoluto: {path}";
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name)) return $"Caminho não aponta para um arquivo: {path}";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return Directory.Exists(path) ? $"Pastas não podem ser anexadas: {name}" : $"Arquivo não encontrado: {name}";
            size = info.Length;
            if (size > MaxAttachmentBytes) return $"O arquivo {name} ({FormatSize(size)}) excede o limite de {FormatSize(MaxAttachmentBytes)} por anexo.";
            using var _ = info.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (UnauthorizedAccessException) { return $"Sem permissão para ler o arquivo {name}."; }
        catch (IOException ex) { return $"Não foi possível ler o arquivo {name}: {ex.Message}"; }
        return null;
    }

    /// <summary>Turns an untrusted attachment name into a safe file name (no paths, reserved names or invalid characters).</summary>
    public static string SafeFileName(string? name, string fallback = "anexo")
    {
        name ??= "";
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '<', '>', ':', '"', '|', '?', '*' }).ToHashSet();
        var chars = name.Where(c => !char.IsControl(c)).Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        name = new string(chars).Trim().TrimEnd('.', ' ');
        while (name.StartsWith('.')) name = name[1..];
        if (string.IsNullOrWhiteSpace(name)) name = fallback;
        var stem = Path.GetFileNameWithoutExtension(name);
        if (ReservedNames.Contains(stem)) name = "_" + name;
        if (name.Length > 150)
        {
            var ext = Path.GetExtension(name);
            if (ext.Length > 20) ext = "";
            name = name[..(150 - ext.Length)] + ext;
        }
        return name;
    }

    public static bool IsPotentiallyDangerous(string fileName) => DangerousExtensions.Contains(Path.GetExtension(fileName.Trim().TrimEnd('.', ' ')));

    /// <summary>Ensures <paramref name="candidate"/> resolves inside <paramref name="root"/> (prevents path traversal).</summary>
    public static bool IsInsideDirectory(string root, string candidate)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(candidate);
        return full.StartsWith(fullRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    public static void ThrowIfInvalid(IEnumerable<string> paths)
    {
        var errors = Validate(paths);
        if (errors.Count > 0) throw new MailException(MailErrorKind.InvalidInput, string.Join(Environment.NewLine, errors));
    }
}

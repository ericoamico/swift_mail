using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Updates;

public sealed class UpdateOptions
{
    public string Owner { get; init; } = "ericoamico";
    public string Repository { get; init; } = "swift_mail";
    public string AssetName { get; init; } = "SwiftMail.exe";
    public Version? CurrentVersionOverride { get; init; }
}

/// <summary>
/// Checks GitHub Releases for a newer SwiftMail.exe, downloads it over HTTPS and verifies its SHA-256 against the
/// checksum published with the release before it can be installed.
/// </summary>
public sealed class GitHubUpdateService : IUpdateService
{
    private readonly HttpClient _http;
    private readonly AppPaths _paths;
    private readonly UpdateOptions _options;
    private readonly ILogger<GitHubUpdateService> _log;

    public GitHubUpdateService(HttpClient http, AppPaths paths, UpdateOptions options, ILogger<GitHubUpdateService> log)
    {
        _http = http;
        _paths = paths;
        _options = options;
        _log = log;
        CurrentVersion = options.CurrentVersionOverride ?? ReadAssemblyVersion();
    }

    public Version CurrentVersion { get; }

    private static Version ReadAssemblyVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(GitHubUpdateService).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return TryParseVersion(info, out var v) ? v : asm.GetName().Version ?? new Version(0, 0, 0);
    }

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim().TrimStart('v', 'V');
        var plus = t.IndexOfAny(new[] { '+', '-' });
        if (plus >= 0) t = t[..plus];
        if (!Version.TryParse(t, out var parsed)) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0));
        return true;
    }

    public async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        var url = $"https://api.github.com/repos/{_options.Owner}/{_options.Repository}/releases/latest";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("SwiftMail-Updater");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // no release yet
        if (!response.IsSuccessStatusCode)
            throw new MailException(MailErrorKind.Network, $"Não foi possível verificar atualizações (HTTP {(int)response.StatusCode}).");
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var info = ParseRelease(json, _options.AssetName);
        if (info is null) return null;
        _log.LogInformation("Latest release {Latest}; running {Current}", info.Version, CurrentVersion);
        return info.Version > CurrentVersion ? info : null;
    }

    public static UpdateInfo? ParseRelease(string json, string assetName)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.GetBoolean()) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!TryParseVersion(tag, out var version)) return null;
        string? download = null, checksum = null;
        long size = 0;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            var u = asset.GetProperty("browser_download_url").GetString();
            if (string.Equals(name, assetName, StringComparison.OrdinalIgnoreCase))
            {
                download = u;
                size = asset.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
            }
            else if (string.Equals(name, assetName + ".sha256", StringComparison.OrdinalIgnoreCase)) checksum = u;
        }
        if (download is null || !download.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        return new UpdateInfo
        {
            Version = version,
            Tag = tag,
            DownloadUrl = download,
            ChecksumUrl = checksum,
            Size = size,
            ReleaseNotes = root.TryGetProperty("body", out var b) ? b.GetString() : null,
            HtmlUrl = root.TryGetProperty("html_url", out var h) ? h.GetString() : null,
        };
    }

    public async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (update.ChecksumUrl is null)
            throw new MailException(MailErrorKind.InvalidInput, "A versão publicada não possui soma de verificação SHA-256; a atualização automática foi cancelada.");
        Directory.CreateDirectory(_paths.UpdatesDirectory);
        var expected = await ReadChecksumAsync(update.ChecksumUrl, ct).ConfigureAwait(false);
        var final = Path.Combine(_paths.UpdatesDirectory, $"SwiftMail-{update.Version}.exe");
        var temp = final + ".download";
        try
        {
            using (var response = await _http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? update.Size;
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = File.Create(temp);
                var buffer = new byte[81920];
                long read = 0;
                int n;
                while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    read += n;
                    if (total > 0) progress?.Report(Math.Min(1.0, (double)read / total));
                }
            }
            var actual = await ComputeSha256Async(temp, ct).ConfigureAwait(false);
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new MailException(MailErrorKind.InvalidInput, "O arquivo baixado não confere com a soma de verificação publicada. A atualização foi descartada.");
            File.Move(temp, final, overwrite: true);
            return final;
        }
        catch (HttpRequestException ex)
        {
            throw new MailException(MailErrorKind.Network, "Falha ao baixar a atualização.", ex);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    private async Task<string> ReadChecksumAsync(string url, CancellationToken ct)
    {
        var text = await _http.GetStringAsync(url, ct).ConfigureAwait(false);
        return ParseChecksum(text) ?? throw new MailException(MailErrorKind.InvalidInput, "Soma de verificação inválida na versão publicada.");
    }

    public static string? ParseChecksum(string text)
    {
        var token = text.Trim().Split(new[] { ' ', '\t', '\r', '\n', '*' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return token is { Length: 64 } && token.All(Uri.IsHexDigit) ? token.ToLowerInvariant() : null;
    }

    public static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

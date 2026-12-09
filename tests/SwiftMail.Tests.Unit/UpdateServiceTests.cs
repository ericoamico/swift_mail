using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure;
using SwiftMail.Infrastructure.Updates;

namespace SwiftMail.Tests.Unit;

public class UpdateServiceTests
{
    private const string ReleaseJson = """
    {
      "tag_name": "v1.2.30", "draft": false, "prerelease": false, "body": "Notas", "html_url": "https://github.com/o/r/releases/tag/v1.2.30",
      "assets": [
        { "name": "SwiftMail.exe", "browser_download_url": "https://github.com/o/r/releases/download/v1.2.30/SwiftMail.exe", "size": 5 },
        { "name": "SwiftMail.exe.sha256", "browser_download_url": "https://github.com/o/r/releases/download/v1.2.30/SwiftMail.exe.sha256", "size": 64 }
      ]
    }
    """;

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.0.45+abc123", "1.0.45")]
    [InlineData("2.0", "2.0.0")]
    [InlineData("1.3.0-beta", "1.3.0")]
    public void TryParseVersion(string text, string expected)
    {
        Assert.True(GitHubUpdateService.TryParseVersion(text, out var v));
        Assert.Equal(Version.Parse(expected), v);
    }

    [Fact]
    public void TryParseVersion_RejectsGarbage() => Assert.False(GitHubUpdateService.TryParseVersion("latest", out _));

    [Fact]
    public void ParseRelease_FindsExeAndChecksum()
    {
        var info = GitHubUpdateService.ParseRelease(ReleaseJson, "SwiftMail.exe")!;
        Assert.Equal(new Version(1, 2, 30), info.Version);
        Assert.EndsWith("/SwiftMail.exe", info.DownloadUrl);
        Assert.EndsWith(".sha256", info.ChecksumUrl);
    }

    [Fact]
    public void ParseRelease_IgnoresPrereleasesAndNonHttps()
    {
        Assert.Null(GitHubUpdateService.ParseRelease(ReleaseJson.Replace("\"prerelease\": false", "\"prerelease\": true"), "SwiftMail.exe"));
        Assert.Null(GitHubUpdateService.ParseRelease(ReleaseJson.Replace("https://github.com/o/r/releases/download/v1.2.30/SwiftMail.exe\"", "http://evil/SwiftMail.exe\""), "SwiftMail.exe"));
    }

    [Theory]
    [InlineData("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  SwiftMail.exe", true)]
    [InlineData("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855 *SwiftMail.exe\n", true)]
    [InlineData("not-a-hash", false)]
    public void ParseChecksum(string text, bool valid) => Assert.Equal(valid, GitHubUpdateService.ParseChecksum(text) is not null);

    private static (GitHubUpdateService Service, string Dir) Create(byte[] payload, string checksum, Version current)
    {
        var handler = new FakeHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/releases/latest")) return FakeHttpHandler.Json(HttpStatusCode.OK, ReleaseJson);
            if (url.EndsWith(".sha256")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(checksum + "  SwiftMail.exe\n") };
            if (url.EndsWith(".exe")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var dir = Path.Combine(Path.GetTempPath(), "swiftmail-upd-" + Guid.NewGuid().ToString("N"));
        var service = new GitHubUpdateService(new HttpClient(handler), new AppPaths(dir), new UpdateOptions { Owner = "o", Repository = "r", CurrentVersionOverride = current },
            NullLogger<GitHubUpdateService>.Instance);
        return (service, dir);
    }

    [Fact]
    public async Task Check_ReportsOnlyNewerVersions()
    {
        var (older, _) = Create(new byte[1], new string('0', 64), new Version(1, 2, 29));
        Assert.NotNull(await older.CheckForUpdateAsync());
        var (same, _) = Create(new byte[1], new string('0', 64), new Version(1, 2, 30));
        Assert.Null(await same.CheckForUpdateAsync());
    }

    [Fact]
    public async Task Download_VerifiesSha256()
    {
        var payload = "conteudo do executavel"u8.ToArray();
        var good = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var (service, dir) = Create(payload, good, new Version(1, 0, 0));
        var info = (await service.CheckForUpdateAsync())!;
        var path = await service.DownloadAsync(info, null);
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Download_RejectsChecksumMismatch_AndLeavesNoFile()
    {
        var (service, dir) = Create("adulterado"u8.ToArray(), new string('a', 64), new Version(1, 0, 0));
        var info = (await service.CheckForUpdateAsync())!;
        var ex = await Assert.ThrowsAsync<MailException>(() => service.DownloadAsync(info, null));
        Assert.Equal(MailErrorKind.InvalidInput, ex.Kind);
        Assert.Empty(Directory.Exists(Path.Combine(dir, "updates")) ? Directory.GetFiles(Path.Combine(dir, "updates")) : Array.Empty<string>());
    }
}

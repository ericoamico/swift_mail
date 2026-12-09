using SwiftMail.Infrastructure.Email;

namespace SwiftMail.Tests.Unit;

public class AttachmentPolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "swiftmail-att-" + Guid.NewGuid().ToString("N"));

    public AttachmentPolicyTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Theory]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..\\..\\Windows\\system32\\evil.dll", "evil.dll")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("a<b>c:d|e?.pdf", "a_b_c_d_e_.pdf")]
    [InlineData("", "anexo")]
    [InlineData("   ...", "anexo")]
    [InlineData(".hidden", "hidden")]
    public void SafeFileName_RemovesPathsAndInvalidCharacters(string input, string expected) =>
        Assert.Equal(expected, AttachmentPolicy.SafeFileName(input));

    [Fact]
    public void SafeFileName_LimitsLength()
    {
        var name = AttachmentPolicy.SafeFileName(new string('a', 400) + ".pdf");
        Assert.True(name.Length <= 150);
        Assert.EndsWith(".pdf", name);
    }

    [Theory]
    [InlineData("fatura.exe", true)]
    [InlineData("fatura.pdf.exe", true)]
    [InlineData("script.JS", true)]
    [InlineData("doc.exe.", true)]
    [InlineData("relatorio.pdf", false)]
    [InlineData("foto.jpg", false)]
    public void IsPotentiallyDangerous(string name, bool expected) => Assert.Equal(expected, AttachmentPolicy.IsPotentiallyDangerous(name));

    [Fact]
    public void IsInsideDirectory_BlocksTraversal()
    {
        Assert.True(AttachmentPolicy.IsInsideDirectory(_dir, Path.Combine(_dir, "a", "b.txt")));
        Assert.False(AttachmentPolicy.IsInsideDirectory(_dir, Path.Combine(_dir, "..", "outro.txt")));
        Assert.False(AttachmentPolicy.IsInsideDirectory(_dir, _dir + "-irmao" + Path.DirectorySeparatorChar + "x"));
    }

    [Fact]
    public void Validate_AcceptsReadableFile_RejectsMissingRelativeAndDirectories()
    {
        var file = Path.Combine(_dir, "ok.txt");
        File.WriteAllText(file, "conteúdo");
        Assert.Empty(AttachmentPolicy.Validate(new[] { file }));
        Assert.Single(AttachmentPolicy.Validate(new[] { Path.Combine(_dir, "nao-existe.txt") }));
        Assert.Single(AttachmentPolicy.Validate(new[] { "relativo.txt" }));
        Assert.Single(AttachmentPolicy.Validate(new[] { _dir }));
    }

    [Fact]
    public void Validate_RejectsOversizedFile()
    {
        var big = Path.Combine(_dir, "big.bin");
        using (var fs = File.Create(big)) fs.SetLength(AttachmentPolicy.MaxAttachmentBytes + 1);
        var errors = AttachmentPolicy.Validate(new[] { big });
        Assert.Contains(errors, e => e.Contains("excede", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_RejectsTotalAboveLimit()
    {
        var files = Enumerable.Range(0, 2).Select(i =>
        {
            var p = Path.Combine(_dir, $"f{i}.bin");
            using var fs = File.Create(p);
            fs.SetLength(20L * 1024 * 1024);
            return p;
        }).ToList();
        var errors = AttachmentPolicy.Validate(files);
        Assert.Contains(errors, e => e.Contains("total", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(500, "500 B")]
    [InlineData(2048, "2 KB")]
    [InlineData(5 * 1024 * 1024, "5 MB")]
    public void FormatSize(long bytes, string expected) =>
        Assert.Equal(expected, AttachmentPolicy.FormatSize(bytes).Replace(',', '.'));
}

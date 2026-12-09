using SwiftMail.Core.Entities;
using SwiftMail.Infrastructure.Contacts;

namespace SwiftMail.Tests.Unit;

public class ContactFormatTests
{
    private static readonly Contact[] Sample =
    {
        new() { Name = "Silva, Ana", Email = "ana@example.com", Company = "ACME \"SA\"", Phone = "+55 11 99999-0000", Notes = "linha1\nlinha2" },
        new() { Name = "Bob", Email = "bob@example.net" },
    };

    [Fact]
    public void Csv_RoundTrip()
    {
        var csv = ContactService.ToCsv(Sample);
        var parsed = ContactService.ParseCsv(csv);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("Silva, Ana", parsed[0].Name);
        Assert.Equal("ACME \"SA\"", parsed[0].Company);
        Assert.Equal("linha1\nlinha2", parsed[0].Notes);
        Assert.Equal("bob@example.net", parsed[1].Email);
    }

    [Fact]
    public void Csv_NeutralisesFormulaInjection()
    {
        var csv = ContactService.ToCsv(new[] { new Contact { Name = "=HYPERLINK(\"http://x\")", Email = "a@example.com" } });
        Assert.Contains("'=HYPERLINK", csv);
    }

    [Fact]
    public void Csv_ParsesSemicolonDelimitedAndOutlookHeaders()
    {
        var parsed = ContactService.ParseCsv("Name;E-mail Address;Company\r\nAna;ana@example.com;ACME\r\n");
        var c = Assert.Single(parsed);
        Assert.Equal("Ana", c.Name);
        Assert.Equal("ana@example.com", c.Email);
        Assert.Equal("ACME", c.Company);
    }

    [Fact]
    public void Csv_WithoutHeader_AssumesNameEmail()
    {
        var parsed = ContactService.ParseCsv("Ana,ana@example.com\nBob,bob@example.net\n");
        Assert.Equal(2, parsed.Count);
        Assert.Equal("Ana", parsed[0].Name);
    }

    [Fact]
    public void VCard_RoundTrip()
    {
        var vcf = ContactService.ToVCards(Sample);
        var parsed = ContactService.ParseVCards(vcf);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("Silva, Ana", parsed[0].Name);
        Assert.Equal("linha1\nlinha2", parsed[0].Notes);
        Assert.Equal("+55 11 99999-0000", parsed[0].Phone);
    }

    [Fact]
    public void VCard_ParsesFoldedLinesAndNField()
    {
        var vcf = "BEGIN:VCARD\r\nVERSION:3.0\r\nN:Souza;Carla;;;\r\nEMAIL;TYPE=WORK:carla@exa\r\n mple.com\r\nitem1.TEL:123\r\nEND:VCARD\r\n";
        var c = Assert.Single(ContactService.ParseVCards(vcf));
        Assert.Equal("Carla Souza", c.Name);
        Assert.Equal("carla@example.com", c.Email);
        Assert.Equal("123", c.Phone);
    }
}

using SwiftMail.Core.Enums;
using SwiftMail.Infrastructure.Email;

namespace SwiftMail.Tests.Unit;

public class SpecialFolderDetectorTests
{
    [Theory]
    [InlineData("INBOX", "INBOX", SpecialFolder.Inbox)]
    [InlineData("Itens Enviados", "Itens Enviados", SpecialFolder.Sent)]
    [InlineData("INBOX.Drafts", "Drafts", SpecialFolder.Drafts)]
    [InlineData("Lixeira", "Lixeira", SpecialFolder.Trash)]
    [InlineData("Spam", "Spam", SpecialFolder.Junk)]
    [InlineData("Projetos", "Projetos", SpecialFolder.None)]
    public void FromName_RecognisesCommonNames(string full, string name, SpecialFolder expected) =>
        Assert.Equal(expected, SpecialFolderDetector.FromName(full, name));

    [Fact]
    public void Resolve_AttributesWinOverNames()
    {
        var result = SpecialFolderDetector.Resolve(new[]
        {
            ("INBOX", "INBOX", SpecialFolder.Inbox),
            ("Sent", "Sent", SpecialFolder.None),             // name only
            ("[Gmail]/Sent Mail", "Sent Mail", SpecialFolder.Sent), // declared via SPECIAL-USE
            ("Trash", "Trash", SpecialFolder.None),
        });
        Assert.Equal(SpecialFolder.Sent, result["[Gmail]/Sent Mail"]);
        Assert.Equal(SpecialFolder.None, result["Sent"]);
        Assert.Equal(SpecialFolder.Trash, result["Trash"]);
    }

    [Fact]
    public void Resolve_AssignsFallbackRoleOnlyOnce_PreferringTopLevel()
    {
        var result = SpecialFolderDetector.Resolve(new[]
        {
            ("Archive/Trash", "Trash", SpecialFolder.None),
            ("Trash", "Trash", SpecialFolder.None),
        });
        Assert.Equal(SpecialFolder.Trash, result["Trash"]);
        Assert.Equal(SpecialFolder.None, result["Archive/Trash"]);
    }
}

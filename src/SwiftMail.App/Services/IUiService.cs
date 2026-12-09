using SwiftMail.Core.Entities;

namespace SwiftMail.App.Services;

/// <summary>Window/dialog operations requested by view models (keeps view models free of WPF window types).</summary>
public interface IUiService
{
    void ShowCompose(Draft draft);
    Task<bool> ShowAccountEditorAsync(Account? account);
    void ShowAccounts();
    void ShowSettings();
    Folder? PickFolder(IReadOnlyList<Folder> folders, string title);
    bool Confirm(string message, string title = "SwiftMail");
    bool? AskYesNoCancel(string message, string title = "SwiftMail");
    void ShowError(string message, string title = "SwiftMail");
    void ShowInfo(string message, string title = "SwiftMail");
    string? SaveFile(string suggestedName, string filter);
    IReadOnlyList<string> OpenFiles(string filter, bool multiple);
    void OpenWithShell(string path);
    Contact? EditContact(Contact contact);
    IReadOnlyList<Contact> PickContacts();
    void ShowAbout();
}

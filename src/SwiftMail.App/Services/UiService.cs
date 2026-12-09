using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using SwiftMail.App.ViewModels;
using SwiftMail.App.Views;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Interfaces;
using SwiftMail.Infrastructure;
using SwiftMail.Infrastructure.Email;

namespace SwiftMail.App.Services;

public sealed class UiService(IServiceProvider services) : IUiService
{
    private static Window? ActiveWindow =>
        Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;

    private static Window? Owner => ActiveWindow is { IsVisible: true } w ? w : null;

    public async void ShowCompose(Draft draft)
    {
        try
        {
            var accounts = await services.GetRequiredService<IAccountService>().GetAccountsAsync();
            if (accounts.Count == 0)
            {
                ShowInfo("Adicione uma conta de e-mail antes de escrever mensagens.");
                return;
            }
            var vm = new ComposeViewModel(draft, accounts, services.GetRequiredService<IComposeService>(), services.GetRequiredService<IContactService>(),
                this, services.GetRequiredService<Announcer>());
            var window = new ComposeWindow(vm);
            window.Show();
            window.Activate();
        }
        catch (Exception ex) when (ex is Core.Models.MailException or IOException)
        {
            ShowError(ex.Message);
        }
    }

    public Task<bool> ShowAccountEditorAsync(Account? account)
    {
        var vm = new AccountEditorViewModel(account, services.GetRequiredService<IAccountService>(), services.GetRequiredService<IDiscoveryService>(),
            services.GetRequiredService<IOAuthService>(), services.GetRequiredService<Announcer>());
        var window = new AccountEditorWindow(vm) { Owner = Owner };
        return Task.FromResult(window.ShowDialog() == true);
    }

    public void ShowAccounts()
    {
        var window = new AccountsWindow(services.GetRequiredService<IAccountService>(), services.GetRequiredService<ISyncService>(), this,
            services.GetRequiredService<Announcer>()) { Owner = Owner };
        window.ShowDialog();
    }

    public void ShowSettings()
    {
        var window = new SettingsWindow(services.GetRequiredService<SettingsViewModel>()) { Owner = Owner };
        if (window.ShowDialog() == true) services.GetRequiredService<Announcer>().Announce("Configurações salvas.");
    }

    public Folder? PickFolder(IReadOnlyList<Folder> folders, string title) => FolderPickerDialog.Pick(Owner, folders, title);

    public bool Confirm(string message, string title = "SwiftMail") =>
        MessageBoxFor(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    public bool? AskYesNoCancel(string message, string title = "SwiftMail") =>
        MessageBoxFor(message, title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };

    public void ShowError(string message, string title = "SwiftMail") => MessageBoxFor(message, title, MessageBoxButton.OK, MessageBoxImage.Error, MessageBoxResult.OK);

    public void ShowInfo(string message, string title = "SwiftMail") => MessageBoxFor(message, title, MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.OK);

    private static MessageBoxResult MessageBoxFor(string message, string title, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult def)
    {
        var owner = Owner;
        return owner is null ? MessageBox.Show(message, title, buttons, image, def) : MessageBox.Show(owner, message, title, buttons, image, def);
    }

    public string? SaveFile(string suggestedName, string filter)
    {
        var dialog = new SaveFileDialog { FileName = AttachmentPolicy.SafeFileName(suggestedName), Filter = filter, OverwritePrompt = true, AddExtension = true };
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public IReadOnlyList<string> OpenFiles(string filter, bool multiple)
    {
        var dialog = new OpenFileDialog { Filter = filter, Multiselect = multiple, CheckFileExists = true };
        return dialog.ShowDialog(Owner) == true ? dialog.FileNames : Array.Empty<string>();
    }

    public void OpenWithShell(string path)
    {
        if (!File.Exists(path)) { ShowError("O arquivo não foi encontrado."); return; }
        if (AttachmentPolicy.IsPotentiallyDangerous(path) &&
            !Confirm($"O arquivo \"{Path.GetFileName(path)}\" pode executar programas no seu computador. Abra apenas se confiar no remetente.\n\nAbrir mesmo assim?", "Arquivo potencialmente perigoso"))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ShowError("Nenhum programa está associado a este tipo de arquivo. Use Salvar como.");
        }
    }

    public Contact? EditContact(Contact contact) => ContactEditDialog.Edit(Owner, contact);

    public IReadOnlyList<Contact> PickContacts() => ContactPickerDialog.Pick(Owner, services.GetRequiredService<IContactService>());

    public void ShowAbout() => AboutDialog.Show(Owner, App.VersionText, services.GetRequiredService<AppPaths>().DataDirectory);
}

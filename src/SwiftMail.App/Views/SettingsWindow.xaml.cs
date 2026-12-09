using System.Windows;
using SwiftMail.App.ViewModels;

namespace SwiftMail.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _vm;

    public SettingsWindow(SettingsViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        GoogleSecretBox.Password = vm.GoogleClientSecret;
        Loaded += (_, _) => PaneBox.Focus();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        _vm.GoogleClientSecret = GoogleSecretBox.Password;
        ShortcutGrid.CommitEdit();
        if (await _vm.SaveAsync()) DialogResult = true;
        else ((App)Application.Current).Announcer.Announce(_vm.Error, true);
    }
}

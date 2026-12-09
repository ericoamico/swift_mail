using System.Windows.Input;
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

    private async void RemoveCertificate_Click(object sender, RoutedEventArgs e) => await RemoveSelectedCertificateAsync();

    private async void CertList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete) return;
        e.Handled = true;
        await RemoveSelectedCertificateAsync();
    }

    private async Task RemoveSelectedCertificateAsync()
    {
        if (CertList.SelectedItem is not TrustedCertificateRow row)
        {
            MessageBox.Show(this, "Selecione um certificado na lista.", "Certificados");
            return;
        }
        if (MessageBox.Show(this, $"Deixar de confiar no certificado de {row.Certificate.Host}:{row.Certificate.Port}? A próxima conexão a esse servidor voltará a exigir um certificado válido ou nova confirmação.",
                "Certificados", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await _vm.RemoveTrustedCertificateAsync(row);
        ((App)Application.Current).Announcer.Announce("Confiança no certificado removida.");
        CertList.Focus();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        _vm.GoogleClientSecret = GoogleSecretBox.Password;
        ShortcutGrid.CommitEdit();
        if (await _vm.SaveAsync()) DialogResult = true;
        else ((App)Application.Current).Announcer.Announce(_vm.Error, true);
    }
}

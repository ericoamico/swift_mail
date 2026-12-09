using System.Windows;
using System.Windows.Controls;
using SwiftMail.App.ViewModels;

namespace SwiftMail.App.Views;

public partial class AccountEditorWindow : Window
{
    private readonly AccountEditorViewModel _vm;

    public AccountEditorWindow(AccountEditorViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.ConfirmCertificate = AskTrustCertificate;
        vm.CloseRequested += (_, ok) => { DialogResult = ok; };
        vm.StepChanged += (_, _) => OnStepChanged();
        Loaded += (_, _) => OnStepChanged();
    }

    private void OnStepChanged()
    {
        SaveButton.Visibility = _vm.IsEmailStep ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.IsDefault = !_vm.IsEmailStep;
        Dispatcher.BeginInvoke(() =>
        {
            Control target = _vm.Step switch
            {
                AccountEditorStep.Email => EmailBox,
                AccountEditorStep.Authenticate => SummaryBox,
                _ => string.IsNullOrWhiteSpace(_vm.ImapHost) ? ImapHostBox : EmailBox2,
            };
            target.Focus();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private bool AskTrustCertificate(SwiftMail.Core.Models.CertificateDetails d)
    {
        var local = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
        var text =
            $"O certificado de segurança do servidor {d.Host}, porta {d.Port} ({d.Protocol}), não pôde ser validado:\n\n" +
            string.Join("\n", d.Problems.Select(p => "• " + p)) + "\n\n" +
            $"Emitido para: {d.Subject}\nEmitido por: {d.Issuer}\n" +
            $"Válido de {d.NotBefore.ToLocalTime().ToString("d", local)} até {d.NotAfter.ToLocalTime().ToString("d", local)}\n" +
            $"Impressão digital SHA-256:\n{d.FormattedFingerprint}\n\n" +
            "Só confie se você sabe que este é o certificado do seu servidor (por exemplo, um certificado interno da empresa). " +
            "A conexão continuará criptografada. O SwiftMail aceitará somente este certificado exato neste servidor e " +
            "perguntará de novo se ele mudar. Você pode remover a confiança em Configurações > Privacidade.\n\n" +
            "Confiar neste certificado?";
        return MessageBox.Show(this, text, "Certificado não confiável", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private void OpenAppPasswordPage_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AccountEditorViewModel { AppPasswordUrl: { } url }) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            ((App)Application.Current).Announcer.Announce("Página aberta no navegador. Crie a senha de app e cole-a no campo Senha.");
            PasswordBox1.Focus();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"Não foi possível abrir o navegador. Acesse manualmente:\n{url}", "SwiftMail");
        }
    }

    private void Password_Changed(object sender, RoutedEventArgs e)
    {
        var box = (PasswordBox)sender;
        _vm.Password = box.Password;
        // Keep both password boxes in step (wizard step and full settings show the same value).
        var other = box == PasswordBox1 ? PasswordBox2 : PasswordBox1;
        if (other.Password != box.Password) other.Password = box.Password;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsBusy && _vm.CancelCommand.CanExecute(null)) _vm.CancelCommand.Execute(null);
        DialogResult = false;
    }
}

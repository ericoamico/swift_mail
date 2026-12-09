using System.Windows;
using System.Windows.Input;
using SwiftMail.App.Services;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;

namespace SwiftMail.App.Views;

public sealed class AccountRow(Account account, AccountStatus status)
{
    public Account Account { get; } = account;
    public string Name => Account.DisplayName;
    public string Email => Account.EmailAddress;
    public string DefaultText => Account.IsDefault ? "Sim" : "";
    public string StatusText => !Account.IsEnabled ? "Desativada" : StateText(status) + (status.LastSync is { } t ? $" (última sincronização {t.ToLocalTime():dd/MM HH:mm})" : "");
    public string AccessibleName => $"{Name}, {Email}{(Account.IsDefault ? ", conta padrão" : "")}, {StatusText}";

    public static string StateText(AccountStatus s) => s.State switch
    {
        AccountConnectionState.Online => "Conectada",
        AccountConnectionState.Connecting => "Conectando",
        AccountConnectionState.Syncing => "Sincronizando",
        AccountConnectionState.Offline => "Sem conexão",
        AccountConnectionState.AuthenticationRequired => "Erro de autenticação — reautorize ou atualize a senha",
        AccountConnectionState.Error => "Erro: " + s.Message,
        _ => string.IsNullOrEmpty(s.Message) ? "Aguardando" : s.Message,
    };
}

public partial class AccountsWindow : Window
{
    private readonly IAccountService _accounts;
    private readonly ISyncService _sync;
    private readonly IUiService _ui;
    private readonly Announcer _announcer;

    public AccountsWindow(IAccountService accounts, ISyncService sync, IUiService ui, Announcer announcer)
    {
        InitializeComponent();
        _accounts = accounts;
        _sync = sync;
        _ui = ui;
        _announcer = announcer;
        Loaded += async (_, _) => { await ReloadAsync(); AccountList.Focus(); };
        _sync.AccountStatusChanged += OnStatusChanged;
        Closed += (_, _) => _sync.AccountStatusChanged -= OnStatusChanged;
    }

    private void OnStatusChanged(object? sender, AccountStatus e) => Dispatcher.BeginInvoke(async () => await ReloadAsync());

    private AccountRow? Selected => AccountList.SelectedItem as AccountRow;

    private async Task ReloadAsync()
    {
        var selectedId = Selected?.Account.Id;
        var list = await _accounts.GetAccountsAsync();
        AccountList.ItemsSource = list.Select(a => new AccountRow(a, _sync.GetStatus(a.Id))).ToList();
        var rows = (List<AccountRow>)AccountList.ItemsSource;
        AccountList.SelectedItem = rows.FirstOrDefault(r => r.Account.Id == selectedId) ?? rows.FirstOrDefault();
        StatusText.Text = rows.Count == 0 ? "Nenhuma conta configurada. Clique em Adicionar." : $"{rows.Count} conta(s).";
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var has = Selected is not null;
        EditButton.IsEnabled = RemoveButton.IsEnabled = SyncButton.IsEnabled = has;
        DefaultButton.IsEnabled = has && !Selected!.Account.IsDefault;
    }

    private void AccountList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateButtons();

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (await _ui.ShowAccountEditorAsync(null)) await ReloadAsync();
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is null) return;
        var fresh = await _accounts.GetAccountAsync(Selected.Account.Id);
        if (fresh is not null && await _ui.ShowAccountEditorAsync(fresh)) await ReloadAsync();
    }

    private async void Default_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is null) return;
        await _accounts.SetDefaultAsync(Selected.Account.Id);
        _announcer.Announce($"{Selected.Account.EmailAddress} agora é a conta padrão.");
        await ReloadAsync();
    }

    private async void Sync_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is null) return;
        var account = Selected.Account;
        StatusText.Text = $"Sincronizando {account.EmailAddress}…";
        try
        {
            await _sync.SyncAccountAsync(account.Id);
            StatusText.Text = $"{account.EmailAddress} sincronizada.";
        }
        catch (Core.Models.MailException ex) { StatusText.Text = ex.Message; }
        _announcer.Announce(StatusText.Text);
    }

    private async void SyncAll_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Sincronizando todas as contas…";
        await _sync.SyncAllAsync();
        StatusText.Text = "Sincronização concluída.";
        _announcer.Announce(StatusText.Text);
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is null) return;
        var a = Selected.Account;
        if (!_ui.Confirm($"Remover a conta {a.EmailAddress}?\n\nAs mensagens em cache, rascunhos locais e credenciais desta conta serão apagados deste computador. Nada é apagado no servidor."))
            return;
        await _accounts.RemoveAccountAsync(a.Id);
        _announcer.Announce($"Conta {a.EmailAddress} removida.");
        await ReloadAsync();
    }

    private void AccountList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Edit_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Delete) { Remove_Click(sender, e); e.Handled = true; }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

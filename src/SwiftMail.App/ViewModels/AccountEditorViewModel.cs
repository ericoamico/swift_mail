using System.Collections.ObjectModel;
using System.Windows.Input;
using SwiftMail.App.Services;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;

namespace SwiftMail.App.ViewModels;

public enum AccountEditorStep { Email, Authenticate, Manual }

/// <summary>Add-account wizard (e-mail → discovery → sign-in) and account settings editor.</summary>
public sealed class AccountEditorViewModel : ViewModelBase
{
    private readonly IAccountService _accounts;
    private readonly IDiscoveryService _discovery;
    private readonly IOAuthService _oauth;
    private readonly Announcer _announcer;
    private CancellationTokenSource? _cts;
    private AccountEditorStep _step;
    private bool _isBusy;
    private string _status = "";
    private string _error = "";
    private TokenSet? _tokens;
    private DiscoveryResult? _discovered;

    public AccountEditorViewModel(Account? existing, IAccountService accounts, IDiscoveryService discovery, IOAuthService oauth, Announcer announcer)
    {
        _accounts = accounts;
        _discovery = discovery;
        _oauth = oauth;
        _announcer = announcer;
        IsNew = existing is null;
        Account = existing ?? new Account { SyncIntervalMinutes = 10 };
        foreach (var p in oauth.GetProviders()) OAuthProviders.Add(p);
        _step = IsNew ? AccountEditorStep.Email : AccountEditorStep.Manual;

        DiscoverCommand = new AsyncRelayCommand(DiscoverAsync, () => !IsBusy);
        ManualCommand = new RelayCommand(GoManual, () => !IsBusy);
        SignInCommand = new AsyncRelayCommand(SignInAsync, () => !IsBusy && UsesOAuth);
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => !IsBusy);
        TestCommand = new AsyncRelayCommand(TestAsync, () => !IsBusy);
        CancelCommand = new RelayCommand(() => { _cts?.Cancel(); }, () => IsBusy);
        BackCommand = new RelayCommand(() => Step = AccountEditorStep.Email, () => !IsBusy && IsNew && Step != AccountEditorStep.Email);
        ReauthorizeCommand = new AsyncRelayCommand(ReauthorizeAsync, () => !IsBusy && !IsNew && UsesOAuth);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => !IsBusy && !IsNew && UsesOAuth);
    }

    public bool IsNew { get; }
    public Account Account { get; }
    public ObservableCollection<OAuthProviderInfo> OAuthProviders { get; } = new();
    public string Title => IsNew ? "Adicionar conta" : $"Configurações da conta {Account}";

    public AccountEditorStep Step
    {
        get => _step;
        set
        {
            if (!Set(ref _step, value)) return;
            OnPropertyChanged(nameof(IsEmailStep));
            OnPropertyChanged(nameof(IsAuthStep));
            OnPropertyChanged(nameof(IsManualStep));
            StepChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsEmailStep => Step == AccountEditorStep.Email;
    public bool IsAuthStep => Step == AccountEditorStep.Authenticate;
    public bool IsManualStep => Step == AccountEditorStep.Manual;

    public event EventHandler? StepChanged;
    public event EventHandler<bool>? CloseRequested;

    public bool IsBusy { get => _isBusy; set => Set(ref _isBusy, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public string Error { get => _error; set { if (Set(ref _error, value) && !string.IsNullOrEmpty(value)) _announcer.Announce(value, true); } }

    /// <summary>Set by the view from the PasswordBox (never bound, never logged).</summary>
    public string Password { get; set; } = "";

    // ---- Editable fields ----
    public string EmailAddress { get => Account.EmailAddress; set { Account.EmailAddress = value; OnPropertyChanged(); } }
    public string DisplayName { get => Account.DisplayName; set { Account.DisplayName = value; OnPropertyChanged(); } }
    public string SenderName { get => Account.SenderName; set { Account.SenderName = value; OnPropertyChanged(); } }
    public string ImapHost { get => Account.ImapHost; set { Account.ImapHost = value; OnPropertyChanged(); } }
    public int ImapPort { get => Account.ImapPort; set { Account.ImapPort = value; OnPropertyChanged(); } }
    public int ImapSecurityIndex { get => (int)Account.ImapSecurity; set { Account.ImapSecurity = (ConnectionSecurity)value; OnPropertyChanged(); } }
    public string ImapUsername { get => Account.ImapUsername; set { Account.ImapUsername = value; OnPropertyChanged(); } }
    public string SmtpHost { get => Account.SmtpHost; set { Account.SmtpHost = value; OnPropertyChanged(); } }
    public int SmtpPort { get => Account.SmtpPort; set { Account.SmtpPort = value; OnPropertyChanged(); } }
    public int SmtpSecurityIndex { get => (int)Account.SmtpSecurity; set { Account.SmtpSecurity = (ConnectionSecurity)value; OnPropertyChanged(); } }
    public string SmtpUsername { get => Account.SmtpUsername; set { Account.SmtpUsername = value; OnPropertyChanged(); } }
    public bool SmtpRequiresAuth { get => Account.SmtpRequiresAuth; set { Account.SmtpRequiresAuth = value; OnPropertyChanged(); } }
    public int SyncIntervalMinutes { get => Account.SyncIntervalMinutes; set { Account.SyncIntervalMinutes = value; OnPropertyChanged(); } }
    public string Signature { get => Account.Signature; set { Account.Signature = value; OnPropertyChanged(); } }
    public bool IsEnabled { get => Account.IsEnabled; set { Account.IsEnabled = value; OnPropertyChanged(); } }
    public bool ServerSavesSentCopy { get => Account.ServerSavesSentCopy; set { Account.ServerSavesSentCopy = value; OnPropertyChanged(); } }

    public int AuthMethodIndex
    {
        get => (int)Account.AuthMethod;
        set
        {
            Account.AuthMethod = (AuthMethod)value;
            if (Account.AuthMethod == AuthMethod.OAuth2 && Account.OAuthProviderId is null) Account.OAuthProviderId = OAuthProviders.FirstOrDefault()?.Id;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UsesOAuth));
            OnPropertyChanged(nameof(UsesPassword));
            OnPropertyChanged(nameof(AppPasswordUrl));
            OnPropertyChanged(nameof(HasAppPasswordUrl));
            OnPropertyChanged(nameof(SelectedOAuthProvider));
            OnPropertyChanged(nameof(OAuthHelp));
        }
    }

    public bool UsesOAuth => Account.AuthMethod == AuthMethod.OAuth2;
    public bool UsesPassword => Account.AuthMethod == AuthMethod.Password;

    /// <summary>Where the user creates the app password this provider requires (only https pages from the built-in list).</summary>
    public string? AppPasswordUrl => UsesPassword && _discovered?.AppPasswordUrl is { } u
        && Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? u : null;

    public bool HasAppPasswordUrl => AppPasswordUrl is not null;

    public OAuthProviderInfo? SelectedOAuthProvider
    {
        get => OAuthProviders.FirstOrDefault(p => p.Id == Account.OAuthProviderId);
        set
        {
            Account.OAuthProviderId = value?.Id;
            _tokens = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OAuthHelp));
            OnPropertyChanged(nameof(OAuthStatus));
        }
    }

    public string OAuthHelp => SelectedOAuthProvider is { IsConfigured: false } p ? $"OAuth ainda não configurado para {p.DisplayName}. {p.ConfigurationHelp}" : "";
    public string OAuthStatus => _tokens is not null ? "Conta autorizada. Clique em Salvar para concluir." : "";

    public string DiscoverySummary => _discovered is null ? "" :
        $"Configuração encontrada ({SourceLabel(_discovered.Source)}){(string.IsNullOrEmpty(_discovered.ProviderName) ? "" : $" — {_discovered.ProviderName}")}:\n" +
        $"Recebimento (IMAP): {_discovered.Imap}\nEnvio (SMTP): {_discovered.Smtp}" +
        (string.IsNullOrEmpty(_discovered.Notes) ? "" : $"\n\n{_discovered.Notes}");

    public bool OfferOAuth => _discovered?.OAuthProviderId is not null;
    public bool OfferPassword => _discovered?.SupportsPassword != false;

    private static string SourceLabel(DiscoverySource s) => s switch
    {
        DiscoverySource.KnownProvider => "provedor conhecido",
        DiscoverySource.Autoconfig => "autoconfiguração do domínio",
        DiscoverySource.Ispdb => "base de dados de provedores",
        DiscoverySource.Autodiscover => "Autodiscover",
        DiscoverySource.DnsSrv => "registros DNS SRV",
        DiscoverySource.MxRecord => "registros MX",
        DiscoverySource.Probe => "teste de servidores",
        _ => "manual",
    };

    public ICommand DiscoverCommand { get; }
    public ICommand ManualCommand { get; }
    public ICommand SignInCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand TestCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand ReauthorizeCommand { get; }
    public ICommand DisconnectCommand { get; }

    private async Task DiscoverAsync()
    {
        Error = "";
        if (!Infrastructure.Email.AddressHelper.IsValidAddress(EmailAddress)) { Error = "Informe um endereço de e-mail válido."; return; }
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var progress = new Progress<string>(s => Status = s);
        try
        {
            _discovered = await _discovery.DiscoverAsync(EmailAddress.Trim(), progress, _cts.Token);
            if (_discovered is null)
            {
                Status = "";
                Error = "Não foi possível descobrir as configurações automaticamente. Informe os servidores manualmente.";
                PrefillManualDefaults();
                Step = AccountEditorStep.Manual;
                return;
            }
            Apply(_discovered);
            Status = "";
            OnPropertyChanged(nameof(DiscoverySummary));
            OnPropertyChanged(nameof(OfferOAuth));
            OnPropertyChanged(nameof(OfferPassword));
            OnPropertyChanged(nameof(AppPasswordUrl));
            OnPropertyChanged(nameof(HasAppPasswordUrl));
            Step = AccountEditorStep.Authenticate;
            _announcer.Announce(DiscoverySummary);
        }
        catch (OperationCanceledException)
        {
            Status = "Descoberta cancelada.";
        }
        catch (MailException ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void PrefillManualDefaults()
    {
        var domain = Infrastructure.Email.AddressHelper.DomainOf(EmailAddress);
        if (string.IsNullOrWhiteSpace(Account.ImapUsername)) ImapUsername = EmailAddress.Trim();
        if (string.IsNullOrWhiteSpace(Account.SmtpUsername)) SmtpUsername = EmailAddress.Trim();
        // Hosts are left empty on purpose: the server name is often different from the e-mail domain.
        _ = domain;
        RefreshAll();
    }

    private void Apply(DiscoveryResult r)
    {
        Account.ProviderId = r.ProviderId;
        Account.ImapHost = r.Imap.Host;
        Account.ImapPort = r.Imap.Port;
        Account.ImapSecurity = r.Imap.Security;
        Account.ImapUsername = string.IsNullOrWhiteSpace(r.Username) ? EmailAddress : r.Username;
        Account.SmtpHost = r.Smtp.Host;
        Account.SmtpPort = r.Smtp.Port;
        Account.SmtpSecurity = r.Smtp.Security;
        Account.SmtpUsername = Account.ImapUsername;
        Account.ServerSavesSentCopy = r.ServerSavesSentCopy;
        Account.OAuthProviderId = r.OAuthProviderId;
        var oauthReady = r.OAuthProviderId is not null && _oauth.IsConfigured(r.OAuthProviderId);
        Account.AuthMethod = r.OAuthProviderId is not null && (oauthReady || !r.SupportsPassword) ? AuthMethod.OAuth2 : AuthMethod.Password;
        if (string.IsNullOrWhiteSpace(Account.DisplayName)) Account.DisplayName = EmailAddress;
        RefreshAll();
    }

    private void RefreshAll()
    {
        foreach (var p in GetType().GetProperties()) OnPropertyChanged(p.Name);
    }

    private void GoManual()
    {
        PrefillManualDefaults();
        Step = AccountEditorStep.Manual;
    }

    private async Task SignInAsync()
    {
        Error = "";
        if (Account.OAuthProviderId is null) { Error = "Selecione o provedor OAuth."; return; }
        if (!_oauth.IsConfigured(Account.OAuthProviderId)) { Error = OAuthHelp; return; }
        IsBusy = true;
        _cts = new CancellationTokenSource();
        Status = "Conclua a autorização na janela do navegador que foi aberta…";
        _announcer.Announce(Status);
        try
        {
            _tokens = await _oauth.AuthorizeAsync(Account.OAuthProviderId, EmailAddress, _cts.Token);
            Account.AuthMethod = AuthMethod.OAuth2;
            Status = "Autorização concluída. Verificando a conexão…";
            await _accounts.TestConnectionAsync(Account, null, _tokens, new Progress<string>(s => Status = s), _cts.Token);
            OnPropertyChanged(nameof(OAuthStatus));
            if (IsNew)
            {
                await _accounts.AddAccountAsync(Account, null, _tokens, _cts.Token);
                _announcer.Announce($"Conta {Account.EmailAddress} adicionada.");
                CloseRequested?.Invoke(this, true);
            }
            else
            {
                Status = OAuthStatus;
            }
        }
        catch (OperationCanceledException) { Status = "Autorização cancelada."; }
        catch (MailException ex) { Status = ""; Error = ex.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// Asks the user (set by the window) whether to trust a server certificate that failed validation.
    /// Returning true pins exactly that certificate for that host and port.
    /// </summary>
    public Func<CertificateDetails, bool>? ConfirmCertificate { get; set; }

    /// <summary>Runs a connection test; when a certificate is refused, lets the user review and trust it, then retries.</summary>
    private async Task WithCertificatePromptAsync(Func<Task> operation)
    {
        // IMAP and SMTP may present different certificates: allow one decision per server.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await operation();
                return;
            }
            catch (CertificateRejectedException ex) when (attempt < 4 && ex.Details.CanBeTrusted && ConfirmCertificate is not null)
            {
                Status = "";
                if (!ConfirmCertificate(ex.Details)) throw;
                await SwiftMail.Infrastructure.Security.CertificateTrust.Shared.TrustAsync(ex.Details);
                _announcer.Announce($"Certificado de {ex.Details.Host} aceito. Testando novamente.");
            }
        }
    }

    private async Task TestAsync()
    {
        Error = "";
        IsBusy = true;
        _cts = new CancellationTokenSource();
        try
        {
            var password = UsesPassword ? (string.IsNullOrEmpty(Password) && !IsNew ? null : Password) : null;
            if (UsesPassword && password is null && !IsNew)
            {
                Status = "Informe a senha para testar a conexão.";
                return;
            }
            await WithCertificatePromptAsync(() => _accounts.TestConnectionAsync(Account, password, _tokens, new Progress<string>(s => Status = s), _cts.Token));
            _announcer.Announce(Status);
        }
        catch (OperationCanceledException) { Status = "Teste cancelado."; }
        catch (MailException ex) { Status = ""; Error = ex.Message; }
        finally { IsBusy = false; }
    }

    private async Task SaveAsync()
    {
        Error = "";
        IsBusy = true;
        _cts = new CancellationTokenSource();
        try
        {
            if (IsNew)
            {
                if (UsesOAuth && _tokens is null) { Error = "Clique em \"Entrar com o provedor\" para autorizar a conta."; return; }
                if (UsesPassword && string.IsNullOrEmpty(Password)) { Error = "Informe a senha."; return; }
                await WithCertificatePromptAsync(() => _accounts.TestConnectionAsync(Account, UsesPassword ? Password : null, _tokens, new Progress<string>(s => Status = s), _cts.Token));
                await _accounts.AddAccountAsync(Account, UsesPassword ? Password : null, _tokens, _cts.Token);
                _announcer.Announce($"Conta {Account.EmailAddress} adicionada.");
            }
            else
            {
                await _accounts.UpdateAccountAsync(Account, UsesPassword && !string.IsNullOrEmpty(Password) ? Password : null, _cts.Token);
                if (UsesOAuth && _tokens is not null) await _accounts.ReauthorizeAsync(Account.Id, _cts.Token);
                _announcer.Announce("Configurações da conta salvas.");
            }
            CloseRequested?.Invoke(this, true);
        }
        catch (OperationCanceledException) { Status = "Operação cancelada."; }
        catch (MailException ex) { Status = ""; Error = ex.Message; }
        finally { IsBusy = false; }
    }

    private async Task ReauthorizeAsync()
    {
        Error = "";
        IsBusy = true;
        Status = "Conclua a autorização no navegador…";
        try
        {
            await _accounts.ReauthorizeAsync(Account.Id);
            Status = "Conta autorizada novamente.";
            _announcer.Announce(Status);
        }
        catch (MailException ex) { Status = ""; Error = ex.Message; }
        finally { IsBusy = false; }
    }

    private async Task DisconnectAsync()
    {
        IsBusy = true;
        try
        {
            await _accounts.DisconnectAsync(Account.Id);
            Status = "Autorização removida. A conta não sincronizará até ser autorizada novamente.";
            _announcer.Announce(Status);
        }
        catch (MailException ex) { Error = ex.Message; }
        finally { IsBusy = false; }
    }
}

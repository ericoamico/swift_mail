using System.Collections.ObjectModel;
using System.Windows.Input;
using SwiftMail.App.Services;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.OAuth;

namespace SwiftMail.App.ViewModels;

public sealed class ShortcutRow : ViewModelBase
{
    private string _gesture;
    public ShortcutRow(ShortcutDefinition def, string gesture)
    {
        Definition = def;
        _gesture = gesture;
    }
    public ShortcutDefinition Definition { get; }
    public string Description => Definition.Description;
    public bool Editable => !Definition.ListOnly;
    public string Gesture { get => _gesture; set => Set(ref _gesture, value); }
}

public sealed class SettingsViewModel : ViewModelBase
{
    private readonly IAppSettingsService _settings;
    private readonly OAuthClientConfigStore _oauthStore;
    private readonly ShortcutService _shortcuts;
    private string _error = "";

    public SettingsViewModel(IAppSettingsService settings, OAuthClientConfigStore oauthStore, ShortcutService shortcuts)
    {
        _settings = settings;
        _oauthStore = oauthStore;
        _shortcuts = shortcuts;
        var s = settings.Current;
        ReadingPaneIndex = (int)s.ReadingPane;
        PreferPlainText = s.PreferPlainText;
        LoadRemoteImages = s.LoadRemoteImages;
        MarkAsReadOnOpen = s.MarkAsReadOnOpen;
        ShowNotifications = s.ShowNotifications;
        MinimizeToTray = s.MinimizeToTray;
        CheckForUpdates = s.CheckForUpdates;
        AutoSyncEnabled = s.AutoSyncEnabled;
        InitialSyncCount = s.InitialSyncCount;
        PrefetchBodyCount = s.PrefetchBodyCount;
        MaxBodyCacheMb = s.MaxBodyCacheMb;
        MaxAttachmentCacheMb = s.MaxAttachmentCacheMb;
        TrustedSenders = string.Join(Environment.NewLine, s.TrustedImageSenders);
        StartWithWindows = OperatingSystem.IsWindows() && WindowsIntegration.GetStartWithWindows();
        // Only values the user typed are shown and saved here; bundled, file and environment clients stay where they are.
        var google = oauthStore.GetSavedClient("google");
        GoogleClientId = google?.ClientId ?? "";
        GoogleClientSecret = google?.ClientSecret ?? "";
        var ms = oauthStore.GetSavedClient("microsoft");
        MicrosoftClientId = ms?.ClientId ?? "";
        MicrosoftTenant = ms?.Tenant ?? "";
        foreach (var def in ShortcutService.Definitions) Shortcuts.Add(new ShortcutRow(def, shortcuts.GetGestureText(def.Command)));
    }

    public string GoogleClientStatus => ClientStatus("google");
    public string MicrosoftClientStatus => ClientStatus("microsoft");

    private string ClientStatus(string provider)
    {
        if (_oauthStore.GetSavedClient(provider) is not null) return "Usando o cliente informado abaixo.";
        if (_oauthStore.GetClient(provider) is not null && !_oauthStore.HasBundledClient(provider))
            return "Usando cliente definido por variável de ambiente ou pelo arquivo oauth-clients.json.";
        if (_oauthStore.HasBundledClient(provider)) return "Pronto para uso: o SwiftMail já inclui um cliente. Preencha abaixo apenas se quiser usar o seu próprio.";
        return "Nenhum cliente configurado: entre com senha de app ou informe um cliente abaixo.";
    }

    public int ReadingPaneIndex { get; set; }
    public bool PreferPlainText { get; set; }
    public bool LoadRemoteImages { get; set; }
    public bool MarkAsReadOnOpen { get; set; }
    public bool ShowNotifications { get; set; }
    public bool MinimizeToTray { get; set; }
    public bool CheckForUpdates { get; set; }
    public bool AutoSyncEnabled { get; set; }
    public bool StartWithWindows { get; set; }
    public int InitialSyncCount { get; set; }
    public int PrefetchBodyCount { get; set; }
    public int MaxBodyCacheMb { get; set; }
    public int MaxAttachmentCacheMb { get; set; }
    public string TrustedSenders { get; set; }
    public string GoogleClientId { get; set; }
    public string GoogleClientSecret { get; set; }
    public string MicrosoftClientId { get; set; }
    public string MicrosoftTenant { get; set; }
    public ObservableCollection<ShortcutRow> Shortcuts { get; } = new();
    public string Error { get => _error; set => Set(ref _error, value); }

    public async Task<bool> SaveAsync()
    {
        Error = "";
        var bindings = new Dictionary<string, string>();
        foreach (var row in Shortcuts.Where(r => r.Editable))
        {
            if (!ShortcutService.TryParse(row.Gesture, out _)) { Error = $"Atalho inválido para \"{row.Description}\": {row.Gesture}"; return false; }
            if (!row.Gesture.Equals(row.Definition.DefaultGesture, StringComparison.OrdinalIgnoreCase)) bindings[row.Definition.Command] = row.Gesture.Trim();
        }
        var duplicates = Shortcuts.Where(r => r.Editable).GroupBy(r => r.Gesture.Replace(" ", "").ToUpperInvariant()).FirstOrDefault(g => g.Count() > 1);
        if (duplicates is not null) { Error = $"O atalho {duplicates.First().Gesture} está atribuído a mais de um comando."; return false; }

        var s = _settings.Current;
        s.ReadingPane = (ReadingPanePosition)ReadingPaneIndex;
        s.PreferPlainText = PreferPlainText;
        s.LoadRemoteImages = LoadRemoteImages;
        s.MarkAsReadOnOpen = MarkAsReadOnOpen;
        s.ShowNotifications = ShowNotifications;
        s.MinimizeToTray = MinimizeToTray;
        s.CheckForUpdates = CheckForUpdates;
        s.AutoSyncEnabled = AutoSyncEnabled;
        s.InitialSyncCount = Math.Clamp(InitialSyncCount, 20, 5000);
        s.PrefetchBodyCount = Math.Clamp(PrefetchBodyCount, 0, 2000);
        s.MaxBodyCacheMb = Math.Clamp(MaxBodyCacheMb, 20, 20000);
        s.MaxAttachmentCacheMb = Math.Clamp(MaxAttachmentCacheMb, 20, 20000);
        s.TrustedImageSenders = TrustedSenders.Split(new[] { '\r', '\n', ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        s.KeyBindings = bindings;
        await _settings.SaveAsync();

        if (!string.IsNullOrWhiteSpace(GoogleClientId) || _oauthStore.GetSavedClient("google") is not null)
            await _oauthStore.SaveAsync("google", new OAuthClientConfig { ClientId = GoogleClientId.Trim(), ClientSecret = GoogleClientSecret });
        if (!string.IsNullOrWhiteSpace(MicrosoftClientId) || _oauthStore.GetSavedClient("microsoft") is not null)
            await _oauthStore.SaveAsync("microsoft", new OAuthClientConfig { ClientId = MicrosoftClientId.Trim(), Tenant = MicrosoftTenant });
        if (OperatingSystem.IsWindows()) WindowsIntegration.SetStartWithWindows(StartWithWindows);
        return true;
    }
}

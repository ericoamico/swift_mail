using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SwiftMail.App.Services;
using SwiftMail.App.ViewModels;
using SwiftMail.App.Views;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure;
using SwiftMail.Infrastructure.Logging;
using SwiftMail.Infrastructure.OAuth;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Infrastructure.Security;

namespace SwiftMail.App;

public partial class App : Application
{
    private ServiceProvider? _services;
    private SingleInstance? _singleInstance;
    private ILogger<App>? _log;
    private MainWindow? _mainWindow;
    private DispatcherTimer? _updateTimer;
    private bool _updateInProgress;

    public static string VersionText =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public AppPaths Paths { get; private set; } = null!;
    public Announcer Announcer { get; } = new();
    public TrayNotificationService Notifications => _services!.GetRequiredService<TrayNotificationService>();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        Paths = new AppPaths(Environment.GetEnvironmentVariable("SWIFTMAIL_DATA_DIR"));

        if (args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
        {
            RunUninstall();
            return;
        }

        _singleInstance = new SingleInstance();
        if (!_singleInstance.IsFirst)
        {
            _singleInstance.SignalFirstInstance();
            Shutdown(0);
            return;
        }

        if (args.Contains("--updated", StringComparer.OrdinalIgnoreCase))
        {
            UpdateInstaller.CleanupAfterUpdate();
            if (WindowsIntegration.IsInstalledCopy) WindowsIntegration.UpdateInstalledVersion(VersionText);
        }

        try
        {
            Paths.EnsureCreated();
            ConfigureServices();
            HookGlobalErrors();
            await InitializeAsync(startMinimized: args.Contains("--minimized", StringComparer.OrdinalIgnoreCase),
                justUpdated: args.Contains("--updated", StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            _log?.LogCritical(ex, "Falha na inicialização");
            MessageBox.Show("O SwiftMail não pôde ser iniciado:\n\n" + ex.Message + $"\n\nOs registros ficam em {Paths.LogsDirectory}.", "SwiftMail",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.SetMinimumLevel(LogLevel.Information);
            b.AddProvider(new FileLoggerProvider(Paths.LogsDirectory));
        });
        // OAuth clients compiled into release builds (empty in local builds); must be registered before the infrastructure defaults.
        services.AddSingleton(SwiftMail.Infrastructure.OAuth.BundledOAuthClients.FromAssembly(typeof(App).Assembly));
        services.AddSwiftMailInfrastructure(Paths);
        services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        services.AddSingleton<IBrowserLauncher, SystemBrowserLauncher>();
        services.AddSingleton(Announcer);
        services.AddSingleton<TrayNotificationService>();
        services.AddSingleton<INotificationService>(sp => sp.GetRequiredService<TrayNotificationService>());
        services.AddSingleton<ShortcutService>();
        services.AddSingleton<IUiService, UiService>();
        services.AddSingleton<ContactsViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddSingleton<MainWindow>();
        _services = services.BuildServiceProvider();
        _log = _services.GetRequiredService<ILogger<App>>();
    }

    private void HookGlobalErrors()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            ReportUnexpected(e.Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _log?.LogError(e.Exception, "Tarefa não observada");
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => _log?.LogCritical(e.ExceptionObject as Exception, "Exceção não tratada");
        AsyncRelayCommand.ErrorHandler = ReportUnexpected;
    }

    private void ReportUnexpected(Exception ex)
    {
        if (ex is OperationCanceledException) return;
        if (ex is MailException mail)
        {
            _log?.LogWarning("Erro de e-mail: {Kind}", mail.Kind);
            Announcer.Announce(mail.Message, true);
            if (_mainWindow?.DataContext is MainViewModel vm) vm.StatusText = mail.Message;
            else MessageBox.Show(mail.Message, "SwiftMail", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _log?.LogError(ex, "Erro inesperado");
        var text = "Ocorreu um erro inesperado: " + ex.Message + $"\n\nDetalhes técnicos foram gravados em {Paths.LogsDirectory}.";
        Announcer.Announce(text, true);
        MessageBox.Show(text, "SwiftMail", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private async Task InitializeAsync(bool startMinimized, bool justUpdated)
    {
        var sp = _services!;
        _log!.LogInformation("SwiftMail {Version} iniciando", VersionText);
        await sp.GetRequiredService<SqliteDatabase>().InitializeAsync();
        var settings = sp.GetRequiredService<IAppSettingsService>();
        await settings.LoadAsync();
        await sp.GetRequiredService<OAuthClientConfigStore>().LoadAsync();
        await sp.GetRequiredService<SwiftMail.Infrastructure.Security.CertificateTrust>().LoadAsync();

        var tray = sp.GetRequiredService<TrayNotificationService>();
        tray.Initialize();
        tray.OpenRequested += (_, _) => ShowMainWindow();
        tray.ExitRequested += (_, _) => ExitApplication();
        tray.SyncRequested += async (_, _) => await sp.GetRequiredService<ISyncService>().SyncAllAsync();
        tray.MessageActivated += async (_, id) =>
        {
            ShowMainWindow();
            await sp.GetRequiredService<MainViewModel>().ShowMessageByIdAsync(id);
        };
        _singleInstance!.ActivationRequested += (_, _) => Dispatcher.BeginInvoke(ShowMainWindow);

        var sync = sp.GetRequiredService<ISyncService>();
        sync.NewMail += (_, e) =>
        {
            if (e.Folder.SpecialUse is SpecialFolder.Inbox) tray.NotifyNewMail(e.Account, e.Messages);
        };
        sync.AccountStatusChanged += (_, s) =>
        {
            if (s.State == AccountConnectionState.AuthenticationRequired)
                tray.NotifyError("Autorização necessária", "Uma conta precisa ser reautorizada. Abra Contas > Gerenciar contas.");
        };

        var vm = sp.GetRequiredService<MainViewModel>();
        _mainWindow = sp.GetRequiredService<MainWindow>();
        MainWindow = _mainWindow;
        await vm.InitializeAsync();
        if (!startMinimized) _mainWindow.Show();

        if (settings.Current.AutoSyncEnabled) sync.Start();

        var accounts = await sp.GetRequiredService<IAccountService>().GetAccountsAsync();
        if (accounts.Count == 0 && !startMinimized)
        {
            if (await sp.GetRequiredService<IUiService>().ShowAccountEditorAsync(null))
            {
                await sync.ReloadAccountsAsync();
                if (!settings.Current.AutoSyncEnabled) await sync.SyncAllAsync();
            }
        }

        if (justUpdated) Announcer.Announce($"SwiftMail atualizado para a versão {VersionText}.");

        // Automatic update check: shortly after start, then every 12 hours.
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(12);
            if (settings.Current.CheckForUpdates) await CheckForUpdatesAsync(interactive: false);
        };
        _updateTimer.Start();
    }

    public void ShowMainWindow() => _mainWindow?.BringToFront();

    public void ComposeTo(string address)
    {
        _ = ComposeToAsync(address);
    }

    private async Task ComposeToAsync(string address)
    {
        var sp = _services!;
        var draft = await sp.GetRequiredService<IComposeService>().CreateDraftAsync(ComposeMode.New, null, null);
        draft.To = address;
        sp.GetRequiredService<IUiService>().ShowCompose(draft);
    }

    public void CheckForUpdatesInteractive() => _ = CheckForUpdatesAsync(interactive: true);

    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if (_updateInProgress) return;
        _updateInProgress = true;
        var sp = _services!;
        var updates = sp.GetRequiredService<IUpdateService>();
        var settings = sp.GetRequiredService<IAppSettingsService>();
        var ui = sp.GetRequiredService<IUiService>();
        try
        {
            var info = await updates.CheckForUpdateAsync();
            settings.Current.LastUpdateCheck = DateTimeOffset.UtcNow;
            await settings.SaveAsync();
            if (info is null)
            {
                if (interactive) ui.ShowInfo($"Você está usando a versão mais recente ({VersionText}).", "Atualizações");
                return;
            }
            if (!interactive && settings.Current.SkippedUpdateVersion == info.Version.ToString())
                return;
            if (!interactive && _mainWindow?.IsVisible != true)
            {
                Notifications.NotifyInfo("Atualização disponível", $"SwiftMail {info.Version} está disponível. Abra o SwiftMail para instalar.");
                return;
            }
            var notes = string.IsNullOrWhiteSpace(info.ReleaseNotes) ? "" : "\n\nNovidades:\n" + Truncate(info.ReleaseNotes, 1200);
            var answer = ui.AskYesNoCancel($"Uma nova versão do SwiftMail está disponível: {info.Version} (atual: {VersionText}).{notes}\n\n" +
                                           "Sim: baixar e instalar agora (o SwiftMail será reiniciado).\nNão: ignorar esta versão.\nCancelar: lembrar depois.", "Atualização disponível");
            if (answer == false)
            {
                settings.Current.SkippedUpdateVersion = info.Version.ToString();
                await settings.SaveAsync();
                return;
            }
            if (answer != true) return;

            if (_mainWindow?.DataContext is MainViewModel vm) vm.StatusText = "Baixando atualização…";
            Announcer.Announce("Baixando atualização…");
            var lastAnnounced = 0;
            var progress = new Progress<double>(p =>
            {
                var pct = (int)(p * 100);
                if (_mainWindow?.DataContext is MainViewModel m) m.StatusText = $"Baixando atualização… {pct}%";
                if (pct >= lastAnnounced + 25) { lastAnnounced = pct; Announcer.Announce($"{pct}%"); }
            });
            var path = await updates.DownloadAsync(info, progress);
            _log!.LogInformation("Atualização {Version} baixada e verificada", info.Version);
            await PrepareForExitAsync();
            UpdateInstaller.ApplyAndRestart(path);
            ExitNow();
        }
        catch (MailException ex)
        {
            if (interactive) ui.ShowError(ex.Message, "Atualizações");
            else _log!.LogWarning("Verificação automática de atualização falhou: {Kind}", ex.Kind);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            _log!.LogWarning(ex, "Falha ao atualizar");
            if (interactive) ui.ShowError("Não foi possível instalar a atualização: " + ex.Message, "Atualizações");
        }
        finally
        {
            _updateInProgress = false;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    public void InstallInteractive()
    {
        var ui = _services!.GetRequiredService<IUiService>();
        if (WindowsIntegration.IsInstalledCopy)
        {
            ui.ShowInfo($"O SwiftMail já está instalado em {WindowsIntegration.InstallDirectory}.", "Instalar");
            return;
        }
        var answer = ui.AskYesNoCancel(
            $"Instalar o SwiftMail para o seu usuário em:\n{WindowsIntegration.InstallDirectory}\n\nSerão criados um atalho no menu Iniciar e uma entrada em Aplicativos instalados (sem exigir administrador).\n\nCriar também um atalho na área de trabalho?",
            "Instalar SwiftMail");
        if (answer is null) return;
        try
        {
            var installed = WindowsIntegration.Install(answer == true, VersionText);
            if (ui.Confirm("Instalação concluída. Deseja abrir a cópia instalada agora? (esta janela será fechada)", "Instalar SwiftMail"))
            {
                _ = RestartFromAsync(installed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            ui.ShowError("Falha na instalação: " + ex.Message, "Instalar SwiftMail");
        }
    }

    private async Task RestartFromAsync(string exe)
    {
        await PrepareForExitAsync();
        _singleInstance?.Dispose();
        _singleInstance = null;
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
        ExitNow();
    }

    private void RunUninstall()
    {
        var answer = MessageBox.Show(
            "Desinstalar o SwiftMail?\n\nSim: remover o programa e manter seus dados (mensagens em cache, contatos, configurações).\nNão: remover o programa E todos os dados locais.\nCancelar: não desinstalar.\n\nNada é apagado nos servidores de e-mail.",
            "Desinstalar SwiftMail", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.Cancel) { Shutdown(0); return; }
        try
        {
            WindowsIntegration.Uninstall(removeData: answer == MessageBoxResult.No, Paths.DataDirectory);
            MessageBox.Show("O SwiftMail foi desinstalado.", "Desinstalar SwiftMail", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("Falha ao desinstalar: " + ex.Message, "Desinstalar SwiftMail", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        Shutdown(0);
    }

    public void ShowAbout() => _services!.GetRequiredService<IUiService>().ShowAbout();

    public void ExitApplication() => _ = ExitAsync();

    private async Task ExitAsync()
    {
        // Compose windows ask to save unsent messages; abort exit if the user cancels.
        foreach (var w in Windows.OfType<ComposeWindow>().ToList())
        {
            w.Close();
            await Task.Delay(50);
            if (w.IsVisible) return;
        }
        await PrepareForExitAsync();
        ExitNow();
    }

    private async Task PrepareForExitAsync()
    {
        _updateTimer?.Stop();
        if (_services is null) return;
        try
        {
            var stop = _services.GetRequiredService<ISyncService>().StopAsync();
            await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5)));
            await _services.GetRequiredService<IAppSettingsService>().SaveAsync();
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Erro ao encerrar");
        }
    }

    private void ExitNow()
    {
        _mainWindow?.ForceClose();
        _services?.GetService<TrayNotificationService>()?.Dispose();
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        var services = _services;
        _services = null;
        if (services is not null)
        {
            // UI-bound services first, on the UI thread (idempotent: the container's later Dispose call is a no-op).
            try { services.GetService<TrayNotificationService>()?.Dispose(); } catch (Exception ex) { _log?.LogWarning(ex, "Erro ao remover ícone da bandeja"); }
            // Sync and the IMAP pool only support asynchronous disposal (they close network sessions); a synchronous
            // Dispose() of the container throws. Dispose off the UI thread and give up after a few seconds.
            try
            {
                if (!Task.Run(() => services.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(5)))
                    _log?.LogWarning("Encerramento dos serviços excedeu o tempo limite");
            }
            catch (Exception ex)
            {
                _log?.LogWarning(ex, "Erro ao liberar serviços no encerramento");
            }
        }
        base.OnExit(e);
    }
}

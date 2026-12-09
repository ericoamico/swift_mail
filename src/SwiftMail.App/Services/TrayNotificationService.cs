using System.Windows;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Interfaces;
using Forms = System.Windows.Forms;

namespace SwiftMail.App.Services;

/// <summary>
/// Tray icon and native Windows notifications (shown as toast notifications by Windows 10/11 and kept in the
/// notification center). Clicking a notification brings SwiftMail to the front.
/// </summary>
public sealed class TrayNotificationService : INotificationService, IDisposable
{
    private readonly IAppSettingsService _settings;
    private readonly Announcer _announcer;
    private Forms.NotifyIcon? _icon;
    private Action? _pendingClick;

    public event EventHandler? OpenRequested;
    public event EventHandler? SyncRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler<long>? MessageActivated;

    public TrayNotificationService(IAppSettingsService settings, Announcer announcer)
    {
        _settings = settings;
        _announcer = announcer;
    }

    public void Initialize()
    {
        if (_icon is not null) return;
        using var stream = typeof(TrayNotificationService).Assembly.GetManifestResourceStream("SwiftMail.ico");
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Abrir SwiftMail", null, (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("Sincronizar todas as contas", null, (_, _) => SyncRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));
        _icon = new Forms.NotifyIcon
        {
            Icon = stream is null ? System.Drawing.SystemIcons.Application : new System.Drawing.Icon(stream),
            Text = "SwiftMail",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        _icon.BalloonTipClicked += (_, _) =>
        {
            var action = _pendingClick;
            _pendingClick = null;
            OpenRequested?.Invoke(this, EventArgs.Empty);
            action?.Invoke();
        };
    }

    public void SetTooltip(string text)
    {
        if (_icon is null) return;
        _icon.Text = text.Length > 63 ? text[..63] : text;
    }

    public void NotifyNewMail(Account account, IReadOnlyList<Message> messages)
    {
        if (messages.Count == 0) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            string title, text;
            if (messages.Count == 1)
            {
                var m = messages[0];
                title = $"Nova mensagem de {m.SenderDisplay}";
                text = string.IsNullOrWhiteSpace(m.Subject) ? "(sem assunto)" : m.Subject;
            }
            else
            {
                title = $"{messages.Count} novas mensagens";
                text = string.Join("\n", messages.Take(3).Select(m => $"{m.SenderDisplay}: {m.Subject}"));
            }
            text += $"\nConta: {account}";
            var windowActive = Application.Current.MainWindow?.IsActive == true;
            if (windowActive)
            {
                _announcer.Announce($"{title}. {text}");
                return;
            }
            if (!_settings.Current.ShowNotifications || _icon is null) return;
            var firstId = messages[0].Id;
            _pendingClick = messages.Count == 1 ? () => MessageActivated?.Invoke(this, firstId) : null;
            _icon.ShowBalloonTip(8000, title, Trim(text, 250), Forms.ToolTipIcon.Info);
        });
    }

    public void NotifyInfo(string title, string text) => Show(title, text, Forms.ToolTipIcon.Info);

    public void NotifyError(string title, string text) => Show(title, text, Forms.ToolTipIcon.Warning);

    private void Show(string title, string text, Forms.ToolTipIcon kind)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (Application.Current.MainWindow?.IsActive == true)
            {
                _announcer.Announce($"{title}. {text}", kind == Forms.ToolTipIcon.Warning);
                return;
            }
            if (!_settings.Current.ShowNotifications || _icon is null) return;
            _pendingClick = null;
            _icon.ShowBalloonTip(6000, title, Trim(text, 250), kind);
        });
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void Dispose()
    {
        if (_icon is null) return;
        _icon.Visible = false;
        _icon.Dispose();
        _icon = null;
    }
}

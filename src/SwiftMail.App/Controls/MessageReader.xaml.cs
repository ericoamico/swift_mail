using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using SwiftMail.App.ViewModels;

namespace SwiftMail.App.Controls;

/// <summary>
/// Message viewer. HTML is shown in WebView2 with scripts disabled, navigation blocked and remote requests filtered;
/// a read-only text box offers the plain-text alternative (and is the fallback when WebView2 is unavailable).
/// </summary>
public partial class MessageReader : UserControl
{
    private const int NavigateToStringLimit = 1_500_000;
    private WebView2? _web;
    private bool _webFailed;
    private Task? _webInit;
    private string? _currentDocumentUri;
    private MainViewModel? _vm;
    private bool _documentReady;
    private DateTime _focusBodyUntil;

    public event EventHandler? EscapePressed;

    public MessageReader()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (_vm is not null) _vm.Reader.PropertyChanged -= OnReaderChanged;
            _vm = e.NewValue as MainViewModel;
            if (_vm is not null) _vm.Reader.PropertyChanged += OnReaderChanged;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                EscapePressed?.Invoke(this, EventArgs.Empty);
            }
        };
        UpdateBodyVisibility();
    }

    private async void OnReaderChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ReaderViewModel.Html) or nameof(ReaderViewModel.ShowHtml) or nameof(ReaderViewModel.Content))
        {
            UpdateBodyVisibility();
            if (_vm?.Reader.ShowHtml == true)
            {
                _documentReady = false;
                await ShowHtmlAsync(_vm.Reader.Html!);
            }
            else if (FocusBodyPending) FocusBodyNow();
        }
    }

    private void UpdateBodyVisibility()
    {
        var showHtml = _vm?.Reader.ShowHtml == true && !_webFailed;
        PlainBody.Visibility = showHtml ? Visibility.Collapsed : Visibility.Visible;
        WebHost.Visibility = showHtml ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task<bool> EnsureWebAsync()
    {
        if (_webFailed) return false;
        if (_web is not null && _webInit is not null) { await _webInit; return !_webFailed; }
        var app = (App)Application.Current;
        _web = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.White,
        };
        AutomationProperties_SetName(_web, "Corpo da mensagem (HTML)");
        WebHost.Content = _web;
        _webInit = InitializeWebAsync(app.Paths.WebViewDataDirectory);
        await _webInit;
        return !_webFailed;
    }

    private static void AutomationProperties_SetName(DependencyObject o, string name) => System.Windows.Automation.AutomationProperties.SetName(o, name);

    private async Task InitializeWebAsync(string userDataFolder)
    {
        try
        {
            var options = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--disable-features=msSmartScreenProtection" };
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
            await _web!.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            var s = core.Settings;
            s.IsScriptEnabled = false;
            s.IsWebMessageEnabled = false;
            s.AreHostObjectsAllowed = false;
            s.AreDevToolsEnabled = false;
            s.IsStatusBarEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsBuiltInErrorPageEnabled = false;
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) return; // blocked link clicks also complete (cancelled)
                _documentReady = true;
                if (FocusBodyPending) FocusBodyNow();
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                OpenExternal(e.Uri);
            };
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or System.Runtime.InteropServices.COMException or InvalidOperationException or IOException)
        {
            _webFailed = true;
            WebHost.Content = null;
            _web = null;
            if (_vm is not null)
            {
                _vm.Reader.HtmlAvailable = false;
                _vm.StatusText = "O componente WebView2 não está disponível; as mensagens HTML serão exibidas como texto simples.";
            }
            UpdateBodyVisibility();
            if (FocusBodyPending) FocusBodyNow();
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = e.Request.Uri;
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || uri == _currentDocumentUri) return;
        var allowRemote = _vm?.Reader.Content?.HasBlockedRemoteContent == false && (uri.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("http:", StringComparison.OrdinalIgnoreCase))
                          && _vm.Reader.Html?.Contains("img-src data: https:", StringComparison.Ordinal) == true;
        if (allowRemote) return;
        e.Response = _web!.CoreWebView2.Environment.CreateWebResourceResponse(null, 403, "Blocked", "");
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        var uri = e.Uri;
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || uri == "about:blank" || uri == _currentDocumentUri) return;
        e.Cancel = true;
        if (e.IsUserInitiated) OpenExternal(uri);
    }

    private void OpenExternal(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return;
        if (parsed.Scheme == "mailto")
        {
            ((App)Application.Current).ComposeTo(Uri.UnescapeDataString(parsed.AbsoluteUri["mailto:".Length..].Split('?')[0]));
            return;
        }
        if (parsed.Scheme is not ("http" or "https")) return;
        var answer = MessageBox.Show(Window.GetWindow(this)!, $"Abrir este link no navegador?\n\n{parsed.AbsoluteUri}", "Abrir link",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true });
    }

    private async Task ShowHtmlAsync(string html)
    {
        if (!await EnsureWebAsync()) return;
        if (html.Length <= NavigateToStringLimit)
        {
            _currentDocumentUri = null;
            _web!.NavigateToString(html);
            return;
        }
        // NavigateToString is limited to ~2 MB: very large messages are written to a private temporary file.
        var dir = Path.Combine(((App)Application.Current).Paths.DataDirectory, "render");
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir)) try { File.Delete(old); } catch (IOException) { }
        var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".html");
        await File.WriteAllTextAsync(path, html);
        _currentDocumentUri = new Uri(path).AbsoluteUri;
        _web!.CoreWebView2.Navigate(_currentDocumentUri);
    }

    private bool FocusBodyPending => DateTime.UtcNow < _focusBodyUntil;

    /// <summary>
    /// Moves keyboard focus to the message body: the HTML view (once the document has loaded, so screen readers start
    /// reading it in browse mode) or the plain-text box. Headers remain reachable with Shift+Tab.
    /// </summary>
    public void FocusContent()
    {
        // The HTML may still be loading: keep the request for a few seconds and complete it on NavigationCompleted.
        _focusBodyUntil = DateTime.UtcNow.AddSeconds(3);
        Dispatcher.BeginInvoke(FocusBodyNow, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void FocusBodyNow()
    {
        if (!FocusBodyPending) return;
        if (WebHost.IsVisible && _web is not null && !_webFailed)
        {
            if (!_documentReady) return; // NavigationCompleted will call again
            _focusBodyUntil = default;
            _web.Focus();
            return;
        }
        if (_vm?.Reader.ShowHtml == true && !_webFailed) return; // HTML view still being created
        _focusBodyUntil = default;
        if (PlainBody.IsVisible)
        {
            PlainBody.Focus();
            PlainBody.CaretIndex = 0;
        }
        else if (SubjectBox.IsVisible) SubjectBox.Focus();
    }

    private void AttachmentList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _vm is not null && AttachmentList.SelectedItem is { } item && _vm.OpenAttachmentCommand.CanExecute(item))
        {
            _vm.OpenAttachmentCommand.Execute(item);
            e.Handled = true;
        }
    }
}

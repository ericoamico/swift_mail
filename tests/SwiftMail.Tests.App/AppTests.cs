using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using SwiftMail.App.Helpers;
using SwiftMail.App.Services;
using SwiftMail.App.ViewModels;
using SwiftMail.Core.Entities;
using SwiftMail.Infrastructure;
using SwiftMail.Infrastructure.Persistence;
using SwiftMail.Tests.Unit;

namespace SwiftMail.Tests.App;

internal static class Sta
{
    /// <summary>WPF objects need an STA thread.</summary>
    public static void Run(Action action)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}

public class ShortcutTests
{
    [Fact]
    public void AllDefaultEditableShortcuts_AreValidKeyGestures_AndUnique()
    {
        Sta.Run(() =>
        {
            var editable = ShortcutService.Definitions.Where(d => !d.ListOnly).ToList();
            foreach (var d in editable)
                Assert.True(ShortcutService.TryParse(d.DefaultGesture, out var g) && g is not null, $"Atalho inválido: {d.DefaultGesture}");
            Assert.Equal(editable.Count, editable.Select(d => d.DefaultGesture.ToUpperInvariant()).Distinct().Count());
        });
    }

    [Fact]
    public void RequiredShortcutsFromSpecification_ArePresent()
    {
        var map = ShortcutService.Definitions.ToDictionary(d => d.Command, d => d.DefaultGesture);
        Assert.Equal("Ctrl+1", map["GoInbox"]);
        Assert.Equal("Ctrl+2", map["GoSent"]);
        Assert.Equal("Ctrl+3", map["GoDrafts"]);
        Assert.Equal("Ctrl+4", map["GoArchive"]);
        Assert.Equal("Ctrl+5", map["GoContacts"]);
        Assert.Equal("Ctrl+N", map["NewMessage"]);
        Assert.Equal("Ctrl+R", map["Reply"]);
        Assert.Equal("Ctrl+Shift+R", map["ReplyAll"]);
        Assert.Equal("Ctrl+F", map["Forward"]);
        Assert.Equal("Ctrl+S", map["Save"]);
        Assert.Equal("Ctrl+Enter", map["Send"]);
        Assert.Equal("Ctrl+K", map["Search"]);
        Assert.Equal("Delete", map["Delete"]);
        Assert.Equal("Ctrl+Shift+A", map["Archive"]);
        Assert.Equal("F5", map["Sync"]);
        Assert.Equal("Enter", map["Open"]);
        Assert.Equal("Escape", map["Back"]);
    }

    [Fact]
    public void Ctrl1_MapsToDigitKey()
    {
        Sta.Run(() =>
        {
            Assert.True(ShortcutService.TryParse("Ctrl+1", out var g));
            Assert.Equal(Key.D1, g!.Key);
            Assert.Equal(ModifierKeys.Control, g.Modifiers);
            Assert.False(ShortcutService.TryParse("Ctrl+Bobagem", out _));
            Assert.False(ShortcutService.TryParse("", out _));
            Assert.False(ShortcutService.TryParse("bobagem", out _));
        });
    }
}

public class FlowDocumentHtmlTests
{
    [Fact]
    public void FormattingRoundTrips()
    {
        Sta.Run(() =>
        {
            var doc = FlowDocumentHtml.FromHtml("<p>Olá <b>negrito</b> <i>itálico</i> <u>sub</u> <a href=\"https://example.com\">link</a></p><ul><li>um</li><li>dois</li></ul><blockquote><p>citação</p></blockquote>");
            var html = FlowDocumentHtml.ToHtml(doc);
            Assert.Contains("Olá", html); // UTF-8 document: accents are not turned into entities
            Assert.Contains("<b>negrito</b>", html);
            Assert.Contains("<i>itálico</i>", html);
            Assert.Contains("<u>sub</u>", html);
            Assert.Contains("<a href=\"https://example.com/\">link</a>", html);
            Assert.Contains("<ul><li>um</li><li>dois</li></ul>", html);
            Assert.Contains("<blockquote", html);
        });
    }

    [Fact]
    public void UnsafeContentIsDropped()
    {
        Sta.Run(() =>
        {
            var doc = FlowDocumentHtml.FromHtml("<p>a<script>alert(1)</script><a href=\"javascript:alert(1)\">x</a></p>");
            var html = FlowDocumentHtml.ToHtml(doc);
            Assert.DoesNotContain("script", html);
            Assert.DoesNotContain("javascript:", html);
        });
    }

    [Fact]
    public void PlainTextIsEncoded()
    {
        Sta.Run(() =>
        {
            var html = FlowDocumentHtml.ToHtml(FlowDocumentHtml.FromPlainText("1 < 2 & 3\nnova linha\n\nparágrafo"));
            Assert.Contains("1 &lt; 2 &amp; 3<br>nova linha", html);
            Assert.Contains("<p style=\"margin:0 0 8px 0\">parágrafo</p>", html);
        });
    }
}

public class AccessibilityTextTests
{
    [Fact]
    public void MessageRow_StatesReadStateInText()
    {
        var unread = new MessageItemViewModel(new Message { Subject = "Oi", FromAddress = "a@example.com", IsRead = false, HasAttachments = true, Date = DateTimeOffset.Now });
        Assert.StartsWith("Não lida", unread.AccessibleName);
        Assert.Contains("com anexo", unread.AccessibleName);
        var read = new MessageItemViewModel(new Message { Subject = "", FromAddress = "a@example.com", IsRead = true, IsFlagged = true, Date = DateTimeOffset.Now });
        Assert.StartsWith("Lida, sinalizada", read.AccessibleName);
        Assert.Contains("(sem assunto)", read.AccessibleName);
    }
}

/// <summary>Every window and control can be created (XAML parses, resources resolve) and labels are wired for screen readers.</summary>
public class XamlSmokeTests
{
    private static void EnsureApplication()
    {
        if (Application.Current is null)
        {
            var app = new SwiftMail.App.App();
            app.InitializeComponent();
        }
    }

    [Fact]
    public void ComposeWindow_LoadsWithLabelledFields()
    {
        Sta.Run(() =>
        {
            EnsureApplication();
            var ui = new NullUi();
            var vm = new ComposeViewModel(new Draft { To = "a@example.com", Subject = "s", Body = "b" }, new[] { new Account { Id = 1, EmailAddress = "eu@example.org", DisplayName = "Eu" } },
                null!, null!, ui, new Announcer());
            var w = new SwiftMail.App.Views.ComposeWindow(vm);
            foreach (var name in new[] { "FromBox", "ToBox", "CcBox", "BccBox", "SubjectBox", "PlainBody" })
            {
                var element = (DependencyObject)w.FindName(name);
                Assert.False(string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(element)), $"{name} sem nome acessível");
            }
            // Closing an untouched message must close the window (regression: Close() re-entered during Closing and crashed).
            var closed = false;
            w.Closed += (_, _) => closed = true;
            w.ShowActivated = false;
            w.Show();
            w.Close();
            Pump();
            Assert.True(closed, "A janela de composição não fechou");
        });
    }

    [Fact]
    public async Task SettingsWindow_Loads()
    {
        await using var t = await TestDatabase.CreateAsync();
        var settings = new AppSettingsService(new SettingsStore(t.Db));
        await settings.LoadAsync();
        var store = new SwiftMail.Infrastructure.OAuth.OAuthClientConfigStore(t.Paths, new SettingsStore(t.Db), new SecretStore(t.Db, new TestSecretProtector()));
        Sta.Run(() =>
        {
            EnsureApplication();
            var vm = new SettingsViewModel(settings, store, new ShortcutService(settings));
            var w = new SwiftMail.App.Views.SettingsWindow(vm);
            Assert.Equal(ShortcutService.Definitions.Count, vm.Shortcuts.Count);
            w.Close();
        });
    }

    /// <summary>Runs queued dispatcher work (e.g. a deferred Close) on the current STA thread.</summary>
    private static void Pump()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private sealed class NullUi : IUiService
    {
        public void ShowCompose(Draft draft) { }
        public Task<bool> ShowAccountEditorAsync(Account? account) => Task.FromResult(false);
        public void ShowAccounts() { }
        public void ShowSettings() { }
        public Folder? PickFolder(IReadOnlyList<Folder> folders, string title) => null;
        public bool Confirm(string message, string title = "SwiftMail") => false;
        public bool? AskYesNoCancel(string message, string title = "SwiftMail") => null;
        public void ShowError(string message, string title = "SwiftMail") { }
        public void ShowInfo(string message, string title = "SwiftMail") { }
        public string? SaveFile(string suggestedName, string filter) => null;
        public IReadOnlyList<string> OpenFiles(string filter, bool multiple) => Array.Empty<string>();
        public void OpenWithShell(string path) { }
        public Contact? EditContact(Contact contact) => null;
        public IReadOnlyList<Contact> PickContacts() => Array.Empty<Contact>();
        public void ShowAbout() { }
    }
}

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using SwiftMail.App.Helpers;
using SwiftMail.App.Services;
using SwiftMail.App.ViewModels;
using SwiftMail.Infrastructure.Email;

namespace SwiftMail.App.Views;

public partial class ComposeWindow : Window
{
    private readonly ComposeViewModel _vm;
    private readonly AddressAutocomplete[] _autocompletes;
    private bool _closingConfirmed;
    private bool _loadingRich;
    private bool _richDirty;

    public ComposeWindow(ComposeViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        _autocompletes = new[]
        {
            new AddressAutocomplete(ToBox, vm.SuggestAsync),
            new AddressAutocomplete(CcBox, vm.SuggestAsync),
            new AddressAutocomplete(BccBox, vm.SuggestAsync),
        };
        if (vm.IsHtml) LoadRichFromHtml(vm.Body);
        ApplyFormatVisibility();
        vm.SyncBodyRequested += (_, _) => SyncBody();
        vm.CloseRequested += (_, _) => { _closingConfirmed = true; Close(); };
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(vm.To)) ToBox.Focus();
            else if (string.IsNullOrWhiteSpace(vm.Subject)) SubjectBox.Focus();
            else FocusBody(start: true);
        };
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_autocompletes.Any(a => a.IsOpen) && e.Key is Key.Escape) return; // handled by the popup owner
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (_vm.SaveCommand.CanExecute(null)) _vm.SaveCommand.Execute(null);
        }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            Close();
        }
    }

    private void SyncBody()
    {
        if (_vm.IsHtml && _richDirty)
        {
            _vm.Body = FlowDocumentHtml.ToHtml(RichBody.Document);
            _richDirty = false;
        }
    }

    private void LoadRichFromHtml(string html)
    {
        _loadingRich = true;
        RichBody.Document = string.IsNullOrWhiteSpace(html) ? new FlowDocument(new Paragraph()) : FlowDocumentHtml.FromHtml(html);
        RichBody.Document.FontFamily = RichBody.FontFamily;
        RichBody.Document.FontSize = RichBody.FontSize;
        _loadingRich = false;
        _richDirty = false;
    }

    private void RichBody_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingRich) return;
        _richDirty = true;
        _vm.Body = FlowDocumentHtml.ToHtml(RichBody.Document);
        _richDirty = false;
    }

    private bool _switchingFormat;

    private void FormatBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _switchingFormat) return;
        var toHtml = FormatBox.SelectedIndex == 1;
        if (toHtml && RichBody.Visibility != Visibility.Visible)
        {
            _loadingRich = true;
            RichBody.Document = FlowDocumentHtml.FromPlainText(PlainBody.Text);
            RichBody.Document.FontFamily = RichBody.FontFamily;
            RichBody.Document.FontSize = RichBody.FontSize;
            _loadingRich = false;
            _vm.IsHtml = true;
            _vm.Body = FlowDocumentHtml.ToHtml(RichBody.Document);
        }
        else if (!toHtml && RichBody.Visibility == Visibility.Visible)
        {
            var answer = MessageBox.Show(this, "Converter para texto simples remove a formatação (negrito, listas, links). Continuar?", "Formato",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                _switchingFormat = true;
                FormatBox.SelectedIndex = 1;
                _switchingFormat = false;
                return;
            }
            var text = new TextRange(RichBody.Document.ContentStart, RichBody.Document.ContentEnd).Text.TrimEnd();
            _vm.IsHtml = false;
            _vm.Body = text;
        }
        ApplyFormatVisibility();
        ((App)Application.Current).Announcer.Announce(_vm.IsHtml ? "Formato: formatado (HTML)." : "Formato: texto simples.");
    }

    private void ApplyFormatVisibility()
    {
        RichBody.Visibility = _vm.IsHtml ? Visibility.Visible : Visibility.Collapsed;
        PlainBody.Visibility = _vm.IsHtml ? Visibility.Collapsed : Visibility.Visible;
        BodyLabel.Target = _vm.IsHtml ? RichBody : PlainBody;
    }

    private void FocusBody(bool start)
    {
        if (_vm.IsHtml)
        {
            RichBody.Focus();
            if (start) RichBody.CaretPosition = RichBody.Document.ContentStart;
        }
        else
        {
            PlainBody.Focus();
            if (start) PlainBody.CaretIndex = 0;
        }
    }

    private void InsertLink_Click(object sender, RoutedEventArgs e)
    {
        var url = InputDialog.Ask(this, "Inserir link", "Endereço do link (https://… ou mailto:…):", "https://");
        if (url is null) return;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto"))
        {
            MessageBox.Show(this, "Endereço inválido. Use um link http, https ou mailto.", "Inserir link", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var selection = RichBody.Selection;
        var text = selection.IsEmpty ? uri.AbsoluteUri : selection.Text;
        selection.Text = "";
        var link = new Hyperlink(new Run(text), selection.Start) { NavigateUri = uri };
        RichBody.CaretPosition = link.ElementEnd;
        RichBody.Focus();
    }

    private void AttachmentList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && AttachmentList.SelectedItem is ComposeAttachment a && _vm.RemoveAttachmentCommand.CanExecute(a))
        {
            _vm.RemoveAttachmentCommand.Execute(a);
            e.Handled = true;
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closingConfirmed) { _vm.StopAutosave(); return; }
        e.Cancel = true;
        SyncBody();
        bool close;
        try { close = await _vm.ConfirmCloseAsync(); }
        catch (Exception ex)
        {
            _vm.Status = "Não foi possível salvar o rascunho: " + ex.Message;
            return;
        }
        if (!close) return;
        _closingConfirmed = true;
        // Close() may not be called while this Closing event is still running (the confirmation can finish synchronously):
        // run it after the current close attempt has been cancelled and unwound.
        Dispatcher.BeginInvoke(Close, System.Windows.Threading.DispatcherPriority.Normal);
    }
}

/// <summary>
/// Recipient autocomplete for a comma-separated address field: suggestions from the address book and frequent correspondents,
/// shown in a popup list navigable with the arrow keys; selection is announced to screen readers.
/// </summary>
internal sealed class AddressAutocomplete
{
    private readonly TextBox _box;
    private readonly Func<string, Task<IReadOnlyList<SwiftMail.Core.Entities.Contact>>> _suggest;
    private readonly Popup _popup;
    private readonly ListBox _list;
    private CancellationTokenSource? _cts;
    private bool _inserting;

    public AddressAutocomplete(TextBox box, Func<string, Task<IReadOnlyList<SwiftMail.Core.Entities.Contact>>> suggest)
    {
        _box = box;
        _suggest = suggest;
        _list = new ListBox { MaxHeight = 200, MinWidth = 280 };
        System.Windows.Automation.AutomationProperties.SetName(_list, "Sugestões de destinatários");
        _popup = new Popup { PlacementTarget = box, Placement = PlacementMode.Bottom, StaysOpen = false, Child = new Border { BorderThickness = new Thickness(1), BorderBrush = SystemColors.ActiveBorderBrush, Child = _list } };
        box.TextChanged += async (_, _) => await OnTextChangedAsync();
        box.PreviewKeyDown += OnKeyDown;
        box.LostKeyboardFocus += (_, e) => { if (e.NewFocus is not DependencyObject d || !IsInPopup(d)) _popup.IsOpen = false; };
        _list.MouseUp += (_, _) => Accept();
        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is not null && _popup.IsOpen)
                ((App)Application.Current).Announcer.Announce(_list.SelectedItem.ToString()!);
        };
    }

    public bool IsOpen => _popup.IsOpen;

    private bool IsInPopup(DependencyObject d)
    {
        for (var cur = d; cur is not null; cur = System.Windows.Media.VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur))
            if (cur == _list) return true;
        return false;
    }

    private string CurrentToken()
    {
        var text = _box.Text[..Math.Min(_box.CaretIndex, _box.Text.Length)];
        var start = text.LastIndexOfAny(new[] { ',', ';' }) + 1;
        return text[start..].Trim();
    }

    private async Task OnTextChangedAsync()
    {
        if (_inserting) return;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        var token = CurrentToken();
        if (token.Length < 2) { _popup.IsOpen = false; return; }
        try
        {
            await Task.Delay(120, cts.Token);
            var items = await _suggest(token);
            if (cts.IsCancellationRequested) return;
            _list.ItemsSource = items;
            _popup.IsOpen = items.Count > 0 && _box.IsKeyboardFocused;
            if (_popup.IsOpen)
                ((App)Application.Current).Announcer.Announce($"{items.Count} sugestão(ões). Use seta para baixo para escolher.");
        }
        catch (OperationCanceledException) { }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (!_popup.IsOpen) return;
        switch (e.Key)
        {
            case Key.Down:
                _list.SelectedIndex = Math.Min(_list.SelectedIndex + 1, _list.Items.Count - 1);
                _list.ScrollIntoView(_list.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up:
                _list.SelectedIndex = Math.Max(_list.SelectedIndex - 1, 0);
                _list.ScrollIntoView(_list.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter or Key.Tab when _list.SelectedItem is not null && Keyboard.Modifiers == ModifierKeys.None:
                Accept();
                e.Handled = true;
                break;
            case Key.Escape:
                _popup.IsOpen = false;
                e.Handled = true;
                break;
        }
    }

    private void Accept()
    {
        if (_list.SelectedItem is not { } item) return;
        var caret = Math.Min(_box.CaretIndex, _box.Text.Length);
        var before = _box.Text[..caret];
        var after = _box.Text[caret..];
        var start = before.LastIndexOfAny(new[] { ',', ';' }) + 1;
        var nextSep = after.IndexOfAny(new[] { ',', ';' });
        var rest = nextSep >= 0 ? after[nextSep..] : "";
        var prefix = before[..start];
        var inserted = (prefix.Length > 0 ? prefix.TrimEnd() + " " : "") + item + ", ";
        _inserting = true;
        _box.Text = inserted + rest.TrimStart(',', ';', ' ');
        _box.CaretIndex = inserted.Length;
        _inserting = false;
        _popup.IsOpen = false;
        ((App)Application.Current).Announcer.Announce($"{item} adicionado.");
    }
}

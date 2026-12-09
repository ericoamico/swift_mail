using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SwiftMail.App.Services;
using SwiftMail.App.ViewModels;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ShortcutService _shortcuts;
    private readonly IAppSettingsService _settings;
    private bool _exiting;
    private bool _trayHintShown;

    public MainWindow(MainViewModel vm, ShortcutService shortcuts, Announcer announcer, IAppSettingsService settings)
    {
        InitializeComponent();
        _vm = vm;
        _shortcuts = shortcuts;
        _settings = settings;
        DataContext = vm;
        announcer.Attach(LiveRegion);
        FolderColumn.Width = new GridLength(Math.Clamp(settings.Current.FolderPaneWidth, 140, 600));

        vm.FocusReaderRequested += (_, _) => Reader.FocusContent();
        vm.SelectionRestoreRequested += (_, _) => Dispatcher.BeginInvoke(FocusSelectedMessage, System.Windows.Threading.DispatcherPriority.Background);
        vm.OpenMessageWindowRequested += (_, _) => new MessageWindow(vm) { Owner = this }.ShowDialog();
        vm.PropertyChanged += OnVmPropertyChanged;
        settings.Changed += (_, _) => Dispatcher.BeginInvoke(() => { BuildInputBindings(); vm.ReadingPane = settings.Current.ReadingPane; });
        Reader.EscapePressed += (_, _) => FocusSelectedMessage();
        ContactsPanel.EscapePressed += (_, _) => { vm.CurrentView = MainView.Mail; FocusSelectedMessage(); };

        BuildInputBindings();
        ApplyReadingPaneLayout();
        PreviewKeyDown += Window_PreviewKeyDown;
        Loaded += async (_, _) =>
        {
            await vm.InitializeAsync();
            NavTree.Focus();
        };
        MenuInstall.Visibility = WindowsIntegration.IsInstalledCopy ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ReadingPane)) ApplyReadingPaneLayout();
        if (e.PropertyName == nameof(MainViewModel.CurrentView) && _vm.IsContactsView) Dispatcher.BeginInvoke(ContactsPanel.FocusSearch, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Keyboard shortcuts come from <see cref="ShortcutService"/> so they can be reconfigured.</summary>
    private void BuildInputBindings()
    {
        InputBindings.Clear();
        void Bind(string command, ICommand target, object? parameter = null, MenuItem? menu = null)
        {
            var gesture = _shortcuts.GetGesture(command);
            if (gesture is null) return;
            InputBindings.Add(new KeyBinding(target, gesture) { CommandParameter = parameter });
            if (menu is not null) menu.InputGestureText = _shortcuts.GetGestureText(command);
        }
        Bind("GoInbox", _vm.GoSpecialCommand, SpecialFolder.Inbox, MenuGoInbox);
        Bind("GoSent", _vm.GoSpecialCommand, SpecialFolder.Sent, MenuGoSent);
        Bind("GoDrafts", _vm.GoSpecialCommand, SpecialFolder.Drafts, MenuGoDrafts);
        Bind("GoArchive", _vm.GoSpecialCommand, SpecialFolder.Archive, MenuGoArchive);
        Bind("GoContacts", _vm.GoContactsCommand, null, MenuGoContacts);
        Bind("NewMessage", _vm.NewMessageCommand);
        Bind("Reply", _vm.ReplyCommand, null, MenuReply);
        Bind("ReplyAll", _vm.ReplyAllCommand, null, MenuReplyAll);
        Bind("Forward", _vm.ForwardCommand, null, MenuForward);
        Bind("Archive", _vm.ArchiveCommand, null, MenuArchive);
        Bind("Sync", _vm.SyncCommand, null, MenuSync);
        Bind("ToggleRead", _vm.ToggleReadCommand, null, MenuToggleRead);
        Bind("ToggleFlag", _vm.ToggleFlagCommand, null, MenuToggleFlag);
        Bind("Move", _vm.MoveCommand, null, MenuMove);
        Bind("Search", new RelayCommand(FocusSearch), null, MenuSearch);
        Bind("FocusFolders", new RelayCommand(() => FocusFolders_Click(this, new RoutedEventArgs())), null, MenuFocusFolders);
        Bind("FocusList", new RelayCommand(FocusSelectedMessage), null, MenuFocusList);
    }

    private void ApplyReadingPaneLayout()
    {
        var pane = _vm.ReadingPane;
        Reader.Visibility = ReaderSplitter.Visibility = pane == ReadingPanePosition.Hidden ? Visibility.Collapsed : Visibility.Visible;
        if (pane == ReadingPanePosition.Bottom)
        {
            ListColumn.Width = new GridLength(1, GridUnitType.Star);
            ReaderSplitColumn.Width = new GridLength(0);
            ReaderColumn.Width = new GridLength(0);
            ListRow.Height = new GridLength(Math.Clamp(_settings.Current.MessageListSize, 120, 900));
            ReaderSplitRow.Height = GridLength.Auto;
            ReaderRow.Height = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(ReaderSplitter, 0); Grid.SetRow(ReaderSplitter, 1);
            Grid.SetColumn(Reader, 0); Grid.SetRow(Reader, 2);
            ReaderSplitter.Width = double.NaN; ReaderSplitter.Height = 5;
            ReaderSplitter.ResizeDirection = GridResizeDirection.Rows;
        }
        else
        {
            ListRow.Height = new GridLength(1, GridUnitType.Star);
            ReaderSplitRow.Height = new GridLength(0);
            ReaderRow.Height = new GridLength(0);
            ListColumn.Width = pane == ReadingPanePosition.Hidden ? new GridLength(1, GridUnitType.Star) : new GridLength(Math.Clamp(_settings.Current.MessageListSize, 200, 1200));
            ReaderSplitColumn.Width = GridLength.Auto;
            ReaderColumn.Width = pane == ReadingPanePosition.Hidden ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(ReaderSplitter, 1); Grid.SetRow(ReaderSplitter, 0);
            Grid.SetColumn(Reader, 2); Grid.SetRow(Reader, 0);
            ReaderSplitter.Width = 5; ReaderSplitter.Height = double.NaN;
            ReaderSplitter.ResizeDirection = GridResizeDirection.Columns;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            Shortcuts_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.F6 && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
        {
            CycleArea(backwards: Keyboard.Modifiers == ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            var focused = Keyboard.FocusedElement as DependencyObject;
            if (_vm.IsContactsView)
            {
                _vm.CurrentView = MainView.Mail;
                FocusSelectedMessage();
                e.Handled = true;
            }
            else if (focused is not null && IsDescendant(SearchBox.Parent as DependencyObject ?? SearchBox, focused) || focused == SearchBox)
            {
                _vm.ClearSearchCommand.Execute(null);
                FocusSelectedMessage();
                e.Handled = true;
            }
        }
    }

    /// <summary>F6 / Shift+F6: moves between the main areas (search, folders, message list or contacts, reader), like Outlook.</summary>
    private void CycleArea(bool backwards)
    {
        var areas = new List<(FrameworkElement Root, Action Focus, string Name)>
        {
            (NavTree, () => FocusFolders_Click(this, new RoutedEventArgs()), "Pastas"),
        };
        if (_vm.IsContactsView) areas.Add((ContactsPanel, () => ContactsPanel.FocusSearch(), "Contatos"));
        else
        {
            areas.Add((MessageList, FocusSelectedMessage, "Lista de mensagens"));
            if (Reader.IsVisible && Reader.ActualWidth > 0 && Reader.ActualHeight > 0) areas.Add((Reader, () => Reader.FocusContent(), "Leitura"));
        }
        areas.Add((SearchBox, FocusSearch, "Pesquisa"));

        var focused = Keyboard.FocusedElement as DependencyObject;
        var current = focused is null ? -1 : areas.FindIndex(a => IsDescendant(a.Root, focused));
        var next = current < 0 ? (backwards ? areas.Count - 1 : 0) : (current + (backwards ? areas.Count - 1 : 1)) % areas.Count;
        areas[next].Focus();
    }

    private static bool IsDescendant(DependencyObject ancestor, DependencyObject node)
    {
        for (var n = node; n is not null; n = System.Windows.Media.VisualTreeHelper.GetParent(n) ?? LogicalTreeHelper.GetParent(n))
            if (n == ancestor) return true;
        return false;
    }

    private void NavTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is NavItemViewModel item) _vm.SelectedNav = item;
    }

    private void NavTree_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            FocusSelectedMessage();
            e.Handled = true;
        }
    }

    private void MessageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => _vm.SelectedMessages = MessageList.SelectedItems.Cast<MessageItemViewModel>().ToList();

    private async void MessageList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                await _vm.OpenSelectedAsync();
                break;
            case Key.Delete:
                e.Handled = true;
                if (_vm.DeleteCommand.CanExecute(null)) _vm.DeleteCommand.Execute(null);
                break;
        }
    }

    private async void MessageList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await _vm.OpenSelectedAsync();

    /// <summary>Returns focus to the selected row so screen readers resume exactly where the user was.</summary>
    private void FocusSelectedMessage()
    {
        if (!_vm.IsMailView) return;
        var item = _vm.SelectedMessage ?? _vm.Messages.FirstOrDefault();
        if (item is null) { MessageList.Focus(); return; }
        MessageList.ScrollIntoView(item);
        MessageList.UpdateLayout();
        if (MessageList.ItemContainerGenerator.ContainerFromItem(item) is ListViewItem container) container.Focus();
        else MessageList.Focus();
    }

    private void FocusSearch()
    {
        _vm.CurrentView = MainView.Mail;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vm.SearchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void FocusSearch_Click(object sender, RoutedEventArgs e) => FocusSearch();

    private void FocusFolders_Click(object sender, RoutedEventArgs e)
    {
        if (NavTree.ItemContainerGenerator.ContainerFromItem(NavTree.SelectedItem) is TreeViewItem tvi) tvi.Focus();
        else NavTree.Focus();
    }

    private void FocusList_Click(object sender, RoutedEventArgs e) => FocusSelectedMessage();

    private void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        var lines = ShortcutService.Definitions.Select(d => $"{_shortcuts.GetGestureText(d.Command),-16}  {d.Description}");
        lines = lines.Append($"{"F6 / Shift+F6",-16}  Alternar entre pesquisa, pastas, lista e leitura").Append($"{"F1",-16}  Esta lista de atalhos");
        MessageBox.Show(this, string.Join(Environment.NewLine, lines) + Environment.NewLine + Environment.NewLine +
                              "Os atalhos podem ser alterados em Ferramentas > Configurações > Atalhos.", "Atalhos de teclado");
    }

    private void CheckUpdates_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).CheckForUpdatesInteractive();
    private void Install_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).InstallInteractive();
    private void About_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowAbout();
    private void Exit_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).ExitApplication();

    public void ForceClose()
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _settings.Current.FolderPaneWidth = FolderColumn.ActualWidth;
        _settings.Current.MessageListSize = _vm.ReadingPane == ReadingPanePosition.Bottom ? ListRow.ActualHeight : ListColumn.ActualWidth;
        _ = _settings.SaveAsync();
        if (!_exiting && _settings.Current.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                ((App)Application.Current).Notifications.NotifyInfo("SwiftMail continua em execução",
                    "As contas continuam sincronizando. Use o ícone na área de notificação para abrir ou sair.");
            }
            return;
        }
        base.OnClosing(e);
    }

    public void BringToFront()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }
}

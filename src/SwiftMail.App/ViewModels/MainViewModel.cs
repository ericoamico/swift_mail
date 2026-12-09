using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SwiftMail.App.Services;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure;
using SwiftMail.Infrastructure.Email;
using SwiftMail.Infrastructure.Persistence;

namespace SwiftMail.App.ViewModels;

public enum MainView { Mail, Contacts }

public sealed class MainViewModel : ViewModelBase
{
    private const int PageSize = 200;

    private readonly IAccountService _accounts;
    private readonly IFolderRepository _folders;
    private readonly IMessageRepository _messageRepo;
    private readonly IMessageService _messages;
    private readonly IComposeService _compose;
    private readonly ISyncService _sync;
    private readonly ISearchService _search;
    private readonly IContactService _contacts;
    private readonly IAppSettingsService _settings;
    private readonly IUiService _ui;
    private readonly Announcer _announcer;
    private readonly SqliteDatabase _db;
    private readonly AppPaths _paths;
    private readonly DispatcherTimer _markReadTimer;
    private readonly DispatcherTimer _refreshTimer;
    private readonly HashSet<long> _foldersToRefresh = new();
    private CancellationTokenSource? _readerCts;
    private CancellationTokenSource? _searchCts;
    private NavItemViewModel? _selectedNav;
    private MessageItemViewModel? _selectedMessage;
    private IReadOnlyList<MessageItemViewModel> _selectedMessages = Array.Empty<MessageItemViewModel>();
    private bool _isListLoading;
    private string _listStatus = "";
    private string _statusText = "Pronto.";
    private string _listTitle = "";
    private bool _canLoadMore;
    private bool _isSearchMode;
    private bool _filtersVisible;
    private string _searchStatus = "";
    private MainView _currentView = MainView.Mail;
    private ReadingPanePosition _readingPane;
    private int _loadedCount;
    private bool _isSearching;

    public MainViewModel(IAccountService accounts, IFolderRepository folders, IMessageRepository messageRepo, IMessageService messages, IComposeService compose,
        ISyncService sync, ISearchService search, IContactService contacts, IAppSettingsService settings, IUiService ui, Announcer announcer,
        SqliteDatabase db, AppPaths paths, ContactsViewModel contactsVm)
    {
        _accounts = accounts;
        _folders = folders;
        _messageRepo = messageRepo;
        _messages = messages;
        _compose = compose;
        _sync = sync;
        _search = search;
        _contacts = contacts;
        _settings = settings;
        _ui = ui;
        _announcer = announcer;
        _db = db;
        _paths = paths;
        Contacts = contactsVm;
        Search = new SearchFiltersViewModel();
        _readingPane = settings.Current.ReadingPane;

        _markReadTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _markReadTimer.Tick += async (_, _) => { _markReadTimer.Stop(); await MarkCurrentAsReadAsync(); };
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _refreshTimer.Tick += async (_, _) => { _refreshTimer.Stop(); await ApplyPendingRefreshAsync(); };

        _sync.FolderChanged += (_, e) => Application.Current.Dispatcher.BeginInvoke(() => QueueRefresh(e));
        _sync.AccountStatusChanged += (_, s) => Application.Current.Dispatcher.BeginInvoke(() => OnAccountStatus(s));
        _accounts.AccountsChanged += async (_, _) => await Application.Current.Dispatcher.InvokeAsync(LoadNavigationAsync).Task.Unwrap();

        NewMessageCommand = new AsyncRelayCommand(() => ComposeAsync(ComposeMode.New));
        ReplyCommand = new AsyncRelayCommand(() => ComposeAsync(ComposeMode.Reply), () => SelectedMessage is not null);
        ReplyAllCommand = new AsyncRelayCommand(() => ComposeAsync(ComposeMode.ReplyAll), () => SelectedMessage is not null);
        ForwardCommand = new AsyncRelayCommand(() => ComposeAsync(ComposeMode.Forward), () => SelectedMessage is not null);
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, HasSelection);
        ArchiveCommand = new AsyncRelayCommand(ArchiveAsync, HasSelection);
        MoveCommand = new AsyncRelayCommand(MoveAsync, HasSelection);
        ToggleReadCommand = new AsyncRelayCommand(ToggleReadAsync, HasSelection);
        MarkReadCommand = new AsyncRelayCommand(() => SetReadAsync(true), HasSelection);
        MarkUnreadCommand = new AsyncRelayCommand(() => SetReadAsync(false), HasSelection);
        ToggleFlagCommand = new AsyncRelayCommand(ToggleFlagAsync, HasSelection);
        SyncCommand = new AsyncRelayCommand(SyncCurrentAsync);
        SyncAllCommand = new AsyncRelayCommand(SyncAllAsync);
        GoSpecialCommand = new AsyncRelayCommand(p => GoSpecialAsync((SpecialFolder)p!));
        GoContactsCommand = new RelayCommand(() => CurrentView = MainView.Contacts);
        GoMailCommand = new RelayCommand(() => CurrentView = MainView.Mail);
        SearchCommand = new AsyncRelayCommand(RunSearchAsync);
        ClearSearchCommand = new AsyncRelayCommand(ClearSearchAsync);
        ToggleFiltersCommand = new RelayCommand(() => FiltersVisible = !FiltersVisible);
        LoadMoreCommand = new AsyncRelayCommand(LoadMoreAsync, () => CanLoadMore);
        AddAccountCommand = new AsyncRelayCommand(async () => { if (await _ui.ShowAccountEditorAsync(null)) await LoadNavigationAsync(); });
        ManageAccountsCommand = new RelayCommand(() => _ui.ShowAccounts());
        SettingsCommand = new RelayCommand(() => _ui.ShowSettings());
        BackupCommand = new AsyncRelayCommand(BackupAsync);
        OpenDataFolderCommand = new RelayCommand(() => _ui.OpenWithShell(_paths.DataDirectory));
        OpenLogsCommand = new RelayCommand(() => _ui.OpenWithShell(_paths.LogsDirectory));
        LoadRemoteImagesCommand = new AsyncRelayCommand(() => LoadReaderAsync(true));
        TrustSenderCommand = new AsyncRelayCommand(TrustSenderAsync, () => Reader.HasMessage);
        ToggleReaderViewCommand = new RelayCommand(() => Reader.ShowPlainText = !Reader.ShowPlainText, () => Reader.HasMessage);
        OpenAttachmentCommand = new AsyncRelayCommand(p => OpenAttachmentAsync(p as AttachmentItemViewModel), p => p is AttachmentItemViewModel);
        SaveAttachmentCommand = new AsyncRelayCommand(p => SaveAttachmentAsync(p as AttachmentItemViewModel), p => p is AttachmentItemViewModel);
        SaveSenderContactCommand = new AsyncRelayCommand(SaveSenderAsContactAsync, () => SelectedMessage is not null);
        SetReadingPaneCommand = new AsyncRelayCommand(async p => { ReadingPane = (ReadingPanePosition)p!; _settings.Current.ReadingPane = ReadingPane; await _settings.SaveAsync(); });
        EditDraftCommand = new AsyncRelayCommand(() => ComposeAsync(ComposeMode.EditDraft), () => SelectedMessage?.Message.IsDraft == true || CurrentFolder?.SpecialUse == SpecialFolder.Drafts);
    }

    // ----- State -----

    public ObservableCollection<NavItemViewModel> NavItems { get; } = new();
    public ObservableCollection<MessageItemViewModel> Messages { get; } = new();
    public ReaderViewModel Reader { get; } = new();
    public ContactsViewModel Contacts { get; }
    public SearchFiltersViewModel Search { get; }
    public ObservableCollection<Account> AccountList { get; } = new();

    public NavItemViewModel? SelectedNav
    {
        get => _selectedNav;
        set
        {
            if (!Set(ref _selectedNav, value) || value is null) return;
            if (value.Kind == NavKind.Contacts) { CurrentView = MainView.Contacts; return; }
            CurrentView = MainView.Mail;
            _ = OpenNavAsync(value);
        }
    }

    public Folder? CurrentFolder => _selectedNav?.Kind == NavKind.Folder ? _selectedNav.Folder : null;

    public MessageItemViewModel? SelectedMessage
    {
        get => _selectedMessage;
        set
        {
            if (!Set(ref _selectedMessage, value)) return;
            _markReadTimer.Stop();
            if (ReadingPane != ReadingPanePosition.Hidden) _ = LoadReaderAsync(false);
            else Reader.Content = null;
        }
    }

    public IReadOnlyList<MessageItemViewModel> SelectedMessages
    {
        get => _selectedMessages;
        set => _selectedMessages = value ?? Array.Empty<MessageItemViewModel>();
    }

    public bool IsListLoading { get => _isListLoading; set { if (Set(ref _isListLoading, value)) OnPropertyChanged(nameof(ShowListStatus)); } }
    public string ListStatus { get => _listStatus; set { if (Set(ref _listStatus, value)) OnPropertyChanged(nameof(ShowListStatus)); } }
    public bool ShowListStatus => IsListLoading || !string.IsNullOrEmpty(ListStatus);
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public string ListTitle { get => _listTitle; set => Set(ref _listTitle, value); }
    public bool CanLoadMore { get => _canLoadMore; set => Set(ref _canLoadMore, value); }
    public bool IsSearchMode { get => _isSearchMode; set => Set(ref _isSearchMode, value); }
    public bool FiltersVisible { get => _filtersVisible; set => Set(ref _filtersVisible, value); }
    public string SearchStatus { get => _searchStatus; set => Set(ref _searchStatus, value); }
    public bool IsSearching { get => _isSearching; set => Set(ref _isSearching, value); }

    public MainView CurrentView
    {
        get => _currentView;
        set
        {
            if (!Set(ref _currentView, value)) return;
            OnPropertyChanged(nameof(IsMailView));
            OnPropertyChanged(nameof(IsContactsView));
            if (value == MainView.Contacts) _ = Contacts.LoadAsync();
            _announcer.Announce(value == MainView.Contacts ? "Catálogo de endereços" : ListTitle);
        }
    }

    public bool IsMailView => CurrentView == MainView.Mail;
    public bool IsContactsView => CurrentView == MainView.Contacts;

    public ReadingPanePosition ReadingPane
    {
        get => _readingPane;
        set { if (Set(ref _readingPane, value)) OnPropertyChanged(nameof(IsReadingPaneVisible)); }
    }

    public bool IsReadingPaneVisible => ReadingPane != ReadingPanePosition.Hidden;

    /// <summary>Raised when the view should move keyboard focus into the reader (Enter on the list).</summary>
    public event EventHandler? FocusReaderRequested;
    public event EventHandler? OpenMessageWindowRequested;

    // ----- Commands -----

    public ICommand NewMessageCommand { get; }
    public ICommand ReplyCommand { get; }
    public ICommand ReplyAllCommand { get; }
    public ICommand ForwardCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand ArchiveCommand { get; }
    public ICommand MoveCommand { get; }
    public ICommand ToggleReadCommand { get; }
    public ICommand MarkReadCommand { get; }
    public ICommand MarkUnreadCommand { get; }
    public ICommand ToggleFlagCommand { get; }
    public ICommand SyncCommand { get; }
    public ICommand SyncAllCommand { get; }
    public ICommand GoSpecialCommand { get; }
    public ICommand GoContactsCommand { get; }
    public ICommand GoMailCommand { get; }
    public ICommand SearchCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand ToggleFiltersCommand { get; }
    public ICommand LoadMoreCommand { get; }
    public ICommand AddAccountCommand { get; }
    public ICommand ManageAccountsCommand { get; }
    public ICommand SettingsCommand { get; }
    public ICommand BackupCommand { get; }
    public ICommand OpenDataFolderCommand { get; }
    public ICommand OpenLogsCommand { get; }
    public ICommand LoadRemoteImagesCommand { get; }
    public ICommand TrustSenderCommand { get; }
    public ICommand ToggleReaderViewCommand { get; }
    public ICommand OpenAttachmentCommand { get; }
    public ICommand SaveAttachmentCommand { get; }
    public ICommand SaveSenderContactCommand { get; }
    public ICommand SetReadingPaneCommand { get; }
    public ICommand EditDraftCommand { get; }

    private bool HasSelection() => SelectedMessages.Count > 0 || SelectedMessage is not null;

    private IReadOnlyList<MessageItemViewModel> Targets()
        => SelectedMessages.Count > 0 ? SelectedMessages : SelectedMessage is null ? Array.Empty<MessageItemViewModel>() : new[] { SelectedMessage };

    // ----- Navigation -----

    public async Task InitializeAsync()
    {
        Reader.ShowPlainText = _settings.Current.PreferPlainText;
        await LoadNavigationAsync();
        var inbox = FindFirst(n => n.Kind == NavKind.Folder && n.Folder!.SpecialUse == SpecialFolder.Inbox && n.Account?.IsDefault == true)
                    ?? FindFirst(n => n.Kind == NavKind.Folder && n.Folder!.SpecialUse == SpecialFolder.Inbox)
                    ?? FindFirst(n => n.Kind == NavKind.UnifiedInbox);
        if (inbox is not null) Select(inbox);
        else
        {
            ListTitle = "SwiftMail";
            ListStatus = AccountList.Count == 0 ? "Nenhuma conta configurada. Use Contas > Adicionar conta (ou pressione Ctrl+N após configurar)." : "Sincronizando pastas…";
        }
    }

    public async Task LoadNavigationAsync()
    {
        var selectedFolderId = CurrentFolder?.Id;
        var selectedKind = _selectedNav?.Kind;
        var expanded = new HashSet<string>(AllNodes(NavItems).Where(n => n.IsExpanded).Select(Key));
        var accounts = await _accounts.GetAccountsAsync();
        AccountList.Clear();
        foreach (var a in accounts) AccountList.Add(a);

        var items = new List<NavItemViewModel>();
        if (accounts.Count > 1)
        {
            var all = new NavItemViewModel { Kind = NavKind.AllAccounts, Label = "Todas as contas", IsExpanded = true };
            all.Children.Add(new NavItemViewModel { Kind = NavKind.UnifiedInbox, Label = "Caixa de entrada unificada" });
            items.Add(all);
        }
        foreach (var account in accounts)
        {
            var node = new NavItemViewModel { Kind = NavKind.Account, Account = account, Label = account.ToString(), IsExpanded = true };
            node.Status = StatusLabel(_sync.GetStatus(account.Id));
            var folders = await _folders.GetByAccountAsync(account.Id);
            BuildFolderTree(node, account, folders);
            node.UnreadCount = folders.Where(f => f.SpecialUse == SpecialFolder.Inbox).Sum(f => f.UnreadCount);
            items.Add(node);
        }
        items.Add(new NavItemViewModel { Kind = NavKind.Contacts, Label = "Catálogo de endereços" });

        foreach (var n in AllNodes(items))
            if (expanded.Contains(Key(n))) n.IsExpanded = true;
        var unified = FindIn(items, n => n.Kind == NavKind.UnifiedInbox);
        if (unified is not null)
            unified.UnreadCount = AllNodes(items).Where(n => n.Kind == NavKind.Folder && n.Folder!.SpecialUse == SpecialFolder.Inbox).Sum(n => n.UnreadCount);

        NavItems.Clear();
        foreach (var i in items) NavItems.Add(i);

        NavItemViewModel? reselect = selectedFolderId is long fid ? FindFirst(n => n.Kind == NavKind.Folder && n.Folder!.Id == fid)
            : selectedKind is NavKind k ? FindFirst(n => n.Kind == k) : null;
        if (reselect is not null)
        {
            _selectedNav = reselect;
            reselect.IsSelected = true;
            OnPropertyChanged(nameof(SelectedNav));
        }
    }

    private static string Key(NavItemViewModel n) => n.Kind == NavKind.Folder ? $"f{n.Folder!.Id}" : n.Kind == NavKind.Account ? $"a{n.Account!.Id}" : n.Kind.ToString();

    private static void BuildFolderTree(NavItemViewModel accountNode, Account account, IReadOnlyList<Folder> folders)
    {
        var nodes = folders.ToDictionary(f => f.FullName, f => new NavItemViewModel
        {
            Kind = NavKind.Folder,
            Account = account,
            Folder = f,
            Label = NavItemViewModel.FolderLabel(f),
            UnreadCount = f.SpecialUse is SpecialFolder.Trash or SpecialFolder.Junk or SpecialFolder.Sent or SpecialFolder.Drafts or SpecialFolder.All ? 0 : f.UnreadCount,
            SortKey = NavItemViewModel.FolderOrder(f),
        });
        foreach (var f in folders.OrderBy(NavItemViewModel.FolderOrder).ThenBy(f => f.FullName, StringComparer.CurrentCultureIgnoreCase))
        {
            var node = nodes[f.FullName];
            if (f.ParentFullName is not null && nodes.TryGetValue(f.ParentFullName, out var parent) && f.SpecialUse == SpecialFolder.None) parent.Children.Add(node);
            else accountNode.Children.Add(node);
        }
    }

    private static IEnumerable<NavItemViewModel> AllNodes(IEnumerable<NavItemViewModel> roots)
    {
        foreach (var r in roots)
        {
            yield return r;
            foreach (var c in AllNodes(r.Children)) yield return c;
        }
    }

    private static NavItemViewModel? FindIn(IEnumerable<NavItemViewModel> roots, Func<NavItemViewModel, bool> pred) => AllNodes(roots).FirstOrDefault(pred);
    private NavItemViewModel? FindFirst(Func<NavItemViewModel, bool> pred) => FindIn(NavItems, pred);

    public void Select(NavItemViewModel node)
    {
        foreach (var n in AllNodes(NavItems)) if (n != node) n.IsSelected = false;
        node.IsSelected = true;
        SelectedNav = node;
    }

    private async Task OpenNavAsync(NavItemViewModel nav)
    {
        if (IsSearchMode) { IsSearchMode = false; _searchCts?.Cancel(); }
        Messages.Clear();
        Reader.Content = null;
        _loadedCount = 0;
        ListTitle = nav.Kind switch
        {
            NavKind.Folder => $"{nav.Label} — {nav.Account}",
            NavKind.UnifiedInbox => "Caixa de entrada unificada",
            NavKind.Account => nav.Label,
            _ => nav.Label,
        };
        if (nav.Kind is NavKind.Account or NavKind.AllAccounts)
        {
            ListStatus = "Selecione uma pasta.";
            return;
        }
        await LoadPageAsync(reset: true);
        _announcer.Announce($"{ListTitle}, {Messages.Count} mensagens{(nav.UnreadCount > 0 ? $", {nav.UnreadCount} não lidas" : "")}");
        if (nav.Kind == NavKind.Folder && nav.Folder is { IsSelectable: true } folder)
        {
            // Refresh the opened folder in the background (also covers folders not part of the automatic sync).
            var state = await _folders.GetSyncStateAsync(folder.Id);
            if (state is null || folder.SpecialUse is SpecialFolder.All or SpecialFolder.Flagged || state.LastSyncAt < DateTimeOffset.UtcNow.AddMinutes(-2))
                _ = SyncFolderQuietlyAsync(folder.Id);
        }
    }

    private async Task SyncFolderQuietlyAsync(long folderId)
    {
        try { await _sync.SyncFolderAsync(folderId); }
        catch (MailException) { /* shown in account status */ }
    }

    private async Task<IReadOnlyList<Message>> QueryPageAsync(int offset, int limit = PageSize)
    {
        var nav = _selectedNav;
        if (nav is null) return Array.Empty<Message>();
        if (nav.Kind == NavKind.Folder) return await _messages.GetMessagesAsync(nav.Folder!.Id, offset, limit);
        if (nav.Kind == NavKind.UnifiedInbox)
        {
            var ids = AllNodes(NavItems).Where(n => n.Kind == NavKind.Folder && n.Folder!.SpecialUse == SpecialFolder.Inbox).Select(n => n.Folder!.Id).ToList();
            return await _messageRepo.GetByFoldersAsync(ids, offset, limit);
        }
        return Array.Empty<Message>();
    }

    private async Task LoadPageAsync(bool reset)
    {
        IsListLoading = true;
        ListStatus = "Carregando mensagens…";
        try
        {
            var selectedId = SelectedMessage?.Id;
            var page = await QueryPageAsync(reset ? 0 : _loadedCount);
            if (reset)
            {
                Messages.Clear();
                _loadedCount = 0;
            }
            var unified = _selectedNav?.Kind == NavKind.UnifiedInbox;
            foreach (var m in page)
                Messages.Add(new MessageItemViewModel(m, unified ? AccountList.FirstOrDefault(a => a.Id == m.AccountId)?.ToString() : null));
            _loadedCount += page.Count;
            var folder = CurrentFolder;
            var state = folder is null ? null : await _folders.GetSyncStateAsync(folder.Id);
            CanLoadMore = page.Count == PageSize || (folder is not null && state is not null && !state.ReachedBeginning);
            ListStatus = Messages.Count > 0 ? "" : folder is not null && state is null ? "Sincronizando esta pasta…" : "Nenhuma mensagem nesta pasta.";
            if (selectedId is long id && Messages.FirstOrDefault(x => x.Id == id) is { } again) SelectedMessage = again;
        }
        catch (Exception ex)
        {
            ListStatus = "Não foi possível carregar as mensagens: " + ex.Message;
        }
        finally
        {
            IsListLoading = false;
        }
    }

    private async Task LoadMoreAsync()
    {
        var before = Messages.Count;
        var page = await QueryPageAsync(_loadedCount);
        if (page.Count == 0 && CurrentFolder is { } folder)
        {
            StatusText = "Buscando mensagens mais antigas no servidor…";
            try
            {
                var n = await _sync.LoadOlderAsync(folder.Id, PageSize);
                StatusText = n == 0 ? "Não há mensagens mais antigas." : $"{n} mensagens antigas baixadas.";
            }
            catch (MailException ex)
            {
                StatusText = ex.Message;
                _announcer.Announce(ex.Message, true);
                return;
            }
        }
        await LoadPageAsync(reset: false);
        _announcer.Announce($"{Messages.Count - before} mensagens adicionadas à lista.");
    }

    private void QueueRefresh(FolderChangedEventArgs e)
    {
        if (e.FolderId is long id) _foldersToRefresh.Add(id);
        else _foldersToRefresh.Add(-e.AccountId);
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    private async Task ApplyPendingRefreshAsync()
    {
        var changed = _foldersToRefresh.ToList();
        _foldersToRefresh.Clear();
        if (changed.Any(c => c < 0)) await LoadNavigationAsync();
        else await RefreshCountsAsync();
        if (IsSearchMode) return;
        var current = CurrentFolder;
        var affectsList = (current is not null && changed.Contains(current.Id)) || _selectedNav?.Kind == NavKind.UnifiedInbox;
        if (affectsList) await RefreshListInPlaceAsync();
    }

    private async Task RefreshCountsAsync()
    {
        foreach (var node in AllNodes(NavItems).Where(n => n.Kind == NavKind.Folder).ToList())
        {
            var f = await _folders.GetAsync(node.Folder!.Id);
            if (f is null) continue;
            node.Folder = f;
            node.UnreadCount = f.SpecialUse is SpecialFolder.Trash or SpecialFolder.Junk or SpecialFolder.Sent or SpecialFolder.Drafts or SpecialFolder.All ? 0 : f.UnreadCount;
        }
        foreach (var acc in NavItems.Where(n => n.Kind == NavKind.Account))
            acc.UnreadCount = AllNodes(acc.Children).Where(n => n.Kind == NavKind.Folder && n.Folder!.SpecialUse == SpecialFolder.Inbox).Sum(n => n.UnreadCount);
        if (FindFirst(n => n.Kind == NavKind.UnifiedInbox) is { } unified)
            unified.UnreadCount = AllNodes(NavItems).Where(n => n.Kind == NavKind.Folder && n.Folder!.SpecialUse == SpecialFolder.Inbox).Sum(n => n.UnreadCount);
    }

    /// <summary>Incremental list update: keeps selection and scroll position, inserts new rows, removes deleted ones.</summary>
    private async Task RefreshListInPlaceAsync()
    {
        var fresh = (await QueryPageAsync(0, Math.Max(_loadedCount, PageSize))).ToList();
        var byId = fresh.ToDictionary(m => m.Id);
        for (var i = Messages.Count - 1; i >= 0; i--)
            if (!byId.ContainsKey(Messages[i].Id)) Messages.RemoveAt(i);
        var existing = Messages.ToDictionary(m => m.Id);
        var unified = _selectedNav?.Kind == NavKind.UnifiedInbox;
        for (var i = 0; i < fresh.Count; i++)
        {
            var m = fresh[i];
            if (existing.TryGetValue(m.Id, out var vm))
            {
                vm.Update(m);
                var idx = Messages.IndexOf(vm);
                if (idx != i && i < Messages.Count) Messages.Move(idx, i);
            }
            else
            {
                Messages.Insert(Math.Min(i, Messages.Count), new MessageItemViewModel(m, unified ? AccountList.FirstOrDefault(a => a.Id == m.AccountId)?.ToString() : null));
            }
        }
        _loadedCount = Messages.Count;
        ListStatus = Messages.Count > 0 ? "" : "Nenhuma mensagem nesta pasta.";
    }

    private Account? CurrentAccount()
    {
        var id = _selectedNav?.Account?.Id ?? SelectedMessage?.Message.AccountId;
        return AccountList.FirstOrDefault(a => a.Id == id) ?? AccountList.FirstOrDefault(a => a.IsDefault) ?? AccountList.FirstOrDefault();
    }

    private async Task GoSpecialAsync(SpecialFolder role)
    {
        CurrentView = MainView.Mail;
        var account = CurrentAccount();
        if (account is null) { _announcer.Announce("Nenhuma conta configurada.", true); return; }
        var node = FindFirst(n => n.Kind == NavKind.Folder && n.Account!.Id == account.Id && n.Folder!.SpecialUse == role)
                   ?? (role == SpecialFolder.Archive ? FindFirst(n => n.Kind == NavKind.Folder && n.Account!.Id == account.Id && n.Folder!.SpecialUse == SpecialFolder.All) : null);
        if (node is null)
        {
            _announcer.Announce($"A conta {account} não possui esta pasta.", true);
            return;
        }
        Select(node);
        await Task.CompletedTask;
    }

    // ----- Status -----

    private static string StatusLabel(AccountStatus s) => s.State switch
    {
        AccountConnectionState.Connecting => "conectando",
        AccountConnectionState.Syncing => "sincronizando",
        AccountConnectionState.Online => "conectada",
        AccountConnectionState.Offline => "sem conexão",
        AccountConnectionState.Error => "erro",
        AccountConnectionState.AuthenticationRequired => "requer nova autenticação",
        _ => "",
    };

    private void OnAccountStatus(AccountStatus s)
    {
        var node = NavItems.FirstOrDefault(n => n.Kind == NavKind.Account && n.Account!.Id == s.AccountId);
        if (node is not null) node.Status = StatusLabel(s);
        var account = AccountList.FirstOrDefault(a => a.Id == s.AccountId);
        StatusText = $"{account}: {s.Message}";
        if (s.State is AccountConnectionState.Error or AccountConnectionState.AuthenticationRequired)
            _announcer.Announce($"Problema na conta {account}: {s.Message}", true);
    }

    // ----- Reading -----

    public async Task LoadReaderAsync(bool allowRemoteImages)
    {
        _readerCts?.Cancel();
        var cts = _readerCts = new CancellationTokenSource();
        var item = SelectedMessage;
        if (item is null) { Reader.Content = null; return; }
        Reader.Error = null;
        Reader.IsLoading = true;
        try
        {
            await Task.Delay(allowRemoteImages ? 0 : 120, cts.Token); // debounce fast arrow navigation
            var content = await _messages.GetContentAsync(item.Id, allowRemoteImages, cts.Token);
            if (cts.IsCancellationRequested) return;
            Reader.Content = content;
            item.Update(content.Message);
            if (_settings.Current.MarkAsReadOnOpen && !content.Message.IsRead) _markReadTimer.Start();
        }
        catch (OperationCanceledException) { }
        catch (MailException ex)
        {
            if (cts.IsCancellationRequested) return;
            Reader.Content = null;
            Reader.Error = ex.Kind is MailErrorKind.Network or MailErrorKind.Dns or MailErrorKind.Timeout
                ? "Esta mensagem ainda não foi baixada e não há conexão com o servidor. Ela estará disponível offline após ser aberta com conexão."
                : ex.Message;
        }
        finally
        {
            if (!cts.IsCancellationRequested) Reader.IsLoading = false;
        }
    }

    /// <summary>Enter on the list: ensure the content is loaded, mark as read and move focus to the reader.</summary>
    public async Task OpenSelectedAsync()
    {
        if (SelectedMessage is null) return;
        if (SelectedMessage.Message.IsDraft || CurrentFolder?.SpecialUse == SpecialFolder.Drafts)
        {
            await ComposeAsync(ComposeMode.EditDraft);
            return;
        }
        if (!IsReadingPaneVisible)
        {
            await LoadReaderAsync(false);
            OpenMessageWindowRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (Reader.Content?.Message.Id != SelectedMessage.Id) await LoadReaderAsync(false);
        await MarkCurrentAsReadAsync();
        FocusReaderRequested?.Invoke(this, EventArgs.Empty);
    }

    private async Task MarkCurrentAsReadAsync()
    {
        var item = SelectedMessage;
        if (item is null || item.IsRead) return;
        item.SetRead(true);
        await _messages.SetReadAsync(new[] { item.Id }, true);
        await RefreshCountsAsync();
    }

    private async Task TrustSenderAsync()
    {
        var sender = Reader.Content?.Message.FromAddress;
        if (string.IsNullOrWhiteSpace(sender)) return;
        if (!_settings.Current.TrustedImageSenders.Contains(sender, StringComparer.OrdinalIgnoreCase))
        {
            _settings.Current.TrustedImageSenders.Add(sender);
            await _settings.SaveAsync();
        }
        await LoadReaderAsync(true);
        _announcer.Announce($"Imagens de {sender} serão sempre carregadas.");
    }

    private async Task OpenAttachmentAsync(AttachmentItemViewModel? att)
    {
        if (att is null) return;
        if (AttachmentPolicy.IsPotentiallyDangerous(att.FileName)
            && !_ui.Confirm($"O anexo \"{att.FileName}\" é de um tipo que pode executar programas ou alterar o sistema. Abra somente se confiar no remetente.\n\nDeseja abrir mesmo assim?", "Anexo potencialmente perigoso"))
            return;
        StatusText = $"Baixando {att.FileName}…";
        var path = await _messages.GetAttachmentFileAsync(att.Attachment.Id);
        StatusText = $"Abrindo {att.FileName}.";
        _ui.OpenWithShell(path);
    }

    private async Task SaveAttachmentAsync(AttachmentItemViewModel? att)
    {
        if (att is null) return;
        var target = _ui.SaveFile(att.FileName, "Todos os arquivos|*.*");
        if (target is null) return;
        StatusText = $"Salvando {att.FileName}…";
        await _messages.SaveAttachmentAsync(att.Attachment.Id, target);
        StatusText = $"Anexo salvo em {target}.";
        _announcer.Announce("Anexo salvo.");
    }

    private async Task SaveSenderAsContactAsync()
    {
        var m = SelectedMessage?.Message;
        if (m is null || string.IsNullOrWhiteSpace(m.FromAddress)) return;
        var contact = await _contacts.AddFromAddressAsync(m.FromName, m.FromAddress);
        var edited = _ui.EditContact(contact);
        if (edited is not null) await _contacts.SaveAsync(edited);
        _announcer.Announce($"{contact.Email} salvo no catálogo de endereços.");
    }

    // ----- Actions -----

    private async Task ComposeAsync(ComposeMode mode)
    {
        if (AccountList.Count == 0)
        {
            _ui.ShowInfo("Adicione uma conta de e-mail antes de escrever mensagens.");
            return;
        }
        var source = mode == ComposeMode.New ? null : SelectedMessage;
        if (mode != ComposeMode.New && source is null) return;
        StatusText = "Preparando mensagem…";
        var draft = await _compose.CreateDraftAsync(mode, source?.Id, CurrentAccount()?.Id);
        StatusText = "Pronto.";
        _ui.ShowCompose(draft);
    }

    private async Task DeleteAsync()
    {
        var targets = Targets().ToList();
        if (targets.Count == 0) return;
        var permanent = CurrentFolder?.SpecialUse == SpecialFolder.Trash;
        if (permanent && !_ui.Confirm($"Excluir permanentemente {targets.Count} mensagem(ns)? Esta ação não pode ser desfeita."))
            return;
        var nextIndex = Messages.IndexOf(targets[^1]) - targets.Count + 1;
        await _messages.DeleteAsync(targets.Select(t => t.Id).ToList());
        RemoveFromList(targets, nextIndex);
        _announcer.Announce(targets.Count == 1 ? "Mensagem excluída." : $"{targets.Count} mensagens excluídas.");
    }

    private async Task ArchiveAsync()
    {
        var targets = Targets().ToList();
        if (targets.Count == 0) return;
        var nextIndex = Messages.IndexOf(targets[^1]) - targets.Count + 1;
        await _messages.ArchiveAsync(targets.Select(t => t.Id).ToList());
        RemoveFromList(targets, nextIndex);
        _announcer.Announce(targets.Count == 1 ? "Mensagem arquivada." : $"{targets.Count} mensagens arquivadas.");
    }

    private async Task MoveAsync()
    {
        var targets = Targets().ToList();
        if (targets.Count == 0) return;
        var accountId = targets[0].Message.AccountId;
        if (targets.Any(t => t.Message.AccountId != accountId)) { _ui.ShowInfo("Selecione mensagens de uma única conta para mover."); return; }
        var folders = (await _folders.GetByAccountAsync(accountId)).Where(f => f.IsSelectable && targets.All(t => t.Message.FolderId != f.Id)).ToList();
        var target = _ui.PickFolder(folders, "Mover para");
        if (target is null) return;
        var nextIndex = Messages.IndexOf(targets[^1]) - targets.Count + 1;
        await _messages.MoveAsync(targets.Select(t => t.Id).ToList(), target.Id);
        RemoveFromList(targets, nextIndex);
        _announcer.Announce($"Movida para {NavItemViewModel.FolderLabel(target)}.");
    }

    /// <summary>Removes rows and keeps a predictable selection (the next message, or the previous at the end).</summary>
    private void RemoveFromList(IReadOnlyList<MessageItemViewModel> removed, int nextIndex)
    {
        foreach (var r in removed) Messages.Remove(r);
        _loadedCount = Messages.Count;
        if (Messages.Count == 0)
        {
            SelectedMessage = null;
            ListStatus = "Nenhuma mensagem nesta pasta.";
            return;
        }
        SelectedMessage = Messages[Math.Clamp(nextIndex, 0, Messages.Count - 1)];
        SelectionRestoreRequested?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? SelectionRestoreRequested;

    private async Task ToggleReadAsync()
    {
        var targets = Targets();
        var makeRead = targets.Any(t => !t.IsRead);
        await SetReadAsync(makeRead);
    }

    private async Task SetReadAsync(bool read)
    {
        var targets = Targets();
        foreach (var t in targets) t.SetRead(read);
        await _messages.SetReadAsync(targets.Select(t => t.Id).ToList(), read);
        await RefreshCountsAsync();
        _announcer.Announce(read ? "Marcada como lida." : "Marcada como não lida.");
    }

    private async Task ToggleFlagAsync()
    {
        var targets = Targets();
        var flag = targets.Any(t => !t.IsFlagged);
        foreach (var t in targets) t.SetFlagged(flag);
        await _messages.SetFlaggedAsync(targets.Select(t => t.Id).ToList(), flag);
        _announcer.Announce(flag ? "Mensagem sinalizada." : "Sinalização removida.");
    }

    private async Task SyncCurrentAsync()
    {
        var account = _selectedNav?.Account;
        if (account is null) { await SyncAllAsync(); return; }
        StatusText = $"Sincronizando {account}…";
        _announcer.Announce($"Sincronizando {account}.");
        try
        {
            await _sync.SyncAccountAsync(account.Id);
            _announcer.Announce("Sincronização concluída.");
        }
        catch (MailException ex)
        {
            StatusText = ex.Message;
        }
    }

    private async Task SyncAllAsync()
    {
        StatusText = "Sincronizando todas as contas…";
        _announcer.Announce("Sincronizando todas as contas.");
        await _sync.SyncAllAsync();
        StatusText = $"Sincronização concluída às {DateTime.Now:HH:mm}.";
        _announcer.Announce("Sincronização concluída.");
    }

    private async Task BackupAsync()
    {
        var target = _ui.SaveFile($"swiftmail-backup-{DateTime.Now:yyyyMMdd-HHmm}.db", "Banco de dados SQLite|*.db");
        if (target is null) return;
        await _db.BackupToAsync(target);
        _ui.ShowInfo($"Backup salvo em:\n{target}\n\nObservação: senhas e tokens no backup são protegidos pelo Windows (DPAPI) e só podem ser lidos por este usuário neste computador.");
    }

    // ----- Search -----

    private async Task RunSearchAsync()
    {
        var criteria = Search.ToCriteria();
        if (criteria.IsEmpty)
        {
            _announcer.Announce("Digite um termo ou escolha um filtro para pesquisar.", true);
            return;
        }
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        CurrentView = MainView.Mail;
        IsSearchMode = true;
        IsSearching = true;
        Messages.Clear();
        Reader.Content = null;
        CanLoadMore = false;
        ListTitle = "Resultados da pesquisa";
        ListStatus = "Pesquisando…";
        var accounts = AccountList.ToDictionary(a => a.Id);
        var progress = new Progress<SearchUpdate>(u =>
        {
            if (cts.IsCancellationRequested) return;
            foreach (var hit in u.NewHits)
                Messages.Add(new MessageItemViewModel(hit.Message, $"{hit.FolderName} — {hit.AccountName}", hit.Origin));
            SearchStatus = u.Status;
            ListStatus = Messages.Count == 0 ? (u.Completed ? "Nenhuma mensagem encontrada." : "Pesquisando…") : "";
            if (u.Completed)
            {
                IsSearching = false;
                var note = criteria.IncludeRemote ? "" : " Somente mensagens já sincronizadas foram pesquisadas.";
                _announcer.Announce($"{u.Status}{note}");
            }
        });
        try
        {
            await _search.SearchAsync(criteria, progress, cts.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_searchCts == cts) IsSearching = false;
        }
    }

    private async Task ClearSearchAsync()
    {
        _searchCts?.Cancel();
        Search.Clear();
        SearchStatus = "";
        if (!IsSearchMode) return;
        IsSearchMode = false;
        if (_selectedNav is not null) await OpenNavAsync(_selectedNav);
    }

    public async Task ShowMessageByIdAsync(long messageId)
    {
        var m = await _messageRepo.GetAsync(messageId);
        if (m is null) return;
        var node = FindFirst(n => n.Kind == NavKind.Folder && n.Folder!.Id == m.FolderId);
        if (node is not null && _selectedNav != node)
        {
            Select(node);
            await Task.Delay(300);
        }
        var item = Messages.FirstOrDefault(x => x.Id == messageId);
        if (item is not null)
        {
            SelectedMessage = item;
            SelectionRestoreRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}

public sealed class SearchFiltersViewModel : ViewModelBase
{
    private string _text = "";
    private string _from = "";
    private string _to = "";
    private string _subject = "";
    private string _body = "";
    private DateTime? _since;
    private DateTime? _until;
    private Account? _account;
    private int _attachments;
    private int _readState;
    private bool _includeRemote = true;

    public string Text { get => _text; set => Set(ref _text, value); }
    public string From { get => _from; set => Set(ref _from, value); }
    public string To { get => _to; set => Set(ref _to, value); }
    public string Subject { get => _subject; set => Set(ref _subject, value); }
    public string Body { get => _body; set => Set(ref _body, value); }
    public DateTime? Since { get => _since; set => Set(ref _since, value); }
    public DateTime? Until { get => _until; set => Set(ref _until, value); }
    public Account? Account { get => _account; set => Set(ref _account, value); }
    /// <summary>0 = qualquer, 1 = com anexos, 2 = sem anexos.</summary>
    public int Attachments { get => _attachments; set => Set(ref _attachments, value); }
    /// <summary>0 = qualquer, 1 = lidas, 2 = não lidas.</summary>
    public int ReadState { get => _readState; set => Set(ref _readState, value); }
    public bool IncludeRemote { get => _includeRemote; set => Set(ref _includeRemote, value); }

    public SearchCriteria ToCriteria() => new()
    {
        Text = Text,
        From = From,
        To = To,
        Subject = Subject,
        Body = Body,
        Since = Since is null ? null : new DateTimeOffset(Since.Value.Date),
        Until = Until is null ? null : new DateTimeOffset(Until.Value.Date),
        AccountId = Account?.Id,
        HasAttachments = Attachments switch { 1 => true, 2 => false, _ => null },
        Read = ReadState switch { 1 => ReadFilter.Read, 2 => ReadFilter.Unread, _ => ReadFilter.Any },
        IncludeRemote = IncludeRemote,
    };

    public void Clear()
    {
        Text = From = To = Subject = Body = "";
        Since = Until = null;
        Account = null;
        Attachments = ReadState = 0;
    }
}

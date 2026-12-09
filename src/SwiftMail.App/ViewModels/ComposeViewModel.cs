using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using SwiftMail.App.Services;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;

namespace SwiftMail.App.ViewModels;

public sealed class ComposeViewModel : ViewModelBase
{
    private readonly IComposeService _compose;
    private readonly IContactService _contacts;
    private readonly IUiService _ui;
    private readonly Announcer _announcer;
    private readonly DispatcherTimer _autosave;
    private Account? _account;
    private string _to = "", _cc = "", _bcc = "", _subject = "", _body = "";
    private bool _isHtml;
    private bool _isBusy;
    private string _status = "";
    private bool _dirty;
    private bool _showCcBcc;
    private readonly bool _persistedAtOpen;
    private bool _explicitlySaved;

    public ComposeViewModel(Draft draft, IReadOnlyList<Account> accounts, IComposeService compose, IContactService contacts, IUiService ui, Announcer announcer)
    {
        Draft = draft;
        _persistedAtOpen = draft.Id != 0 || draft.RemoteUid is not null;
        _compose = compose;
        _contacts = contacts;
        _ui = ui;
        _announcer = announcer;
        foreach (var a in accounts) Accounts.Add(a);
        _account = Accounts.FirstOrDefault(a => a.Id == draft.AccountId) ?? Accounts.FirstOrDefault();
        _to = draft.To;
        _cc = draft.Cc;
        _bcc = draft.Bcc;
        _subject = draft.Subject;
        _body = draft.Body;
        _isHtml = draft.IsHtml;
        _showCcBcc = !string.IsNullOrWhiteSpace(_cc) || !string.IsNullOrWhiteSpace(_bcc);
        foreach (var p in draft.AttachmentPaths) Attachments.Add(new ComposeAttachment(p));

        SendCommand = new AsyncRelayCommand(SendAsync, () => !IsBusy);
        SaveCommand = new AsyncRelayCommand(async () => { if (await SaveAsync(true, announce: true)) _explicitlySaved = true; }, () => !IsBusy);
        AttachCommand = new RelayCommand(Attach, () => !IsBusy);
        RemoveAttachmentCommand = new RelayCommand(p => RemoveAttachment(p as ComposeAttachment), p => p is ComposeAttachment && !IsBusy);
        PickContactsCommand = new RelayCommand(p => PickContacts(p as string ?? "To"));
        ToggleCcBccCommand = new RelayCommand(() => ShowCcBcc = !ShowCcBcc);

        _autosave = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _autosave.Tick += async (_, _) =>
        {
            if (_dirty && !IsBusy) await SaveAsync(false, announce: false);
        };
        _autosave.Start();
    }

    public Draft Draft { get; }
    public ObservableCollection<Account> Accounts { get; } = new();
    public ObservableCollection<ComposeAttachment> Attachments { get; } = new();

    public Account? Account { get => _account; set { if (Set(ref _account, value)) MarkDirty(); } }
    public string To { get => _to; set { if (Set(ref _to, value)) MarkDirty(); } }
    public string Cc { get => _cc; set { if (Set(ref _cc, value)) MarkDirty(); } }
    public string Bcc { get => _bcc; set { if (Set(ref _bcc, value)) MarkDirty(); } }
    public string Subject { get => _subject; set { if (Set(ref _subject, value)) { MarkDirty(); OnPropertyChanged(nameof(WindowTitle)); } } }
    public string Body { get => _body; set { if (Set(ref _body, value)) MarkDirty(); } }
    public bool IsHtml { get => _isHtml; set { if (Set(ref _isHtml, value)) { MarkDirty(); OnPropertyChanged(nameof(FormatIndex)); } } }
    public int FormatIndex { get => IsHtml ? 1 : 0; set => IsHtml = value == 1; }
    public bool ShowCcBcc { get => _showCcBcc; set => Set(ref _showCcBcc, value); }
    public bool IsBusy { get => _isBusy; set => Set(ref _isBusy, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public bool IsDirty => _dirty;
    public string AttachmentsLabel => Attachments.Count == 0 ? "Nenhum anexo" : $"{Attachments.Count} anexo(s), {AttachmentPolicy.FormatSize(Attachments.Sum(a => a.Size))}";

    public string WindowTitle => (string.IsNullOrWhiteSpace(Subject) ? "Nova mensagem" : Subject) + " — SwiftMail";

    public ICommand SendCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand AttachCommand { get; }
    public ICommand RemoveAttachmentCommand { get; }
    public ICommand PickContactsCommand { get; }
    public ICommand ToggleCcBccCommand { get; }

    /// <summary>Asks the view to copy the rich-text editor into <see cref="Body"/> (HTML mode).</summary>
    public event EventHandler? SyncBodyRequested;
    public event EventHandler? CloseRequested;

    private void MarkDirty() => _dirty = true;

    public Task<IReadOnlyList<Contact>> SuggestAsync(string prefix) => _contacts.SuggestAsync(prefix, 8);

    private void ApplyToDraft()
    {
        SyncBodyRequested?.Invoke(this, EventArgs.Empty);
        Draft.AccountId = Account?.Id ?? Draft.AccountId;
        Draft.To = To;
        Draft.Cc = Cc;
        Draft.Bcc = Bcc;
        Draft.Subject = Subject;
        Draft.Body = Body;
        Draft.IsHtml = IsHtml;
        Draft.AttachmentPaths = Attachments.Select(a => a.Path).ToList();
    }

    public async Task<bool> SaveAsync(bool upload, bool announce)
    {
        ApplyToDraft();
        try
        {
            var result = await _compose.SaveDraftAsync(Draft, upload);
            _dirty = false;
            Status = result.Message;
            if (announce || result.ConflictDetected) _announcer.Announce(result.Message, result.ConflictDetected);
            if (result.ConflictDetected) Subject = Draft.Subject;
            return true;
        }
        catch (MailException ex)
        {
            Status = ex.Message;
            _announcer.Announce(ex.Message, true);
            return false;
        }
    }

    private async Task SendAsync()
    {
        ApplyToDraft();
        if (Account is null) { Status = "Selecione a conta remetente."; _announcer.Announce(Status, true); return; }
        if (string.IsNullOrWhiteSpace(Subject) && !_ui.Confirm("A mensagem não tem assunto. Enviar mesmo assim?")) return;
        IsBusy = true;
        var progress = new Progress<SendProgress>(p =>
        {
            Status = p.Message;
            _announcer.Announce(p.Message, p.State == SendState.Failed);
        });
        try
        {
            await _compose.SendAsync(Draft, progress);
            _dirty = false;
            _autosave.Stop();
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (MailException ex)
        {
            Status = "Falha no envio: " + ex.Message + " O rascunho foi mantido.";
            _announcer.Announce(Status, true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Attach()
    {
        var files = _ui.OpenFiles("Todos os arquivos|*.*", true);
        var errors = new List<string>();
        foreach (var f in files)
        {
            var problem = AttachmentPolicy.ValidateSingle(f, out _);
            if (problem is not null) { errors.Add(problem); continue; }
            if (Attachments.Any(a => string.Equals(a.Path, f, StringComparison.OrdinalIgnoreCase))) continue;
            Attachments.Add(new ComposeAttachment(f));
        }
        var total = AttachmentPolicy.Validate(Attachments.Select(a => a.Path));
        errors.AddRange(total.Where(e => !errors.Contains(e)));
        if (errors.Count > 0) _ui.ShowError(string.Join(Environment.NewLine, errors), "Anexos");
        OnPropertyChanged(nameof(AttachmentsLabel));
        MarkDirty();
        if (files.Count > 0) _announcer.Announce(AttachmentsLabel);
    }

    private void RemoveAttachment(ComposeAttachment? a)
    {
        if (a is null) return;
        Attachments.Remove(a);
        OnPropertyChanged(nameof(AttachmentsLabel));
        MarkDirty();
        _announcer.Announce($"Anexo {a.Name} removido. {AttachmentsLabel}.");
    }

    private void PickContacts(string field)
    {
        var picked = _ui.PickContacts();
        if (picked.Count == 0) return;
        var text = string.Join(", ", picked.Select(c => c.ToString()));
        string Append(string existing) => string.IsNullOrWhiteSpace(existing) ? text : existing.TrimEnd().TrimEnd(',', ';') + ", " + text;
        switch (field)
        {
            case "Cc": Cc = Append(Cc); ShowCcBcc = true; break;
            case "Bcc": Bcc = Append(Bcc); ShowCcBcc = true; break;
            default: To = Append(To); break;
        }
    }

    /// <summary>Called when the window is closing. Returns false to keep the window open.</summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        if (!_dirty || IsBusy) return !IsBusy;
        var answer = _ui.AskYesNoCancel("Deseja salvar esta mensagem como rascunho?");
        if (answer is null) return false;
        _autosave.Stop();
        if (answer == true) return await SaveAsync(true, announce: false);
        // Discard autosaved copies of a message the user never chose to keep.
        if (!_persistedAtOpen && !_explicitlySaved && Draft.Id != 0) await _compose.DeleteDraftAsync(Draft);
        return true;
    }

    public void StopAutosave() => _autosave.Stop();
}

public sealed class ComposeAttachment(string path)
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public long Size => File.Exists(Path) ? new FileInfo(Path).Length : 0;
    public string Display => $"{Name} ({AttachmentPolicy.FormatSize(Size)})";
    public override string ToString() => Display;
}

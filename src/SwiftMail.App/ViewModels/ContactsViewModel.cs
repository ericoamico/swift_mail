using System.Collections.ObjectModel;
using System.Windows.Input;
using SwiftMail.App.Services;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.App.ViewModels;

public sealed class ContactsViewModel : ViewModelBase
{
    private readonly IContactService _contacts;
    private readonly IComposeService _compose;
    private readonly IUiService _ui;
    private readonly Announcer _announcer;
    private string _query = "";
    private Contact? _selected;
    private string _status = "";
    private CancellationTokenSource? _cts;

    public ContactsViewModel(IContactService contacts, IComposeService compose, IUiService ui, Announcer announcer)
    {
        _contacts = contacts;
        _compose = compose;
        _ui = ui;
        _announcer = announcer;
        NewCommand = new AsyncRelayCommand(NewAsync);
        EditCommand = new AsyncRelayCommand(EditAsync, () => Selected is not null);
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => Selected is not null);
        ImportCommand = new AsyncRelayCommand(ImportAsync);
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        WriteCommand = new AsyncRelayCommand(WriteAsync, () => Selected is not null);
    }

    public ObservableCollection<Contact> Items { get; } = new();
    public string Status { get => _status; set => Set(ref _status, value); }
    public Contact? Selected { get => _selected; set => Set(ref _selected, value); }

    public string Query
    {
        get => _query;
        set { if (Set(ref _query, value)) _ = LoadAsync(); }
    }

    public ICommand NewCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand WriteCommand { get; }

    public async Task LoadAsync()
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        try
        {
            await Task.Delay(150, cts.Token);
            var list = await _contacts.SearchAsync(Query, cts.Token);
            var selectedId = Selected?.Id;
            Items.Clear();
            foreach (var c in list) Items.Add(c);
            Selected = Items.FirstOrDefault(c => c.Id == selectedId) ?? Items.FirstOrDefault();
            Status = Items.Count == 0 ? (string.IsNullOrWhiteSpace(Query) ? "O catálogo está vazio. Use Novo contato ou Importar." : "Nenhum contato encontrado.") : $"{Items.Count} contato(s).";
        }
        catch (OperationCanceledException) { }
    }

    private async Task NewAsync()
    {
        var edited = _ui.EditContact(new Contact());
        if (edited is null) return;
        await _contacts.SaveAsync(edited);
        await LoadAsync();
        Selected = Items.FirstOrDefault(c => c.Id == edited.Id);
        _announcer.Announce("Contato salvo.");
    }

    private async Task EditAsync()
    {
        if (Selected is null) return;
        var copy = new Contact { Id = Selected.Id, Name = Selected.Name, Email = Selected.Email, Company = Selected.Company, Phone = Selected.Phone, Notes = Selected.Notes, CreatedAt = Selected.CreatedAt };
        var edited = _ui.EditContact(copy);
        if (edited is null) return;
        await _contacts.SaveAsync(edited);
        await LoadAsync();
        _announcer.Announce("Contato atualizado.");
    }

    private async Task DeleteAsync()
    {
        if (Selected is null) return;
        if (!_ui.Confirm($"Excluir o contato {Selected}?")) return;
        var index = Items.IndexOf(Selected);
        await _contacts.DeleteAsync(Selected.Id);
        await LoadAsync();
        if (Items.Count > 0) Selected = Items[Math.Clamp(index, 0, Items.Count - 1)];
        _announcer.Announce("Contato excluído.");
    }

    private async Task ImportAsync()
    {
        var files = _ui.OpenFiles("Contatos (*.csv;*.vcf)|*.csv;*.vcf|Todos os arquivos|*.*", false);
        if (files.Count == 0) return;
        var n = await _contacts.ImportAsync(files[0]);
        await LoadAsync();
        _ui.ShowInfo($"{n} contato(s) importado(s) ou atualizado(s).");
    }

    private async Task ExportAsync()
    {
        var path = _ui.SaveFile("contatos.csv", "CSV (*.csv)|*.csv|vCard (*.vcf)|*.vcf");
        if (path is null) return;
        await _contacts.ExportAsync(path);
        _announcer.Announce("Contatos exportados.");
    }

    private async Task WriteAsync()
    {
        if (Selected is null) return;
        var draft = await _compose.CreateDraftAsync(ComposeMode.New, null, null);
        draft.To = Selected.ToString();
        _ui.ShowCompose(draft);
    }
}

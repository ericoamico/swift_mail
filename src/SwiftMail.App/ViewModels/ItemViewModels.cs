using System.Collections.ObjectModel;
using System.Globalization;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;

namespace SwiftMail.App.ViewModels;

public enum NavKind { Account, Folder, UnifiedInbox, AllAccounts, Contacts }

public sealed class NavItemViewModel : ViewModelBase
{
    private bool _isExpanded;
    private bool _isSelected;
    private int _unread;
    private string _status = "";

    public NavKind Kind { get; init; }
    public Account? Account { get; init; }
    public Folder? Folder { get; set; }
    public string Label { get; set; } = "";
    public ObservableCollection<NavItemViewModel> Children { get; } = new();
    public int SortKey { get; init; }

    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    public int UnreadCount
    {
        get => _unread;
        set { if (Set(ref _unread, value)) { OnPropertyChanged(nameof(DisplayText)); OnPropertyChanged(nameof(AccessibleName)); } }
    }

    public string Status
    {
        get => _status;
        set { if (Set(ref _status, value)) { OnPropertyChanged(nameof(DisplayText)); OnPropertyChanged(nameof(AccessibleName)); } }
    }

    public string DisplayText => UnreadCount > 0 ? $"{Label} ({UnreadCount})" : Label;

    public string AccessibleName
    {
        get
        {
            var text = Label;
            if (UnreadCount > 0) text += $", {UnreadCount} não {(UnreadCount == 1 ? "lida" : "lidas")}";
            if (Kind == NavKind.Account && !string.IsNullOrEmpty(Status)) text += $", {Status}";
            return text;
        }
    }

    public static string FolderLabel(Folder f) => f.SpecialUse switch
    {
        SpecialFolder.Inbox => "Caixa de entrada",
        SpecialFolder.Sent => "Enviados",
        SpecialFolder.Drafts => "Rascunhos",
        SpecialFolder.Archive => "Arquivados",
        SpecialFolder.Junk => "Spam",
        SpecialFolder.Trash => "Lixeira",
        SpecialFolder.All => "Todas as mensagens",
        SpecialFolder.Flagged => "Sinalizadas",
        _ => f.Name,
    };

    public static int FolderOrder(Folder f) => f.SpecialUse switch
    {
        SpecialFolder.Inbox => 0, SpecialFolder.Drafts => 1, SpecialFolder.Sent => 2, SpecialFolder.Archive => 3, SpecialFolder.All => 4,
        SpecialFolder.Flagged => 5, SpecialFolder.Junk => 6, SpecialFolder.Trash => 7, _ => 10,
    };
}

public sealed class MessageItemViewModel : ViewModelBase
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public MessageItemViewModel(Message message, string? location = null, SearchResultOrigin? origin = null)
    {
        Message = message;
        Location = location;
        Origin = origin;
    }

    public Message Message { get; private set; }
    public long Id => Message.Id;
    public string? Location { get; }
    public SearchResultOrigin? Origin { get; }

    public string Sender => string.IsNullOrWhiteSpace(Message.SenderDisplay) ? "(sem remetente)" : Message.SenderDisplay;
    public string Subject => string.IsNullOrWhiteSpace(Message.Subject) ? "(sem assunto)" : Message.Subject;
    public string Preview => Message.Preview;
    public bool IsRead => Message.IsRead;
    public bool IsFlagged => Message.IsFlagged;
    public bool HasAttachments => Message.HasAttachments;
    public string ReadMarker => Message.IsRead ? "" : "●";
    public string AttachmentMarker => Message.HasAttachments ? "📎" : "";
    public string FlagMarker => Message.IsFlagged ? "⚑" : "";
    public string OriginText => Origin == SearchResultOrigin.Remote ? "servidor" : Origin == SearchResultOrigin.Local ? "local" : "";

    public string DateText
    {
        get
        {
            var local = Message.Date.ToLocalTime();
            var today = DateTime.Today;
            if (local.Date == today) return local.ToString("HH:mm", PtBr);
            if (local.Date > today.AddDays(-7)) return local.ToString("ddd HH:mm", PtBr);
            return local.Year == today.Year ? local.ToString("dd MMM", PtBr) : local.ToString("dd/MM/yyyy", PtBr);
        }
    }

    public string FullDateText => Message.Date.ToLocalTime().ToString("dddd, dd 'de' MMMM 'de' yyyy, HH:mm", PtBr);

    /// <summary>What screen readers announce for the list row; never relies on colour or icons.</summary>
    public string AccessibleName
    {
        get
        {
            var parts = new List<string> { Message.IsRead ? "Lida" : "Não lida" };
            if (Message.IsFlagged) parts.Add("sinalizada");
            parts.Add($"de {Sender}");
            parts.Add(Subject);
            parts.Add(FullDateText);
            parts.Add(Message.HasAttachments ? "com anexo" : "sem anexo");
            if (Location is not null) parts.Add($"em {Location}");
            if (Origin == SearchResultOrigin.Remote) parts.Add("resultado do servidor");
            return string.Join(", ", parts);
        }
    }

    public void Update(Message m)
    {
        Message = m;
        Refresh();
    }

    public void SetRead(bool read)
    {
        Message.IsRead = read;
        Refresh();
    }

    public void SetFlagged(bool flagged)
    {
        Message.IsFlagged = flagged;
        Refresh();
    }

    private void Refresh()
    {
        foreach (var p in new[] { nameof(IsRead), nameof(IsFlagged), nameof(ReadMarker), nameof(FlagMarker), nameof(AccessibleName), nameof(HasAttachments),
                     nameof(AttachmentMarker), nameof(Subject), nameof(Sender), nameof(Preview), nameof(DateText) })
            OnPropertyChanged(p);
    }
}

public sealed class AttachmentItemViewModel(Attachment attachment)
{
    public Attachment Attachment { get; } = attachment;
    public string FileName => Attachment.FileName;
    public string SizeText => Infrastructure.Email.AttachmentPolicy.FormatSize(Attachment.Size);
    public string AccessibleName => $"Anexo {FileName}, {SizeText}";
    public override string ToString() => $"{FileName} ({SizeText})";
}

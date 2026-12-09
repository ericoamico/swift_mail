using System.Collections.ObjectModel;
using SwiftMail.Core.Models;

namespace SwiftMail.App.ViewModels;

public sealed class ReaderViewModel : ViewModelBase
{
    private MessageContent? _content;
    private bool _isLoading;
    private string? _error;
    private bool _showPlainText;
    private bool _htmlAvailable = true;

    public MessageContent? Content
    {
        get => _content;
        set
        {
            if (!Set(ref _content, value)) return;
            Attachments.Clear();
            if (value is not null)
                foreach (var a in value.Attachments) Attachments.Add(new AttachmentItemViewModel(a));
            foreach (var p in new[] { nameof(HasMessage), nameof(From), nameof(To), nameof(Cc), nameof(Bcc), nameof(DateText), nameof(Subject), nameof(PlainText),
                         nameof(Html), nameof(ShowHtml), nameof(HasAttachments), nameof(HasBlockedContent), nameof(HasCc), nameof(HasBcc), nameof(AttachmentsLabel),
                         nameof(EmptyText) })
                OnPropertyChanged(p);
        }
    }

    public ObservableCollection<AttachmentItemViewModel> Attachments { get; } = new();

    public bool IsLoading { get => _isLoading; set { if (Set(ref _isLoading, value)) OnPropertyChanged(nameof(EmptyText)); } }
    public string? Error { get => _error; set { if (Set(ref _error, value)) OnPropertyChanged(nameof(EmptyText)); } }

    public bool HasMessage => _content is not null;
    public string From => _content is null ? "" : string.IsNullOrWhiteSpace(_content.Message.FromName) ? _content.Message.FromAddress : $"{_content.Message.FromName} <{_content.Message.FromAddress}>";
    public string To => _content?.Message.To ?? "";
    public string Cc => _content?.Message.Cc ?? "";
    public string Bcc => _content?.Message.Bcc ?? "";
    public bool HasCc => !string.IsNullOrWhiteSpace(Cc);
    public bool HasBcc => !string.IsNullOrWhiteSpace(Bcc);
    public string DateText => _content is null ? "" : new MessageItemViewModel(_content.Message).FullDateText;
    public string Subject => _content is null ? "" : string.IsNullOrWhiteSpace(_content.Message.Subject) ? "(sem assunto)" : _content.Message.Subject;
    public string PlainText => _content?.PlainText ?? (_content?.SafeHtml is not null ? "" : "(mensagem sem conteúdo de texto)");
    public string? Html => _content?.SafeHtml;
    public bool HasAttachments => Attachments.Count > 0;
    public string AttachmentsLabel => Attachments.Count == 1 ? "1 anexo" : $"{Attachments.Count} anexos";
    public bool HasBlockedContent => _content?.HasBlockedRemoteContent == true && ShowHtml;

    public bool HtmlAvailable
    {
        get => _htmlAvailable;
        set { if (Set(ref _htmlAvailable, value)) { OnPropertyChanged(nameof(ShowHtml)); OnPropertyChanged(nameof(HasBlockedContent)); } }
    }

    public bool ShowPlainText
    {
        get => _showPlainText;
        set { if (Set(ref _showPlainText, value)) { OnPropertyChanged(nameof(ShowHtml)); OnPropertyChanged(nameof(HasBlockedContent)); OnPropertyChanged(nameof(ViewToggleText)); } }
    }

    public bool ShowHtml => !_showPlainText && _htmlAvailable && _content?.SafeHtml is not null;
    public string ViewToggleText => _showPlainText ? "Ver formatado (HTML)" : "Ver como texto simples";

    public string EmptyText => IsLoading ? "Carregando mensagem…" : Error ?? (HasMessage ? "" : "Selecione uma mensagem para lê-la aqui.");
}

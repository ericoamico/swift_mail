using System.Windows.Input;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.App.Services;

public sealed record ShortcutDefinition(string Command, string Description, string DefaultGesture, bool ListOnly = false);

/// <summary>
/// Central table of keyboard shortcuts. Defaults follow the specification; users can override gestures in Settings
/// (stored in AppSettings.KeyBindings) and the main window rebuilds its bindings from here.
/// </summary>
public sealed class ShortcutService(IAppSettingsService settings)
{
    public static IReadOnlyList<ShortcutDefinition> Definitions { get; } = new[]
    {
        new ShortcutDefinition("GoInbox", "Ir para Caixa de entrada", "Ctrl+1"),
        new ShortcutDefinition("GoSent", "Ir para Enviados", "Ctrl+2"),
        new ShortcutDefinition("GoDrafts", "Ir para Rascunhos", "Ctrl+3"),
        new ShortcutDefinition("GoArchive", "Ir para Arquivados", "Ctrl+4"),
        new ShortcutDefinition("GoContacts", "Abrir catálogo de endereços", "Ctrl+5"),
        new ShortcutDefinition("NewMessage", "Novo e-mail", "Ctrl+N"),
        new ShortcutDefinition("Reply", "Responder", "Ctrl+R"),
        new ShortcutDefinition("ReplyAll", "Responder a todos", "Ctrl+Shift+R"),
        new ShortcutDefinition("Forward", "Encaminhar", "Ctrl+F"),
        new ShortcutDefinition("Search", "Pesquisa global", "Ctrl+K"),
        new ShortcutDefinition("Archive", "Arquivar", "Ctrl+Shift+A"),
        new ShortcutDefinition("Sync", "Sincronizar", "F5"),
        new ShortcutDefinition("ToggleRead", "Marcar como lida/não lida", "Ctrl+Q"),
        new ShortcutDefinition("ToggleFlag", "Sinalizar/remover sinalização", "Ctrl+Shift+G"),
        new ShortcutDefinition("Move", "Mover para pasta", "Ctrl+Shift+V"),
        new ShortcutDefinition("FocusFolders", "Ir para a árvore de pastas", "Ctrl+Shift+F"),
        new ShortcutDefinition("FocusList", "Ir para a lista de mensagens", "Ctrl+Shift+L"),
        new ShortcutDefinition("Delete", "Excluir mensagem", "Delete", ListOnly: true),
        new ShortcutDefinition("Open", "Abrir mensagem selecionada", "Enter", ListOnly: true),
        new ShortcutDefinition("Back", "Fechar visualização / voltar", "Escape", ListOnly: true),
        new ShortcutDefinition("Save", "Salvar rascunho (janela de composição)", "Ctrl+S", ListOnly: true),
        new ShortcutDefinition("Send", "Enviar (janela de composição)", "Ctrl+Enter", ListOnly: true),
    };

    public string GetGestureText(string command)
    {
        var def = Definitions.First(d => d.Command == command);
        return settings.Current.KeyBindings.TryGetValue(command, out var custom) && TryParse(custom, out _) ? custom : def.DefaultGesture;
    }

    public KeyGesture? GetGesture(string command) => TryParse(GetGestureText(command), out var g) ? g : null;

    public static bool TryParse(string text, out KeyGesture? gesture)
    {
        gesture = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            gesture = (KeyGesture?)new KeyGestureConverter().ConvertFromInvariantString(text.Trim());
            return gesture is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

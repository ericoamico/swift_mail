using System.Windows;
using System.Windows.Input;
using SwiftMail.App.ViewModels;

namespace SwiftMail.App.Views;

/// <summary>Opens the selected message in its own window (Enter on the list, or when the reading pane is hidden). Esc closes.</summary>
public partial class MessageWindow : Window
{
    private readonly MainViewModel _vm;

    public MessageWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Reader.EscapePressed += (_, _) => Close();
        Loaded += (_, _) => Reader.FocusContent();
        PreviewKeyDown += OnKey;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        ICommand? cmd = (e.Key, mods) switch
        {
            (Key.R, ModifierKeys.Control) => _vm.ReplyCommand,
            (Key.R, ModifierKeys.Control | ModifierKeys.Shift) => _vm.ReplyAllCommand,
            (Key.F, ModifierKeys.Control) => _vm.ForwardCommand,
            (Key.N, ModifierKeys.Control) => _vm.NewMessageCommand,
            _ => null,
        };
        if (cmd is null) return;
        e.Handled = true;
        if (cmd.CanExecute(null)) cmd.Execute(null);
        if (cmd != _vm.NewMessageCommand) Close();
    }
}

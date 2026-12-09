using System.Windows.Controls;
using System.Windows.Input;
using SwiftMail.App.ViewModels;

namespace SwiftMail.App.Controls;

public partial class ContactsView : UserControl
{
    public event EventHandler? EscapePressed;

    public ContactsView()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (SearchBox.IsKeyboardFocused && SearchBox.Text.Length > 0) { SearchBox.Clear(); e.Handled = true; return; }
                e.Handled = true;
                EscapePressed?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    private ContactsViewModel? Vm => DataContext as ContactsViewModel;

    public void FocusSearch() => SearchBox.Focus();

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && ContactList.Items.Count > 0)
        {
            e.Handled = true;
            if (ContactList.SelectedIndex < 0) ContactList.SelectedIndex = 0;
            ContactList.UpdateLayout();
            (ContactList.ItemContainerGenerator.ContainerFromIndex(ContactList.SelectedIndex) as ListViewItem)?.Focus();
        }
    }

    private void ContactList_KeyDown(object sender, KeyEventArgs e)
    {
        if (Vm is null || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Enter && Vm.EditCommand.CanExecute(null)) { Vm.EditCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Delete && Vm.DeleteCommand.CanExecute(null)) { Vm.DeleteCommand.Execute(null); e.Handled = true; }
    }

    private void ContactList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Vm?.EditCommand.CanExecute(null) == true) Vm.EditCommand.Execute(null);
    }
}

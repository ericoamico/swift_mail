using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.App.Views;

/// <summary>Builds small accessible dialogs in code (label + field pairs, OK/Cancel) to avoid a XAML file per prompt.</summary>
internal static class DialogBuilder
{
    public static Window Create(Window? owner, string title, double width = 460)
    {
        var w = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Owner = owner,
        };
        if (Application.Current.TryFindResource("SwiftMailIcon") is System.Windows.Media.ImageSource icon) w.Icon = icon;
        return w;
    }

    public static (TextBox box, Label label) Field(Panel panel, string labelText, string value, string automationName, bool multiline = false)
    {
        var box = new TextBox { Text = value, Margin = new Thickness(0, 0, 0, 4) };
        if (multiline)
        {
            box.AcceptsReturn = true;
            box.Height = 70;
            box.TextWrapping = TextWrapping.Wrap;
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        System.Windows.Automation.AutomationProperties.SetName(box, automationName);
        var label = new Label { Content = labelText, Target = box, Padding = new Thickness(0, 6, 0, 2) };
        panel.Children.Add(label);
        panel.Children.Add(box);
        return (box, label);
    }

    public static StackPanel Buttons(Window w, Func<bool>? onOk, string okText = "OK")
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var ok = new Button { Content = okText, IsDefault = true };
        ok.Click += (_, _) => { if (onOk?.Invoke() != false) w.DialogResult = true; };
        var cancel = new Button { Content = "Cancelar", IsCancel = true };
        panel.Children.Add(ok);
        panel.Children.Add(cancel);
        return panel;
    }
}

public static class InputDialog
{
    public static string? Ask(Window? owner, string title, string prompt, string initial = "")
    {
        var w = DialogBuilder.Create(owner, title);
        var root = new StackPanel { Margin = new Thickness(12) };
        var (box, _) = DialogBuilder.Field(root, prompt, initial, prompt.TrimEnd(':'));
        root.Children.Add(DialogBuilder.Buttons(w, null));
        w.Content = root;
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true ? box.Text : null;
    }
}

public static class ContactEditDialog
{
    public static Contact? Edit(Window? owner, Contact contact)
    {
        var w = DialogBuilder.Create(owner, contact.Id == 0 ? "Novo contato" : "Editar contato");
        var root = new StackPanel { Margin = new Thickness(12) };
        var (name, _) = DialogBuilder.Field(root, "_Nome:", contact.Name, "Nome");
        var (email, _) = DialogBuilder.Field(root, "_E-mail:", contact.Email, "E-mail");
        var (company, _) = DialogBuilder.Field(root, "Em_presa:", contact.Company ?? "", "Empresa");
        var (phone, _) = DialogBuilder.Field(root, "_Telefone:", contact.Phone ?? "", "Telefone");
        var (notes, _) = DialogBuilder.Field(root, "Ob_servações:", contact.Notes ?? "", "Observações", multiline: true);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(error, System.Windows.Automation.AutomationLiveSetting.Assertive);
        root.Children.Add(error);
        root.Children.Add(DialogBuilder.Buttons(w, () =>
        {
            if (!Infrastructure.Email.AddressHelper.IsValidAddress(email.Text.Trim()))
            {
                error.Text = "Informe um endereço de e-mail válido.";
                ((App)Application.Current).Announcer.Announce(error.Text, true);
                email.Focus();
                return false;
            }
            return true;
        }, "Salvar"));
        w.Content = root;
        w.Loaded += (_, _) => name.Focus();
        if (w.ShowDialog() != true) return null;
        contact.Name = name.Text.Trim();
        contact.Email = email.Text.Trim();
        contact.Company = string.IsNullOrWhiteSpace(company.Text) ? null : company.Text.Trim();
        contact.Phone = string.IsNullOrWhiteSpace(phone.Text) ? null : phone.Text.Trim();
        contact.Notes = string.IsNullOrWhiteSpace(notes.Text) ? null : notes.Text;
        return contact;
    }
}

public static class FolderPickerDialog
{
    public static Folder? Pick(Window? owner, IReadOnlyList<Folder> folders, string title)
    {
        var w = DialogBuilder.Create(owner, title, 420);
        var root = new DockPanel { Margin = new Thickness(12) };
        var list = new ListBox { Height = 300, ItemsSource = folders, DisplayMemberPath = nameof(Folder.FullName) };
        System.Windows.Automation.AutomationProperties.SetName(list, "Pastas");
        var label = new Label { Content = "_Escolha a pasta de destino:", Target = list, Padding = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(label, Dock.Top);
        var buttons = DialogBuilder.Buttons(w, () => list.SelectedItem is not null, "Mover");
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(label);
        root.Children.Add(buttons);
        root.Children.Add(list);
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is not null) w.DialogResult = true; };
        w.Content = root;
        w.Loaded += (_, _) =>
        {
            if (folders.Count == 0) return;
            list.SelectedIndex = 0;
            list.UpdateLayout();
            (list.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
        };
        return w.ShowDialog() == true ? list.SelectedItem as Folder : null;
    }
}

public static class ContactPickerDialog
{
    public static IReadOnlyList<Contact> Pick(Window? owner, IContactService contacts)
    {
        var w = DialogBuilder.Create(owner, "Escolher contatos", 520);
        var root = new DockPanel { Margin = new Thickness(12) };
        var search = new TextBox();
        System.Windows.Automation.AutomationProperties.SetName(search, "Pesquisar contatos");
        var list = new ListBox { Height = 300, SelectionMode = SelectionMode.Extended };
        System.Windows.Automation.AutomationProperties.SetName(list, "Contatos");
        System.Windows.Automation.AutomationProperties.SetHelpText(list, "Use Ctrl ou Shift com as setas e a barra de espaço para selecionar vários.");
        var top = new StackPanel();
        top.Children.Add(new Label { Content = "_Pesquisar:", Target = search, Padding = new Thickness(0, 0, 0, 2) });
        top.Children.Add(search);
        top.Children.Add(new Label { Content = "_Contatos (seleção múltipla):", Target = list, Padding = new Thickness(0, 6, 0, 2) });
        DockPanel.SetDock(top, Dock.Top);
        var buttons = DialogBuilder.Buttons(w, () => list.SelectedItems.Count > 0, "Adicionar");
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(buttons);
        root.Children.Add(list);
        w.Content = root;

        async Task LoadAsync()
        {
            list.ItemsSource = await contacts.SearchAsync(search.Text);
        }
        search.TextChanged += async (_, _) => await LoadAsync();
        search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Down || list.Items.Count == 0) return;
            e.Handled = true;
            if (list.SelectedIndex < 0) list.SelectedIndex = 0;
            list.UpdateLayout();
            (list.ItemContainerGenerator.ContainerFromIndex(list.SelectedIndex) as ListBoxItem)?.Focus();
        };
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItems.Count > 0) w.DialogResult = true; };
        w.Loaded += async (_, _) => { await LoadAsync(); search.Focus(); };
        return w.ShowDialog() == true ? list.SelectedItems.Cast<Contact>().ToList() : Array.Empty<Contact>();
    }
}

public static class AboutDialog
{
    public static void Show(Window? owner, string version, string dataDirectory)
    {
        var w = DialogBuilder.Create(owner, "Sobre o SwiftMail", 480);
        var root = new StackPanel { Margin = new Thickness(12) };
        var text = new TextBox
        {
            IsReadOnly = true, IsReadOnlyCaretVisible = true, BorderThickness = new Thickness(0), TextWrapping = TextWrapping.Wrap,
            Background = System.Windows.Media.Brushes.Transparent,
            Text = $"SwiftMail {version}\n\nCliente de e-mail IMAP/SMTP para Windows, com OAuth 2.0, busca local (SQLite FTS5) e suporte a leitores de tela.\n\n" +
                   $"Pasta de dados: {dataDirectory}\n\nCódigo-fonte e atualizações: https://github.com/ericoamico/swift_mail\n\n" +
                   "Componentes: MailKit/MimeKit, SQLite (Microsoft.Data.Sqlite), Dapper, HtmlSanitizer, DnsClient, WebView2.",
        };
        System.Windows.Automation.AutomationProperties.SetName(text, "Sobre o SwiftMail");
        root.Children.Add(text);
        var ok = new Button { Content = "Fechar", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        ok.Click += (_, _) => w.Close();
        root.Children.Add(ok);
        w.Content = root;
        w.Loaded += (_, _) => text.Focus();
        w.ShowDialog();
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SshManager;

namespace RemoteManager.Ui;

/// <summary>
/// «Известные хосты» (1.x KnownHostsDialog): the keys in ~/.ssh/known_hosts with their fingerprints, a search that
/// also finds hashed names, and deleting keys (when a server was reinstalled and ssh refuses its new key).
/// </summary>
internal sealed class KnownHostsDialog : Dialog
{
    private readonly string path;
    private readonly TextBox search = Input("", "Имя сервера или адрес");
    private readonly ListBox list = new() { SelectionMode = SelectionMode.Multiple, Height = 320, Background = Brushes.Transparent };
    private readonly TextBlock status = UiKit.Text("", 12, color: "Muted");
    private readonly Button delete = new() { Content = "Удалить выбранные", Classes = { "outline" }, Height = 34, Padding = new Thickness(14, 0) };
    private KnownHostsFile file;

    public KnownHostsDialog(Window owner, string sshDirectory) : base(owner, 680)
    {
        path = Path.Combine(sshDirectory, "known_hosts");
        SetHeading("Известные хосты", path);
        var frame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = list }.Res(Border.BorderBrushProperty, "Line");
        SetBody(new StackPanel { Spacing = 12, Children = { search, frame, status } });
        delete.Click += (_, _) => Delete();
        SetButtons("Готово", delete);
        search.TextChanged += (_, _) => Show();
        Opened += (_, _) => { Load(); search.Focus(); };
    }

    internal void Load()
    {
        try { file = KnownHostsFile.Load(path); }
        catch (Exception error) when (SshManager.Theme.IsFileError(error)) { file = null; status.Text = error.Message; }
        Show();
    }

    private void Show()
    {
        list.Items.Clear();
        delete.Tag = null;
        delete.Content = "Удалить выбранные";
        if (file == null) return;
        var entries = file.Search(search.Text?.Trim() ?? "");
        foreach (var entry in entries)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110,2*"), ColumnSpacing = 10 };
            grid.Children.Add(UiKit.Text(entry.Display, 13, FontWeight.Medium).With(text => text.TextTrimming = TextTrimming.CharacterEllipsis));
            var type = UiKit.Text(entry.KeyType, 12, color: "Muted");
            Grid.SetColumn(type, 1);
            grid.Children.Add(type);
            var print = UiKit.Text(entry.Fingerprint, 12, color: "Muted").With(text =>
            {
                text.FontFamily = new FontFamily("JetBrains Mono, Cascadia Mono, Consolas, Menlo, monospace");
                text.TextTrimming = TextTrimming.CharacterEllipsis;
            });
            Grid.SetColumn(print, 2);
            grid.Children.Add(print);
            list.Items.Add(new ListBoxItem { Content = grid, Tag = entry, Padding = new Thickness(10, 6) });
        }
        status.Text = entries.Count == 0 ? (file.Entries.Count == 0 ? "Файл пуст или ещё не создан." : "Ничего не найдено.") : "Ключей: " + entries.Count;
    }

    private void Delete()
    {
        var chosen = list.SelectedItems?.Cast<ListBoxItem>().Select(item => (KnownHostEntry)item.Tag).ToList() ?? new();
        if (chosen.Count == 0 || file == null) { status.Text = "Выберите ключи в списке."; return; }
        if (delete.Tag == null) { delete.Tag = true; delete.Content = "Удалить " + chosen.Count + " без возврата?"; delete.Foreground = UiKit.Offline; return; }
        try
        {
            file.Remove(chosen);
            Load();
            status.Text = "Удалено ключей: " + chosen.Count + ". При следующем подключении ssh спросит о ключе сервера.";
        }
        catch (Exception error) when (SshManager.Theme.IsFileError(error)) { ShowError(error.Message); }
        delete.ClearValue(ForegroundProperty);
    }

    protected override void Save() { }

    internal int CountForTest(string query) { search.Text = query; Show(); return list.Items.Count; }
    internal void SelectAllForTest() => list.SelectAll();
    internal void DeleteForTest() { delete.Tag = true; Delete(); }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteManager.Catalog;

namespace RemoteManager.Ui;

/// <summary>«Серверы» (docs/ui-spec.md §2.2, mockup A): protocol switch, search, folding groups, status dots.</summary>
internal sealed class ServerColumn : Border
{
    private readonly ServerCatalog catalog;
    private readonly StackPanel list = new() { Spacing = 2 };
    private readonly TextBox search;
    private readonly List<Button> segments = new();
    private ServerKind? kind;
    private ServerItem selected;

    internal ServerCatalog Catalog => catalog;
    public event Action<ServerItem> Open;
    /// <summary>«⋯» of the column: the window shows import, backups and known hosts.</summary>
    public event Action<Control> MenuRequested;
    public event Action<ServerItem> Selected;
    /// <summary>Right click (or the menu key) on a server: the window shows its menu.</summary>
    public event Action<ServerItem, Control> ServerMenuRequested;
    private readonly List<(ServerItem Item, Button Row)> rows = new();

    public ServerColumn(ServerCatalog catalog)
    {
        this.catalog = catalog;
        Width = 264;
        BorderThickness = new Thickness(0, 0, 1, 0);
        this.Res(BackgroundProperty, "Side").Res(BorderBrushProperty, "Line");

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(16, 16, 12, 0) };
        head.Children.Add(UiKit.Caps("Серверы"));
        var more = new Button { Content = "⋯", Classes = { "quiet" }, Width = 28, Height = 28, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(more, "Меню серверов");
        more.Click += (_, _) => MenuRequested?.Invoke(more);
        Grid.SetColumn(more, 1);
        head.Children.Add(more);

        var switcher = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(3), Margin = new Thickness(16, 12, 16, 0) }.Res(BackgroundProperty, "Chip");
        var cells = new UniformGrid { Columns = 4 };
        foreach (var (label, value) in new (string, ServerKind?)[] { ("Все", null), ("SSH", ServerKind.Ssh), ("RDP", ServerKind.Rdp), ("VNC", ServerKind.Vnc) })
        {
            var button = new Button { Content = label, Classes = { "segment" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => { kind = value; Refresh(); };
            segments.Add(button);
            cells.Children.Add(button);
        }
        switcher.Child = cells;

        search = new TextBox { Watermark = "Найти сервер", Margin = new Thickness(16, 12, 16, 4), Classes = { "search" } };
        search.TextChanged += (_, _) => Refresh();

        var scroll = new ScrollViewer { Content = list, Padding = new Thickness(8, 4, 8, 12) };
        var layout = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(switcher, Dock.Top);
        DockPanel.SetDock(search, Dock.Top);
        layout.Children.Add(head);
        layout.Children.Add(switcher);
        layout.Children.Add(search);
        layout.Children.Add(scroll);
        Child = layout;
        Refresh();
    }

    public void FocusSearch() => search.Focus();

    private void Select(ServerItem item)
    {
        selected = item;
        foreach (var (each, row) in rows) row.Classes.Set("selected", ReferenceEquals(each, item));
        Selected?.Invoke(item);
    }

    private readonly List<(ServerItem Item, Action Handler)> watched = new();

    private void Watch(ServerItem item, Action handler)
    {
        item.Changed += handler;
        watched.Add((item, handler));
    }

    public void Refresh()
    {
        foreach (var (item, handler) in watched) item.Changed -= handler;
        watched.Clear();
        for (int i = 0; i < segments.Count; i++)
            segments[i].Classes.Set("selected", i == (kind switch { null => 0, ServerKind.Ssh => 1, ServerKind.Rdp => 2, _ => 3 }));
        list.Children.Clear();
        rows.Clear();
        var sections = catalog.Sections(kind, search.Text);
        if (sections.Count == 0)
            list.Children.Add(UiKit.Text(string.IsNullOrWhiteSpace(search.Text) ? "Серверов пока нет." : "Серверы не найдены.", 13, color: "Muted").With(text => text.Margin = new Thickness(8, 12)));
        foreach (var section in sections)
        {
            bool folded = section.Key != "search" && catalog.Groups.Collapsed.Contains(section.Key);
            if (section.Key != "search") list.Children.Add(Header(section, folded));
            if (!folded) foreach (var item in section.Items) list.Children.Add(Row(item, section.Key));
        }
    }

    private Control Header(ServerSection section, bool folded)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Height = 28, Margin = new Thickness(8, 8, 8, 0) };
        row.Children.Add(UiKit.Text(folded ? "▸" : "▾", 11, color: "Muted"));
        var color = UiKit.TabColor(section.ColorId);
        if (color != null) row.Children.Add(UiKit.Dot(color));
        row.Children.Add(UiKit.Text(section.Title, 12, FontWeight.SemiBold, "Muted"));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(row);
        var count = UiKit.Text(section.Items.Count.ToString(), 12, FontWeight.Medium, "Muted").With(text => text.Margin = new Thickness(0, 8, 8, 0));
        Grid.SetColumn(count, 1);
        grid.Children.Add(count);
        var button = UiKit.Flat(grid);
        button.Click += (_, _) => { catalog.SetFolded(section.Key, !folded); Refresh(); };
        return button;
    }

    private Control Row(ServerItem item, string section)
    {
        var dot = UiKit.Dot(UiKit.StatusBrush(item));
        var name = UiKit.Text((item.Favorite && section != SshManager.Groups.FavoritesSection ? "★ " : "") + item.Name, 14, FontWeight.Medium);
        var address = UiKit.Text(item.Address, 12, color: "Muted");
        var texts = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center, Children = { name, address } };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(8, 6), ColumnSpacing = 10 };
        grid.Children.Add(dot);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var chip = UiKit.Chip(item.KindLabel);
        Grid.SetColumn(chip, 2);
        grid.Children.Add(chip);

        var button = UiKit.Flat(grid, "flat row");
        button.Classes.Set("selected", ReferenceEquals(item, selected));
        ToolTip.SetTip(button, item.Name + " · " + item.StatusText);
        // Selecting only marks the rows: rebuilding the list here replaced the row under the mouse, so the second
        // click of a double click landed on a new row and nothing opened.
        button.Click += (_, _) => Select(item);
        button.DoubleTapped += (_, e) => { Open?.Invoke(item); e.Handled = true; };
        button.ContextRequested += (_, e) => { Select(item); ServerMenuRequested?.Invoke(item, button); e.Handled = true; };
        rows.Add((item, button));
        button.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Open?.Invoke(item); e.Handled = true; } };
        Watch(item, () => { dot.Background = UiKit.StatusBrush(item); ToolTip.SetTip(button, item.Name + " · " + item.StatusText); });
        return button;
    }
}

internal static class ControlExtensions
{
    public static T With<T>(this T control, Action<T> change) { change(control); return control; }
}

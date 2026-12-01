using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteManager.Catalog;

namespace RemoteManager.Ui;

/// <summary>The workspace without sessions (mockup A): server cards with status, last connection and actions.</summary>
internal sealed class StartPage : ScrollViewer
{
    // A subclass gets no control theme of its own: without this it had no ScrollViewer template and did not scroll.
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    private readonly ServerCatalog catalog;
    private readonly TextBlock summary = UiKit.Text("", 14, color: "Muted");
    private readonly UniformGrid cards = new() { Columns = 3 };
    private readonly List<Button> filters = new();
    private string filter = "all";

    public event Action<ServerItem> Connect;
    public event Action<ServerItem> Files;
    public event Action AddServer;
    /// <summary>«⋯» of a card: the window shows the server menu under it.</summary>
    public event Action<ServerItem, Control> Menu;

    public StartPage(ServerCatalog catalog)
    {
        this.catalog = catalog;
        var title = UiKit.Text("Серверы", 28, FontWeight.SemiBold);
        title.LetterSpacing = -0.5;
        var heading = new StackPanel { Spacing = 4, Children = { title, summary } };
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Bottom };
        foreach (var (label, value) in new[] { ("Все", "all"), ("Недавние", "recent"), ("Избранное", "favorites") })
        {
            var chip = new Button { Content = label, Classes = { "pill" } };
            chip.Click += (_, _) => { filter = value; Refresh(); };
            filters.Add(chip);
            chips.Children.Add(chip);
        }
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(heading);
        Grid.SetColumn(chips, 1);
        top.Children.Add(chips);

        cards.Margin = new Thickness(-8);
        var body = new StackPanel { Spacing = 24, MaxWidth = 1080, Margin = new Thickness(40, 32), Children = { top, cards } };
        Content = body;
        top.RowDefinitions = new RowDefinitions("Auto,Auto");
        SizeChanged += (_, e) =>
        {
            cards.Columns = Math.Max(1, Math.Min(3, (int)((e.NewSize.Width - 80) / 270)));
            // Narrow workspace: the filters go under the heading so the summary keeps its full line.
            bool narrow = e.NewSize.Width < 760;
            Grid.SetColumn(chips, narrow ? 0 : 1);
            Grid.SetRow(chips, narrow ? 1 : 0);
            chips.Margin = new Thickness(0, narrow ? 14 : 0, 0, 0);
        };
        Refresh();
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
        for (int i = 0; i < filters.Count; i++) filters[i].Classes.Set("selected", new[] { "all", "recent", "favorites" }[i] == filter);
        var servers = catalog.Servers.Where(item => filter switch { "recent" => item.LastUsed > 0, "favorites" => item.Favorite, _ => true })
            .OrderByDescending(item => item.Favorite).ThenByDescending(item => item.LastUsed).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
        cards.Children.Clear();
        if (catalog.Servers.Count == 0)
        {
            cards.Columns = 1;
            cards.Children.Add(Empty());
        }
        foreach (var item in servers) cards.Children.Add(Card(item));
        UpdateSummary();
    }

    private DateTime checkedAt;

    public void UpdateSummary(DateTime? round = null)
    {
        if (round != null) checkedAt = round.Value;
        int online = catalog.Servers.Count(item => item.Probe && item.State == ServerState.Online);
        int offline = catalog.Servers.Count(item => item.Probe && item.State == ServerState.Offline);
        summary.Text = catalog.Problem != null ? "Не удалось прочитать настройки: " + catalog.Problem
            : catalog.Servers.Count == 0 ? "Добавьте первый сервер или перенесите подключения из других программ."
            : checkedAt == default ? $"Серверов: {catalog.Servers.Count} · проверка доступности…"
            : $"{online} в сети · {offline} недоступно · проверено в {checkedAt:HH:mm}";
    }

    private Control Empty()
    {
        var add = new Button { Content = "+ Добавить сервер", Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += (_, _) => AddServer?.Invoke();
        return new StackPanel { Spacing = 12, Margin = new Thickness(8, 24), Children =
        {
            UiKit.Text("Добавьте первый сервер", 20, FontWeight.SemiBold),
            UiKit.Text("SSH-серверы сохраняются в ~/.ssh/config, RDP и VNC — в настройках приложения.", 14, color: "Muted"),
            add
        } };
    }

    private Control Card(ServerItem item)
    {
        var dot = UiKit.Dot(UiKit.StatusBrush(item));
        var status = UiKit.Text(item.StatusText, 12, color: "Muted");
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, status } });
        var chip = UiKit.Chip(item.KindLabel);
        Grid.SetColumn(chip, 1);
        top.Children.Add(chip);

        var name = UiKit.Text((item.Favorite ? "★ " : "") + item.Name, 16, FontWeight.SemiBold);
        // The card always shows the port (the column hides the standard SSH one).
        var address = UiKit.Text(item.Address + (item.Kind == ServerKind.Ssh && item.Port == 22 ? ":22" : ""), 12, color: "Muted");
        address.FontFamily = new FontFamily("JetBrains Mono, Cascadia Mono, Consolas, Menlo, monospace");
        var last = UiKit.Text(item.LastText, 12, color: "Muted");

        var connect = new Button { Content = "Подключиться", Classes = { "soft" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        connect.Click += (_, _) => Connect?.Invoke(item);
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        actions.Children.Add(connect);
        if (item.Kind == ServerKind.Ssh)
        {
            var files = new Button { Content = "Файлы", Classes = { "outline" } };
            files.Click += (_, _) => Files?.Invoke(item);
            Grid.SetColumn(files, 1);
            actions.Children.Add(files);
        }
        var more = new Button { Content = "⋯", Classes = { "outline" }, Width = 34 };
        more.Click += (_, _) => Menu?.Invoke(item, more);
        ToolTip.SetTip(more, "Действия с сервером");
        Grid.SetColumn(more, 2);
        actions.Children.Add(more);

        var card = new Border
        {
            CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(18), Margin = new Thickness(8),
            Child = new StackPanel { Spacing = 14, Children = { top, new StackPanel { Spacing = 2, Children = { name, address } }, last, actions } }
        }.Res(BackgroundProperty, "Surface").Res(BorderBrushProperty, "Line");
        Watch(item, () => { dot.Background = UiKit.StatusBrush(item); status.Text = item.StatusText; last.Text = item.LastText; });
        return card;
    }
}

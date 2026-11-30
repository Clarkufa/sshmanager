using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteManager.Catalog;
using RemoteManager.Terminal;

namespace RemoteManager.Ui;

/// <summary>An open connection: its server and the terminal it runs in.</summary>
internal sealed class Session
{
    public readonly ServerItem Server;
    public readonly string Title;
    public readonly TerminalView View = new();

    public Session(ServerItem server, string title) { Server = server; Title = title; }

    public bool Running => View.IsRunning;
    public string State => Running ? "подключён" : "завершён";
}

/// <summary>«Сеансы» (mockup B): type, name and state of every open session; the shown one is highlighted.</summary>
internal sealed class SessionsColumn : Border
{
    private readonly StackPanel list = new() { Spacing = 2 };
    private readonly TextBlock title = UiKit.Caps("Сеансы");

    public event Action<Session> Show;
    public event Action NewSession;

    public SessionsColumn()
    {
        Width = 232;
        BorderThickness = new Thickness(0, 0, 1, 0);
        this.Res(BackgroundProperty, "Bg").Res(BorderBrushProperty, "Line");
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(16, 16, 12, 8) };
        head.Children.Add(title);
        var add = new Button { Content = "+", Classes = { "quiet" }, Width = 28, Height = 28, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(add, "Новый сеанс");
        add.Click += (_, _) => NewSession?.Invoke();
        Grid.SetColumn(add, 1);
        head.Children.Add(add);
        var layout = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        layout.Children.Add(head);
        layout.Children.Add(new ScrollViewer { Content = list, Padding = new Thickness(8, 0, 8, 8) });
        Child = layout;
        Refresh(Array.Empty<Session>(), null);
    }

    public void Refresh(IReadOnlyList<Session> sessions, Session shown)
    {
        title.Text = ("Сеансы · " + sessions.Count).ToUpperInvariant();
        list.Children.Clear();
        if (sessions.Count == 0)
            list.Children.Add(UiKit.Text("Открытых сеансов нет. Дважды щёлкните сервер слева.", 13, color: "Muted").With(text => { text.TextWrapping = TextWrapping.Wrap; text.Margin = new Thickness(8, 4); }));
        foreach (var session in sessions)
        {
            var badge = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Child = UiKit.Text(session.Server.KindLabel, 11, FontWeight.Bold, "Muted").With(text => text.HorizontalAlignment = HorizontalAlignment.Center) }
                .Res(Border.BackgroundProperty, "Chip");
            var state = new TextBlock { Text = session.State, FontSize = 12, Foreground = session.Running ? UiKit.Online : UiKit.Unknown };
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { UiKit.Text(session.Title, 14, FontWeight.Medium), state } };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, Margin = new Thickness(8) };
            grid.Children.Add(badge);
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);
            var button = UiKit.Flat(grid, "flat row");
            button.Classes.Set("selected", ReferenceEquals(session, shown));
            button.Click += (_, _) => Show?.Invoke(session);
            list.Children.Add(button);
        }
    }
}

/// <summary>One panel of the workspace (mockup B): header with status, name, address, «Разделить», «×».</summary>
internal sealed class WorkspacePanel : Border
{
    private readonly ContentControl body = new();
    private readonly TextBlock name = UiKit.Text("", 14, FontWeight.SemiBold), address = UiKit.Text("", 12, color: "Muted");
    private readonly Border dot = UiKit.Dot(UiKit.Unknown);
    public Session Session { get; private set; }

    public event Action<WorkspacePanel> Activated, Split, Closed;

    public WorkspacePanel()
    {
        CornerRadius = new CornerRadius(12);
        BorderThickness = new Thickness(1);
        ClipToBounds = true;
        Classes.Add("panel");
        this.Res(BackgroundProperty, "Surface");

        var split = new Button { Content = "Разделить", Classes = { "outline" }, Height = 26, FontSize = 12 };
        split.Click += (_, _) => Split?.Invoke(this);
        var close = new Button { Content = "×", Classes = { "quiet" }, Width = 26, Height = 26, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(close, "Закрыть панель");
        close.Click += (_, _) => Closed?.Invoke(this);
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"), ColumnSpacing = 10, Height = 40, Margin = new Thickness(12, 0, 8, 0) };
        head.Children.Add(dot);
        Grid.SetColumn(name, 1);
        head.Children.Add(name);
        Grid.SetColumn(address, 2);
        head.Children.Add(address);
        Grid.SetColumn(split, 3);
        head.Children.Add(split);
        Grid.SetColumn(close, 4);
        head.Children.Add(close);
        var header = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = head }.Res(Border.BorderBrushProperty, "Line");

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        layout.Children.Add(body);
        Child = layout;
        PointerPressed += (_, _) => Activated?.Invoke(this);
        Show(null);
    }

    public void Show(Session session)
    {
        if (Session != null && ReferenceEquals(body.Content, Session.View)) body.Content = null;
        Session = session;
        if (session == null)
        {
            name.Text = "Пустая панель";
            address.Text = "выберите сеанс или сервер";
            dot.Background = UiKit.Unknown;
            body.Content = UiKit.Text("Дважды щёлкните сервер слева или выберите открытый сеанс.", 14, color: "Muted").With(text => { text.HorizontalAlignment = HorizontalAlignment.Center; });
            return;
        }
        name.Text = session.Title;
        address.Text = session.Server.KindLabel + " · " + session.Server.Address;
        dot.Background = session.Running ? UiKit.Online : UiKit.Unknown;
        if (session.View.Parent is ContentControl previous) previous.Content = null;
        body.Content = session.View;
    }

    public void SetActive(bool active) => Classes.Set("active", active);
}

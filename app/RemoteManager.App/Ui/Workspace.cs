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

    /// <summary>Starts the program again in the same terminal (set by the main window).</summary>
    public Action Reconnect;
    /// <summary>When an automatic reconnect is due (after a lost connection, if enabled in the settings).</summary>
    public DateTime? ReconnectAt;

    public bool Running => View.IsRunning;
    /// <summary>ssh exits with 255 when the connection failed or dropped (Windows OpenSSH: −1).</summary>
    public bool Lost => !Running && View.ExitCode is 255 or -1;
    public bool Failed => !Running && View.ExitCode is int code && code != 0;

    public string State => Running ? "подключён"
        : ReconnectAt is DateTime at ? "переподключение через " + Math.Max(1, (int)Math.Ceiling((at - DateTime.UtcNow).TotalSeconds)) + " с"
        : Lost ? "связь потеряна"
        : Failed ? "ошибка, код " + View.ExitCode
        : "завершён";

    public IBrush StateBrush => Running ? UiKit.Online : Lost || Failed ? UiKit.Offline : UiKit.Unknown;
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
            var state = new TextBlock { Text = session.State, FontSize = 12, Foreground = session.StateBrush };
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
    private readonly Grid stage = new();
    private readonly Border banner;
    private readonly TextBlock bannerTitle = UiKit.Text("", 14, FontWeight.SemiBold), bannerText = UiKit.Text("", 13, color: "Muted");
    private readonly Button again = new() { Content = "Переподключить", Classes = { "primary" } };
    private readonly Button dismiss = new() { Content = "Закрыть сеанс", Classes = { "outline" }, Height = 34, Padding = new Thickness(14, 0) };
    public Session Session { get; private set; }

    public event Action<WorkspacePanel> Activated, Split, Closed;
    /// <summary>«Команды» pressed: the window shows the saved commands under this button.</summary>
    public event Action<WorkspacePanel, Control> Commands;
    private readonly Button commands = new() { Content = "Команды", Classes = { "outline" }, Height = 26, FontSize = 12 };
    /// <summary>«Закрыть сеанс» (or «Отмена» while an automatic reconnect counts down).</summary>
    public event Action<Session> CloseSession;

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
        commands.Click += (_, _) => Commands?.Invoke(this, commands);
        ToolTip.SetTip(commands, "Сохранённые команды");
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto,Auto"), ColumnSpacing = 10, Height = 40, Margin = new Thickness(12, 0, 8, 0) };
        head.Children.Add(dot);
        Grid.SetColumn(name, 1);
        head.Children.Add(name);
        Grid.SetColumn(address, 2);
        head.Children.Add(address);
        Grid.SetColumn(commands, 3);
        head.Children.Add(commands);
        Grid.SetColumn(split, 4);
        head.Children.Add(split);
        Grid.SetColumn(close, 5);
        head.Children.Add(close);
        var header = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = head }.Res(Border.BorderBrushProperty, "Line");

        // The bar over the bottom of a finished session: what happened and what to do (the last output stays visible).
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { dismiss, again } };
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16 };
        bar.Children.Add(new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { bannerTitle, bannerText } });
        Grid.SetColumn(actions, 1);
        bar.Children.Add(actions);
        banner = new Border
        {
            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(16, 12), Margin = new Thickness(16),
            VerticalAlignment = VerticalAlignment.Bottom, Child = bar, IsVisible = false,
        }.Res(Border.BackgroundProperty, "Surface").Res(Border.BorderBrushProperty, "Line");
        again.Click += (_, _) => Session?.Reconnect?.Invoke();
        dismiss.Click += (_, _) =>
        {
            if (Session == null) return;
            if (Session.ReconnectAt != null) { Session.ReconnectAt = null; UpdateState(); }
            else CloseSession?.Invoke(Session);
        };
        stage.Children.Add(body);
        stage.Children.Add(banner);

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        layout.Children.Add(stage);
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
            banner.IsVisible = false;
            commands.IsVisible = false;
            body.Content = UiKit.Text("Дважды щёлкните сервер слева или выберите открытый сеанс.", 14, color: "Muted").With(text => { text.HorizontalAlignment = HorizontalAlignment.Center; });
            return;
        }
        name.Text = session.Title;
        address.Text = session.Server.KindLabel + " · " + session.Server.Address;
        if (session.View.Parent is ContentControl previous) previous.Content = null;
        body.Content = session.View;
        commands.IsVisible = session.Server.Kind == ServerKind.Ssh;
        UpdateState();
    }

    /// <summary>Status dot and the bar of a finished session; called when it ends, reconnects or counts down.</summary>
    public void UpdateState()
    {
        if (Session == null) return;
        var session = Session;
        dot.Background = session.StateBrush;
        banner.IsVisible = !session.Running;
        if (session.Running) return;
        int? code = session.View.ExitCode;
        if (session.ReconnectAt != null)
        {
            bannerTitle.Text = "Связь потеряна";
            bannerText.Text = "Переподключение через " + session.State.Split(' ')[^2] + " с…";
            again.Content = "Сейчас";
            dismiss.Content = "Отмена";
            return;
        }
        again.Content = "Переподключить";
        dismiss.Content = "Закрыть сеанс";
        (bannerTitle.Text, bannerText.Text) = session.Lost
            ? ("Связь потеряна", "Сервер недоступен или соединение оборвалось. Enter — переподключиться.")
            : session.Failed
                ? ("Ошибка подключения", "ssh завершился с кодом " + code + ". Enter — попробовать снова.")
                : ("Сеанс завершён", "Enter — подключиться снова.");
    }

    public void SetActive(bool active) => Classes.Set("active", active);
}

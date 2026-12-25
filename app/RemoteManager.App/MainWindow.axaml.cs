using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using RemoteManager.Catalog;
using RemoteManager.Files;
using RemoteManager.Terminal;
using RemoteManager.Ui;
using SshManager;

namespace RemoteManager;

/// <summary>
/// The 2.0 main window (docs/ui-spec.md §2 and §2.0): «Серверы», «Сеансы», a workspace with the start page or one
/// or two panels. `--ssh-dir DIR` and `--settings-dir DIR` point it at other files (tests and screenshots use demo
/// data there, never the user's).
/// </summary>
public partial class MainWindow : Window
{
    private readonly ServerCatalog catalog;
    private readonly ServerColumn servers;
    private readonly SessionsColumn sessionsColumn = new();
    private readonly StartPage start;
    private readonly List<Session> sessions = new();
    private readonly List<WorkspacePanel> panels = new();
    private readonly Grid panelGrid = new() { Margin = new Thickness(8) };
    private readonly bool customSsh;
    private readonly StatusChecker status;
    private WorkspacePanel active;

    public MainWindow() : this(Array.Empty<string>()) { }

    public MainWindow(string[] args)
    {
        InitializeComponent();
        CoreSetup.Initialize();
        string sshDirectory = Option(args, "--ssh-dir"), settings = Option(args, "--settings-dir");
        customSsh = sshDirectory != null;
        var tabs = Path.Combine(settings ?? AppPaths.SettingsFolder, "tabs.xml");
        if (settings == null && OperatingSystem.IsLinux())
        {
            try { LinuxSettingsMigration.MigrateIfNeeded(AppPaths.LinuxSettingsFile, tabs); }
            catch (Exception error) when (SshManager.Theme.IsFileError(error) || error is System.Text.Json.JsonException) { }
        }
        catalog = new ServerCatalog(sshDirectory ?? SshManager.Terminal.SshDirectory, tabs);
        catalog.Load();
        ApplyTerminalFont();

        servers = new ServerColumn(catalog);
        DockPanel.SetDock(servers, Dock.Left);
        DockPanel.SetDock(sessionsColumn, Dock.Left);
        Columns.Children.Insert(0, servers);
        Columns.Children.Insert(1, sessionsColumn);
        start = new StartPage(catalog);

        servers.Open += item => OpenServer(item);
        servers.MenuRequested += anchor => DataMenu().ShowAt(anchor);
        start.Connect += item => OpenServer(item);
        start.Files += item => OpenFiles(item);
        start.AddServer += () => EditServer(null);
        start.Menu += (item, anchor) => ServerMenu(item).ShowAt(anchor);
        servers.ServerMenuRequested += (item, anchor) => ServerMenu(item).ShowAt(anchor, showAtPointer: true);
        sessionsColumn.MenuRequested += (session, anchor) => SessionMenu(session).ShowAt(anchor, showAtPointer: true);
        sessionsColumn.HideRequested += () => SetSessionsVisible(false);
        sessionsColumn.IsVisible = !ReadUiFlag("sessions-hidden");
        sessionsColumn.Show += ShowSession;
        sessionsColumn.NewSession += () => servers.FocusSearch();
        AddButton.Click += (_, _) => EditServer(null);
        SettingsButton.Click += (_, _) => OpenSettings();
        ThemeButton.Click += (_, _) => SaveTheme(ActualThemeVariant != ThemeVariant.Dark);
        SettingsButton.Content = UiKit.Icon(UiKit.Gear);
        ThemeButton.Content = UiKit.Icon(UiKit.Moon);
        if (catalog.Groups.DarkTheme) SetTheme(true);
        ShowWorkspace();

        status = new StatusChecker(catalog);
        status.Updated += () => start.UpdateSummary(status.LastRound);
        if (!args.Contains("--no-status")) Opened += (_, _) => status.CheckNow();
        Closed += (_, _) => status.Dispose();

        if (OperatingSystem.IsMacOS()) PaletteHint.Text = "⌘F";
        palette.Dismissed += ClosePalette;
        Overlay.Children.Add(palette);
        SearchButton.Click += (_, _) => OpenPalette();
        // Ctrl+F (⌘F on macOS) opens the search before the terminal sees the key.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.KeyModifiers == command && e.Key == Key.F) { if (Overlay.IsVisible) ClosePalette(); else OpenPalette(); e.Handled = true; }
            // Ctrl+Alt+Enter: a desktop panel in or out of full screen (as in 1.x).
            else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt) && e.Key == Key.Enter && (fullScreen ?? active) is { Session.Body: IDesktopView } desktopPanel)
            { ToggleFullScreen(desktopPanel); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var statusLine = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => UpdateStatus());
        statusLine.Start();
        Closed += (_, _) => { foreach (var session in sessions) session.Body.Stop(); };

        // Posted: closing the window inside Opened, before the app lifetime has started, throws.
        // `--layout-test REPORT`: sizes of the start page scroller (debugging).
        if (Option(args, "--layout-test") is { } layoutReport) Opened += async (_, _) =>
        {
            Width = 1280; Height = 720;
            await Task.Delay(1500);
            File.WriteAllText(layoutReport, $"start bounds {start.Bounds} extent {start.Extent} viewport {start.Viewport} offset {start.Offset} template {start.Presenter?.GetType().Name ?? "none"} vbar {start.VerticalScrollBarVisibility}\nworkspace {Workspace.Bounds} child {Workspace.Child?.GetType().Name}\n");
            Close();
        };
        if (Option(args, "--save-test") is { } saveReport) Opened += (_, _) => Dispatcher.UIThread.Post(() => SaveTest(saveReport), DispatcherPriority.Background);
        // `--vnc-live-test REPORT`: only the VNC part (direct and through the SSH tunnel of rm-bench, whose password
        // RM_TEST_PASSWORD is stored for the run), e.g. in WSL.
        if (Option(args, "--vnc-live-test") is { } vncReport) Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            var lines = new List<string>();
            PasswordTarget target = null;
            try
            {
                var bench = catalog.Servers.First(server => server.Kind == ServerKind.Ssh && server.Name == "rm-bench");
                target = PasswordTarget.From(bench.Ssh);
                var secret = SshPasswords.Encode(Environment.GetEnvironmentVariable("RM_TEST_PASSWORD") ?? "");
                try { SshPasswords.Set(target, secret); } finally { SshPasswords.Clear(secret); }
                await VncLiveTest((what, ok) => lines.Add((ok ? "ok   " : "FAIL ") + what), async (condition, seconds) =>
                {
                    var until = DateTime.UtcNow.AddSeconds(seconds);
                    while (DateTime.UtcNow < until) { if (condition()) return true; await Task.Delay(100); }
                    return condition();
                });
            }
            catch (Exception error) { lines.Add("FAIL exception " + error); }
            finally { if (target != null) try { SshPasswords.Set(target, null); } catch (Exception) { } }
            File.WriteAllLines(vncReport, lines);
            Close();
        }, DispatcherPriority.Background);
        // `--rdp-live-test REPORT`: only the RDP part (RM_TEST_RDP_PASSWORD, RM_TEST_RDP_HOST), e.g. in WSL.
        if (Option(args, "--rdp-live-test") is { } rdpReport) Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            var lines = new List<string>();
            await RdpLiveTest((what, ok) => lines.Add((ok ? "ok   " : "FAIL ") + what), async (condition, seconds) =>
            {
                var until = DateTime.UtcNow.AddSeconds(seconds);
                while (DateTime.UtcNow < until) { if (condition()) return true; await Task.Delay(100); }
                return condition();
            });
            File.WriteAllLines(rdpReport, lines);
            Close();
        }, DispatcherPriority.Background);
        if (Option(args, "--ssh-live-test") is { } liveReport) Opened += (_, _) => Dispatcher.UIThread.Post(async () => await SshLiveTest(liveReport), DispatcherPriority.Background);
        int test = Array.IndexOf(args, "--echo-test");
        if (test >= 0 && test + 1 < args.Length)
            Opened += async (_, _) => await EchoTest(args[test + 1]);
        // `--screenshot PATH [--dark]`: the window as it opens, saved as PNG (with demo --ssh-dir/--settings-dir).
        var shot = Option(args, "--screenshot");
        // `--size WxH` (in device-independent pixels) and `--scale S`: a 1920×1080 screen at 150 % is --size 1280x720 --scale 1.5.
        if (Option(args, "--size")?.Split('x') is [var w, var h] && double.TryParse(w, out var width) && double.TryParse(h, out var height))
        {
            Width = Math.Max(MinWidth, width);
            Height = Math.Max(MinHeight, height);
            Dialog.ScreenHeightForTest = height;
        }
        if (double.TryParse(Option(args, "--scale"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale) && scale is >= 1 and <= 3)
            shotScale = scale;
        if (args.Contains("--dark")) SetTheme(true);
        if (shot != null)
            Opened += async (_, _) =>
            {
                await Task.Delay(args.Contains("--no-status") ? 1500 : 4500);
                if (Option(args, "--palette") is { } typed) { OpenPalette(); palette.TypeForTest(typed); await Task.Delay(1200); }
                // `--dialog server|edit|rdp|settings`: the dialog alone, as it opens.
                if (Option(args, "--dialog") is { } which)
                {
                    Window dialog = which switch
                    {
                        "settings" => new SettingsDialog(this, catalog, ActualThemeVariant == ThemeVariant.Dark),
                        "edit" => new ServerDialog(this, catalog, catalog.Servers.First(item => item.Kind == ServerKind.Ssh)),
                        "rdp" => new ServerDialog(this, catalog, kind: ServerKind.Rdp),
                        "import" => new ImportDialog(this, catalog).With(dialog => dialog.ShowFound(new List<FoundConnection>
                        {
                            new(false, "web-prod", "10.0.4.21", 22, "deploy", "", "PuTTY"),
                            new(true, "office-pc", "10.1.2.3", 3389, "ivan", "", "mRemoteNG"),
                            new(false, "build-server", "build.example.com", 5901, "", "", "MobaXterm", vnc: true),
                        })),
                        "hosts" => new KnownHostsDialog(this, catalog.SshDirectory),
                        _ => new ServerDialog(this, catalog),
                    };
                    dialog.Show(this);
                    await Task.Delay(700);
                    Screenshot(dialog, shot);
                    dialog.Close();
                    Close();
                    return;
                }
                Screenshot(this, shot);
                Close();
            };
        bool testRun = args.Any(arg => arg is "--screenshot" or "--save-test" or "--ssh-live-test" or "--echo-test" or "--rdp-live-test" or "--layout-test" or "--vnc-live-test");
        if (!testRun) SetUpTray();
        if (args.Length == 0) SingleInstance.Listen(() => Dispatcher.UIThread.Post(ShowFromTray));
        UpdateButton.Click += async (_, _) => await InstallUpdate();
        if (!testRun && !args.Contains("--no-status") && catalog.Groups.Preferences.CheckUpdates) Opened += async (_, _) => await CheckUpdates();
        UpdateStatus();
    }

    // --- tray: «Закрыть» hides the window when the setting says so (as in 1.x) -------------------------------

    private bool quitting;

    private void SetUpTray()
    {
        try
        {
            var icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://RemoteManager/Assets/AppMark.png")));
            Icon = icon;
            var open = new NativeMenuItem("Открыть Remote Manager");
            open.Click += (_, _) => ShowFromTray();
            var exit = new NativeMenuItem("Выход");
            exit.Click += (_, _) => { quitting = true; Close(); };
            var tray = new TrayIcon { Icon = icon, ToolTipText = "Remote Manager", Menu = new NativeMenu { Items = { open, new NativeMenuItemSeparator(), exit } } };
            tray.Clicked += (_, _) => ShowFromTray();
            TrayIcon.SetIcons(Application.Current!, new TrayIcons { tray });
            Closing += (_, e) =>
            {
                // Quitting (⌘Q, «Завершить» in the Dock, «Выход» of the tray), logging out, restarting and shutting
                // down always end the app: cancelling them here blocked a restart of the Mac.
                if (quitting || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown ||
                    !catalog.Groups.Preferences.CloseToTray) return;
                e.Cancel = true;
                Hide();
            };
            if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.ShutdownRequested += (_, _) => quitting = true;
            // macOS: a click on the Dock icon (or opening the app again) brings the hidden window back.
            if (Application.Current?.TryGetFeature(typeof(Avalonia.Controls.ApplicationLifetimes.IActivatableLifetime)) is Avalonia.Controls.ApplicationLifetimes.IActivatableLifetime activatable)
                activatable.Activated += (_, e) =>
                {
                    if (e.Kind == Avalonia.Controls.ApplicationLifetimes.ActivationKind.Reopen) Dispatcher.UIThread.Post(ShowFromTray);
                };
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or PlatformNotSupportedException) { /* no tray here */ }
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // --- updates of 2.x -----------------------------------------------------------------------------------

    private GitHubUpdates.Update update;
    private bool updating;

    /// <summary>On start: a newer release with the file for this kind of installation shows «Обновить до …».</summary>
    private async Task CheckUpdates()
    {
        try
        {
            update = await SelfUpdate.CheckAsync(AppVersion, CancellationToken.None);
            UpdateButton.IsVisible = update != null;
            if (update != null) UpdateButton.Content = "Обновить до " + update.Version;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException or IOException or InvalidDataException or KeyNotFoundException) { }
    }

    /// <summary>Asks, downloads (progress in the status line), installs and restarts, as 1.x did.</summary>
    private async Task InstallUpdate()
    {
        if (update == null || updating) return;
        int open = sessions.Count(session => session.Running);
        string text = "Скачать и установить Remote Manager " + update.Version + "? Приложение перезапустится" +
            (open > 0 ? ", открытые сеансы (" + open + ") закроются." : ".") + "\n\nЧто нового — на странице релиза.";
        int choice = await AskDialog.Show(this, "Обновление " + update.Version, text, "Обновить", "Что нового", "Позже");
        if (choice == 1) { await Launcher.LaunchUriAsync(new Uri(update.Page)); return; }
        if (choice != 0) return;
        updating = true;
        UpdateButton.IsEnabled = false;
        try
        {
            // Progress on the header button itself (the status line was easy to miss).
            UpdateButton.Content = "Загрузка 0 %";
            var progress = new Progress<int>(percent =>
            {
                UpdateButton.Content = "Загрузка " + percent + " %";
                StatusLeft.Text = "Загрузка обновления " + update.Version + ": " + percent + " %";
            });
            string file = await SelfUpdate.DownloadAsync(update, progress, CancellationToken.None);
            UpdateButton.Content = "Установка…";
            StatusLeft.Text = "Установка обновления " + update.Version + "…";
            await Task.Run(() => SelfUpdate.Install(update, file));
            SelfUpdate.Restart();
            quitting = true;
            foreach (var session in sessions) session.Body.Stop();
            (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
            // The new version starts only after this process has gone; never let it wait on a shutdown that stalls.
            _ = Task.Delay(3000).ContinueWith(_ => Environment.Exit(0), TaskScheduler.Default);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            StatusLeft.Text = "";
            UpdateButton.Content = "Обновить до " + update.Version;
            await AskDialog.Show(this, "Обновление не установлено", error.Message + "\n\nФайлы для установки вручную — на странице релиза.", "Закрыть");
        }
        finally
        {
            updating = false;
            UpdateButton.IsEnabled = true;
        }
    }

    // --- the «Сеансы» column can be hidden (remembered in ui-2.flags next to tabs.xml, a 2.0-only file) ---------

    private string UiFlags => Path.Combine(Path.GetDirectoryName(catalog.TabsFile)!, "ui-2.flags");

    private bool ReadUiFlag(string name)
    {
        try { return File.Exists(UiFlags) && File.ReadAllLines(UiFlags).Contains(name); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private void SetSessionsVisible(bool visible)
    {
        sessionsColumn.IsVisible = visible;
        try
        {
            var flags = File.Exists(UiFlags) ? File.ReadAllLines(UiFlags).Where(line => line != "sessions-hidden").ToList() : new List<string>();
            if (!visible) flags.Add("sessions-hidden");
            Directory.CreateDirectory(Path.GetDirectoryName(UiFlags)!);
            File.WriteAllLines(UiFlags, flags);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { StatusLeft.Text = error.Message; }
    }

    // --- «⋯» of «Серверы»: import, backups, known hosts ---------------------------------------------------

    private MenuFlyout DataMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Add(string text, Action run) { var item = new MenuItem { Header = text }; item.Click += (_, _) => run(); menu.Items.Add(item); }
        Add("Добавить сервер…", () => EditServer(null));
        Add("Импорт из других программ…", ImportOther);
        menu.Items.Add(new Separator());
        Add("Экспорт резервной копии…", () => RunBackup(() => Backups.Export(this, catalog)));
        Add("Импорт резервной копии…", () => RunBackup(async () => { if (await Backups.Import(this, catalog)) Reload(); }));
        menu.Items.Add(new Separator());
        Add("Известные хосты…", ShowKnownHosts);
        menu.Items.Add(new Separator());
        Add(sessionsColumn.IsVisible ? "Скрыть колонку «Сеансы»" : "Показать колонку «Сеансы»", () => SetSessionsVisible(!sessionsColumn.IsVisible));
        return menu;
    }

    private async void RunBackup(Func<Task> work)
    {
        try { await work(); }
        catch (Exception error) when (Backups.IsBackupError(error))
        {
            await AskDialog.Show(this, "Резервная копия", error.Message, "Закрыть");
        }
    }

    private async void ImportOther()
    {
        var dialog = new ImportDialog(this, catalog);
        await dialog.ShowDialog(this);
        if (!dialog.Saved) return;
        Reload();
        await AskDialog.Show(this, "Импорт из других программ", dialog.Report, "Готово");
    }

    private async void ShowKnownHosts() => await new KnownHostsDialog(this, catalog.SshDirectory).ShowDialog(this);

    private static string Option(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private void SetTheme(bool dark)
    {
        SshAskPass.Dark = dark;
        RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        // The icon shows where the button leads: the moon to the dark theme, the sun back to the light one.
        ThemeButton.Content = UiKit.Icon(dark ? UiKit.Sun : UiKit.Moon);
        ToolTip.SetTip(ThemeButton, dark ? "Светлая тема" : "Тёмная тема");
    }

    /// <summary>The theme button also remembers the choice in tabs.xml (as 1.x does).</summary>
    private void SaveTheme(bool dark)
    {
        SetTheme(dark);
        try { new GroupFile(catalog.TabsFile).Update(groups => groups.DarkTheme = dark); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { StatusLeft.Text = error.Message; }
    }

    // --- dialogs ------------------------------------------------------------------------------------------

    private async void EditServer(ServerItem item, ServerKind kind = ServerKind.Ssh)
    {
        var dialog = new ServerDialog(this, catalog, item, kind);
        await dialog.ShowDialog(this);
        if (dialog.Saved) Reload();
    }

    private async void OpenSettings()
    {
        var dialog = new SettingsDialog(this, catalog, ActualThemeVariant == ThemeVariant.Dark);
        await dialog.ShowDialog(this);
        if (!dialog.Saved) return;
        SetTheme(dialog.Dark);
        Reload();
    }

    /// <summary>«Настройки → Терминал» for new terminals and the open ones.</summary>
    private void ApplyTerminalFont()
    {
        TerminalView.Font = catalog.Groups.Preferences.TerminalFont;
        TerminalView.Points = catalog.Groups.Preferences.TerminalSize;
        foreach (var session in sessions) session.View?.ApplyFont(TerminalView.Font, TerminalView.Points);
    }

    /// <summary>After a dialog changed config or tabs.xml: read both again and redraw the columns and cards.</summary>
    private void Reload()
    {
        catalog.Load();
        ApplyTerminalFont();
        servers.Refresh();
        start.Refresh();
        status.CheckNow();
    }

    // --- command palette (docs/ui-spec.md §2.0.4)---------------------------------------------------------

    private readonly CommandPalette palette = new();
    private IInputElement focusBeforePalette;

    private void OpenPalette()
    {
        focusBeforePalette = FocusManager?.GetFocusedElement();
        Overlay.IsVisible = true;
        palette.Open(PaletteCommands());
    }

    private void ClosePalette()
    {
        if (!Overlay.IsVisible) return;
        Overlay.IsVisible = false;
        focusBeforePalette?.Focus();
    }

    private List<PaletteCommand> PaletteCommands()
    {
        var list = new List<PaletteCommand>();
        foreach (var item in catalog.Servers.OrderByDescending(item => item.LastUsed).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            list.Add(new PaletteCommand("Серверы", item.KindLabel, item.Name, item.Address + " · " + item.StatusText, "",
                () => OpenServer(item), () => { NewPanel(); OpenServer(item); }));
        foreach (var session in sessions)
            list.Add(new PaletteCommand("Открытые сеансы", session.Server.KindLabel, session.Title, session.State, "",
                () => ShowSession(session), () => { NewPanel(); ShowSession(session); }));
        foreach (var snippet in catalog.Groups.Snippets)
            list.Add(new PaletteCommand("Команды", ">_", snippet.Name, snippet.Command.Split('\n')[0], "", () => SendSnippet(snippet)));
        void Action(string title, string hint, string key, Action run) => list.Add(new PaletteCommand("Действия", "›", title, hint, key, run));
        Action("Новый сервер", "Добавить SSH, RDP или VNC", "", () => EditServer(null));
        if (active?.Session?.Server is ServerItem current && catalog.Servers.Contains(current))
            Action("Изменить «" + current.Name + "»", "Профиль сервера активной панели", "", () => EditServer(current));
        Action("Настройки", "Тема, терминал, поведение", "", OpenSettings);
        Action("Новая команда", "Сохранить команду для терминала", "", AddSnippet);
        Action("Импорт из других программ", "PuTTY, mRemoteNG, MobaXterm", "", ImportOther);
        Action("Экспорт резервной копии", "Серверы, ключи и пароли в один файл", "", () => RunBackup(() => Backups.Export(this, catalog)));
        Action("Импорт резервной копии", "Восстановить из .sshbackup или .zip", "", () => RunBackup(async () => { if (await Backups.Import(this, catalog)) Reload(); }));
        Action("Известные хосты", "Ключи серверов в known_hosts", "", ShowKnownHosts);
        Action(sessionsColumn.IsVisible ? "Скрыть колонку «Сеансы»" : "Показать колонку «Сеансы»", "Оформление окна", "", () => SetSessionsVisible(!sessionsColumn.IsVisible));
        if (update != null) Action("Обновить до " + update.Version, "Скачать и установить новую версию", "", () => _ = InstallUpdate());
        if (panels.Count == 1) Action("Разделить окно", "Вторая панель справа", "", () => { NewPanel(); ShowWorkspace(); });
        if (panels.Count > 0) Action("Закрыть панель", "Активная панель", "", () => ClosePanel(active));
        if (active?.Session is Session shown)
        {
            if (shown.View != null && shown.Server.Ssh != null)
                Action("Файлы «" + shown.Server.Name + "»", "Файлы сервера в соседней панели", "", () => OpenFiles(shown.Server, newPanel: true));
            Action("Закрыть сеанс «" + shown.Title + "»", "Завершить подключение", "", () => CloseSession(shown));
            if (!shown.Running && shown.Reconnect != null) Action("Переподключить «" + shown.Title + "»", "Запустить подключение снова", "", shown.Reconnect);
        }
        Action(ActualThemeVariant == ThemeVariant.Dark ? "Светлая тема" : "Тёмная тема", "Оформление окна", "", () => SaveTheme(ActualThemeVariant != ThemeVariant.Dark));
        Action("Проверить доступность", "Опросить серверы сейчас", "", () => status.CheckNow());
        Action("Найти в списке серверов", "Поле поиска в колонке «Серверы»", "", () => servers.FocusSearch());
        return list;
    }

    // --- saved commands (tabs.xml «snippets», shared with 1.x) ----------------------------------------------

    private bool broadcast;

    /// <summary>To the session of the active panel, or to every running SSH session when «Во все открытые сеансы» is on.</summary>
    private void SendSnippet(Snippet snippet)
    {
        var targets = broadcast ? sessions.Where(session => session.Running && session.View != null && session.Server.Kind == ServerKind.Ssh).ToList()
            : active?.Session is { Running: true, View: not null } current ? new List<Session> { current } : new List<Session>();
        if (targets.Count == 0) { StatusLeft.Text = "Нет открытого SSH-сеанса для команды «" + snippet.Name + "»."; return; }
        foreach (var target in targets) target.View.SendCommand(snippet.Command);
        active?.Session?.Content.Focus();
    }

    private async void AddSnippet()
    {
        var dialog = new SnippetDialog(this, catalog);
        await dialog.ShowDialog(this);
        if (dialog.Saved) Reload();
    }

    private void RemoveSnippet(Snippet snippet)
    {
        try
        {
            new GroupFile(catalog.TabsFile).Update(groups =>
            {
                int index = groups.Snippets.FindIndex(item => item.Name == snippet.Name && item.Command == snippet.Command);
                if (index >= 0) groups.Snippets.RemoveAt(index);
            });
            Reload();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { StatusLeft.Text = error.Message; }
    }

    private MenuFlyout CommandsMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        var saved = catalog.Groups.Snippets;
        if (saved.Count == 0) menu.Items.Add(new MenuItem { Header = "Сохранённых команд пока нет", IsEnabled = false });
        foreach (var snippet in saved)
        {
            var item = new MenuItem { Header = snippet.Name };
            ToolTip.SetTip(item, snippet.Command.Length > 300 ? snippet.Command[..300] + "…" : snippet.Command);
            item.Click += (_, _) => SendSnippet(snippet);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var everywhere = new MenuItem { Header = "Во все открытые сеансы", ToggleType = MenuItemToggleType.CheckBox, IsChecked = broadcast };
        everywhere.Click += (_, _) => broadcast = !broadcast;
        menu.Items.Add(everywhere);
        var add = new MenuItem { Header = "Добавить…" };
        add.Click += (_, _) => AddSnippet();
        menu.Items.Add(add);
        if (saved.Count > 0)
        {
            var remove = new MenuItem { Header = "Удалить" };
            foreach (var snippet in saved)
            {
                var item = new MenuItem { Header = snippet.Name };
                item.Click += (_, _) => RemoveSnippet(snippet);
                remove.Items.Add(item);
            }
            menu.Items.Add(remove);
        }
        return menu;
    }

    private void NewPanel()
    {
        if (panels.Count < 2) Activate(AddPanel());
    }

    // --- sessions and panels ------------------------------------------------------------------------------

    private void OpenServer(ServerItem item)
    {
        if (item.Kind == ServerKind.Vnc) { OpenVnc(item); return; }
        if (item.Kind == ServerKind.Rdp) { OpenRdp(item); return; }
        int same = sessions.Count(session => ReferenceEquals(session.Server, item));
        var opened = new Session(item, same == 0 ? item.Name : item.Name + " #" + (same + 1));
        if (!StartSsh(opened)) return;
        opened.Reconnect = () => { opened.ReconnectAt = null; if (StartSsh(opened)) opened.View.Focus(); SessionChanged(opened); };
        opened.View.Exited += () => SessionEnded(opened);
        opened.View.EnterAfterExit += () => opened.Reconnect();
        sessions.Add(opened);
        catalog.RecordRecent(item);
        servers.Refresh();
        ShowSession(opened);
    }

    /// <summary>
    /// Runs ssh for the session in its terminal. With a saved password the askpass of this app hands it to this
    /// ssh process only; other questions of ssh stay in the terminal.
    /// </summary>
    private bool StartSsh(Session session)
    {
        var item = session.Server;
        var arguments = customSsh ? new[] { "-F", catalog.ConfigPath, item.Name } : new[] { item.Name };
        SshAskPass askpass = null;
        Dictionary<string, string> environment = null;
        try
        {
            var target = item.Ssh == null ? null : PasswordTarget.From(item.Ssh);
            if (target != null && SshPasswords.Exists(target))
            {
                askpass = new SshAskPass(target) { InTerminal = true };
                environment = new Dictionary<string, string>();
                askpass.SetEnvironment((name, value) => environment[name] = value);
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            askpass?.Dispose();
            askpass = null;
            environment = null; // without the saved password ssh simply asks in the terminal
        }
        try { session.View.Start(SshManager.Terminal.SshExecutable(), arguments, session.Title, environment); }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
        {
            askpass?.Dispose();
            StatusLeft.Text = error.Message;
            return false;
        }
        if (askpass != null)
        {
            askpass.Listen(session.View.ProcessId);
            session.View.Exited += askpass.Dispose;
        }
        return true;
    }

    /// <summary>A lost connection reconnects by itself in 5 s when the setting is on and the session had been up for a while
    /// (a server refusing at once would otherwise loop).</summary>
    /// <summary>«Файлы» as a session of its own (in a second panel when asked): SFTP for SSH servers, TightVNC file
    /// transfer for a connected VNC desktop.</summary>
    private FilesView OpenFiles(ServerItem item, bool newPanel = false, Desktop.VncView desktop = null)
    {
        FilesView files;
        if (item.Kind == ServerKind.Vnc && desktop is { Ready: true })
        {
            var profile = item.Vnc;
            string password = desktop.Password;
            files = new FilesView(item, () => new TightVncFiles(profile, password), "TVNC");
        }
        else if (item.Kind == ServerKind.Ssh && item.Ssh != null)
        {
            var target = PasswordTarget.From(item.Ssh);
            string config = customSsh ? catalog.ConfigPath : null;
            files = new FilesView(item, () => new SftpClient(item.Name, target, config), "SFTP");
        }
        else { StatusLeft.Text = item.Kind == ServerKind.Vnc ? "Сначала подключитесь к рабочему столу VNC." : "Файлы доступны для SSH и VNC."; return null; }
        var opened = new Session(item, item.Name + " · файлы", files);
        opened.Reconnect = () => { opened.ReconnectAt = null; files.Connect(); SessionChanged(opened); };
        files.Exited += () => SessionEnded(opened);
        files.Connected += () => SessionChanged(opened);
        files.Connect();
        sessions.Add(opened);
        if (newPanel) NewPanel();
        ShowSession(opened);
        return files;
    }

    // --- full screen for a desktop panel: only that panel, the window over the whole screen ------------------

    private WorkspacePanel fullScreen;
    private WindowState stateBefore;

    private void ToggleFullScreen(WorkspacePanel panel)
    {
        bool enter = fullScreen == null;
        fullScreen = enter ? panel : null;
        if (enter) stateBefore = WindowState;
        WindowState = enter ? WindowState.FullScreen : stateBefore;
        Header.IsVisible = StatusBar.IsVisible = servers.IsVisible = sessionsColumn.IsVisible = !enter;
        foreach (var each in panels) each.IsVisible = !enter || ReferenceEquals(each, panel);
        panelGrid.Margin = new Thickness(enter ? 0 : 8);
        panel.SetFullScreen(enter);
        panel.Session?.Content.Focus();
    }

    /// <summary>UI tests: sign-in and password questions count as cancelled (no modal window that nobody closes).</summary>
    internal static bool NoPromptsForTests;

    /// <summary>Live tests only: accept the bench's self-signed RDP certificate without asking.</summary>
    private bool trustCertificatesForTest;

    /// <summary>An RDP desktop: embedded on Windows (FreeRDP worker), FreeRDP's own window elsewhere.</summary>
    private ISessionView OpenRdp(ServerItem item, bool newPanel = false)
    {
        Func<string, string, string, Task<(string User, string Domain, string Password)?>> login =
            (name, address, user) => NoPromptsForTests ? Task.FromResult<(string, string, string)?>(null) : RdpLogonDialog.Ask(this, name, address, user, item.Rdp.Domain);
        ISessionView body;
        Action connect;
        if (OperatingSystem.IsWindows())
        {
            var view = new Desktop.RdpView(item)
            {
                AskLogin = login,
                ConfirmCertificate = async (title, details) => trustCertificatesForTest ||
                    await AskDialog.Show(this, title, details + "\n\nПродолжить один раз?", "Продолжить", "Отмена") == 0,
            };
            body = view;
            connect = view.Connect;
        }
        else
        {
            var external = new Desktop.ExternalRdp(item) { AskLogin = login };
            body = external;
            connect = external.Connect;
        }
        int same = sessions.Count(session => ReferenceEquals(session.Server, item));
        var opened = new Session(item, same == 0 ? item.Name : item.Name + " #" + (same + 1), body);
        opened.Reconnect = () => { opened.ReconnectAt = null; connect(); SessionChanged(opened); };
        body.Exited += () => SessionEnded(opened);
        if (body is Desktop.RdpView rdp) rdp.Connected += () => SessionChanged(opened);
        sessions.Add(opened);
        catalog.RecordRecent(item);
        servers.Refresh();
        if (newPanel) NewPanel();
        ShowSession(opened);
        connect();
        return body;
    }

    /// <summary>A VNC desktop in a panel (through the SSH tunnel when the profile says so).</summary>
    private Desktop.VncView OpenVnc(ServerItem item, bool newPanel = false)
    {
        var view = new Desktop.VncView(item, customSsh ? catalog.ConfigPath : null)
        {
            AskPassword = () => NoPromptsForTests ? Task.FromResult<string>(null) : AskDialog.Input(this, "Пароль VNC", "Пароль для «" + item.Name + "». Сохранить его можно в окне сервера.", "", "Подключиться", secret: true),
        };
        int same = sessions.Count(session => ReferenceEquals(session.Server, item));
        var opened = new Session(item, same == 0 ? item.Name : item.Name + " #" + (same + 1), view);
        opened.Reconnect = () => { opened.ReconnectAt = null; view.Connect(); SessionChanged(opened); };
        view.Exited += () => SessionEnded(opened);
        view.Connected += () => SessionChanged(opened);
        sessions.Add(opened);
        catalog.RecordRecent(item);
        servers.Refresh();
        if (newPanel) NewPanel();
        ShowSession(opened);
        view.Connect();
        return view;
    }

    // --- context menus of servers and sessions (right click, «⋯» of a card) ---------------------------------

    private static MenuItem Item(string text, Action run, bool enabled = true)
    {
        var item = new MenuItem { Header = text, IsEnabled = enabled };
        item.Click += (_, _) => run();
        return item;
    }

    private MenuFlyout ServerMenu(ServerItem item)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Item("Подключиться", () => OpenServer(item)));
        menu.Items.Add(Item("Подключиться в новой панели", () => { NewPanel(); OpenServer(item); }));
        if (item.Kind == ServerKind.Ssh) menu.Items.Add(Item("Файлы", () => OpenFiles(item, newPanel: sessions.Count > 0)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Изменить…", () => EditServer(item)));
        menu.Items.Add(Item(item.Favorite ? "Убрать из избранного" : "В избранное", () => ChangeGroups(groups => groups.ToggleFavorite(item.Key))));
        var tabs = new MenuItem { Header = "Во вкладку" };
        foreach (var (id, name) in new[] { ((string)null, "Без вкладки") }.Concat(catalog.Groups.Items.Select(group => (group.Id, group.Name))))
        {
            var target = id;
            var entry = Item((item.TabId == id ? "✓ " : "") + name, () => ChangeGroups(groups =>
            {
                if (item.Kind == ServerKind.Rdp) groups.MoveDesktop(item.Rdp.Id, target);
                else if (item.Kind == ServerKind.Vnc) groups.MoveVnc(item.Vnc.Id, target);
                else groups.Move(item.Name, target);
            }), item.TabId != id);
            tabs.Items.Add(entry);
        }
        menu.Items.Add(tabs);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Удалить…", () => DeleteServer(item)));
        return menu;
    }

    private void ChangeGroups(Action<SshManager.Groups> change)
    {
        try { new GroupFile(catalog.TabsFile).Update(change); Reload(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException) { StatusLeft.Text = error.Message; }
    }

    private async void DeleteServer(ServerItem item)
    {
        string where = item.Kind == ServerKind.Ssh ? "Строка Host будет удалена из " + catalog.ConfigPath + "." : "Профиль будет удалён из настроек приложения.";
        if (await AskDialog.Show(this, "Удалить «" + item.Name + "»?", where + " Сохранённый пароль тоже будет удалён. Вернуть их можно только из резервной копии.", "Удалить", "Отмена") != 0) return;
        try { new ServerDialog(this, catalog, item).DeleteForTest(); Reload(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { StatusLeft.Text = error.Message; }
    }

    private MenuFlyout SessionMenu(Session session)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Item("Показать", () => ShowSession(session)));
        menu.Items.Add(Item("Показать в новой панели", () => { NewPanel(); ShowSession(session); }, panels.Count < 2 || !panels.Any(panel => ReferenceEquals(panel.Session, session))));
        if (!session.Running && session.Reconnect != null) menu.Items.Add(Item("Переподключить", session.Reconnect));
        menu.Items.Add(Item("Ещё один сеанс", () => { if (session.Body is FilesView) OpenFiles(session.Server); else OpenServer(session.Server); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(session.Running ? "Завершить сеанс" : "Закрыть сеанс", () => CloseSession(session)));
        return menu;
    }

    private void SessionEnded(Session session)
    {
        if (catalog.Groups.Preferences.AutoReconnect && session.Lost && session.Reconnect != null &&
            DateTime.UtcNow - session.Body.StartedAt > TimeSpan.FromSeconds(10))
            session.ReconnectAt = DateTime.UtcNow.AddSeconds(5);
        SessionChanged(session);
    }

    private void SessionChanged(Session session)
    {
        RefreshSessions();
        foreach (var panel in panels) if (ReferenceEquals(panel.Session, session)) panel.UpdateState();
    }

    private void CloseSession(Session session)
    {
        if (fullScreen?.Session == session) ToggleFullScreen(fullScreen);
        session.ReconnectAt = null;
        session.Body.Stop();
        sessions.Remove(session);
        // Its panels close; with no session left the start page comes back.
        foreach (var panel in panels.Where(panel => ReferenceEquals(panel.Session, session)).ToList()) ClosePanel(panel);
        if (sessions.Count == 0) foreach (var panel in panels.ToList()) ClosePanel(panel);
        RefreshSessions();
    }

    private void ShowSession(Session session)
    {
        if (panels.Count == 0) AddPanel();
        active.Show(session);
        ShowWorkspace();
        RefreshSessions();
        session.Content.Focus();
    }

    private WorkspacePanel AddPanel()
    {
        var panel = new WorkspacePanel();
        panel.Activated += Activate;
        panel.Split += _ => { if (panels.Count < 2) Activate(AddPanel()); ShowWorkspace(); };
        // «×» of a panel ends its session too (closing only the panel left the session running unseen).
        panel.Closed += closing => { if (closing.Session != null) CloseSession(closing.Session); else ClosePanel(closing); };
        panel.CloseSession += CloseSession;
        panel.Files += session => OpenFiles(session.Server, newPanel: true, desktop: session.Body as Desktop.VncView);
        panel.FullScreen += ToggleFullScreen;
        panel.Commands += (owner, anchor) => { Activate(owner); CommandsMenu().ShowAt(anchor); };
        panels.Add(panel);
        Activate(panel);
        return panel;
    }

    private void ClosePanel(WorkspacePanel panel)
    {
        if (fullScreen != null) ToggleFullScreen(fullScreen);
        panel.Show(null);
        panels.Remove(panel);
        if (ReferenceEquals(active, panel)) active = panels.LastOrDefault();
        if (active != null) Activate(active);
        ShowWorkspace();
        RefreshSessions();
    }

    private void Activate(WorkspacePanel panel)
    {
        active = panel;
        foreach (var each in panels) each.SetActive(ReferenceEquals(each, panel));
        RefreshSessions();
    }

    private void ShowWorkspace()
    {
        if (panels.Count == 0)
        {
            start.Refresh();
            Workspace.Child = start;
            return;
        }
        panelGrid.Children.Clear();
        panelGrid.ColumnDefinitions.Clear();
        for (int i = 0; i < panels.Count; i++)
        {
            if (i > 0)
            {
                panelGrid.ColumnDefinitions.Add(new ColumnDefinition(8, GridUnitType.Pixel));
                var splitter = new GridSplitter { Background = Avalonia.Media.Brushes.Transparent, ResizeDirection = GridResizeDirection.Columns };
                Grid.SetColumn(splitter, panelGrid.ColumnDefinitions.Count - 1);
                panelGrid.Children.Add(splitter);
            }
            panelGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            Grid.SetColumn(panels[i], panelGrid.ColumnDefinitions.Count - 1);
            panelGrid.Children.Add(panels[i]);
        }
        Workspace.Child = panelGrid;
    }

    private void RefreshSessions() => sessionsColumn.Refresh(sessions, active?.Session);

    /// <summary>The version the build was published with (-p:Version=2.0.0-beta.1), without the commit suffix.</summary>
    internal static readonly string AppVersion =
        (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(MainWindow).Assembly)?.InformationalVersion ?? "2.0")
        .Split('+')[0];

    private void UpdateStatus()
    {
        foreach (var waiting in sessions.Where(session => session.ReconnectAt != null).ToList())
            if (waiting.ReconnectAt <= DateTime.UtcNow) waiting.Reconnect();
            else SessionChanged(waiting);
        var view = active?.Session?.View;
        StatusLeft.Text = StatusLeft.Text is { Length: > 0 } text && !text.StartsWith(catalog.ConfigPath) && !text.StartsWith("~") ? text : catalog.ConfigPath;
        StatusRight.Text = $"Подключений: {catalog.Servers.Count}" + (view?.LastEchoMilliseconds > 0 ? $" · эхо {view.LastEchoMilliseconds:0} мс" : "") + " · " + AppVersion;
    }

    // --- `--save-test REPORT`: add, rename and delete servers through the dialogs (on copies of the demo data) --

    private async void SaveTest(string output)
    {
        var lines = new List<string>();
        void Check(string what, bool ok) => lines.Add((ok ? "ok   " : "FAIL ") + what);
        ServerItem Find(ServerKind kind, string name) { Reload(); return catalog.Servers.FirstOrDefault(item => item.Kind == kind && item.Name == name); }
        try
        {
            Check("add ssh", new ServerDialog(this, catalog).SubmitForTest("test-added", "10.9.9.9", "2200", "tester", 1) is null);
            var added = Find(ServerKind.Ssh, "test-added");
            Check("ssh in config with tab", added is { Host: "10.9.9.9", Port: 2200, User: "tester" } && added.TabId == catalog.Groups.Items[0].Id);
            Check("rename ssh", new ServerDialog(this, catalog, added).SubmitForTest("test-renamed", "10.9.9.9", "", "tester", 0) is null);
            var renamed = Find(ServerKind.Ssh, "test-renamed");
            Check("renamed: port 22, no tab, old alias gone", renamed is { Port: 22, TabId: null } && catalog.Servers.All(item => item.Name != "test-added"));
            Check("forwards saved", new ServerDialog(this, catalog, renamed).SubmitForTest("test-renamed", "10.9.9.9", "", "tester", 0, forwardLines: "L 8080 localhost:80\nD 1080") is null);
            var forwarded = Find(ServerKind.Ssh, "test-renamed");
            Check("forwards in config", forwarded?.Ssh.Forwards.SequenceEqual(new[] { "LocalForward 8080 localhost:80", "DynamicForward 1080" }) == true);
            var badForward = new ServerDialog(this, catalog, forwarded).SubmitForTest("test-renamed", "10.9.9.9", "", "tester", 0, forwardLines: "L not-a-port");
            Check("bad forward refused: " + badForward, badForward != null);
            renamed = forwarded;
            Check("snippet saved", new SnippetDialog(this, catalog).SubmitForTest("Тест", "echo one\necho two") is null);
            Reload();
            Check("snippet in tabs.xml", catalog.Groups.Snippets.Any(item => item.Name == "Тест" && item.Command == "echo one\necho two"));
            var bad = new ServerDialog(this, catalog).SubmitForTest("bad alias", "host", "", "", 0);
            Check("invalid alias refused: " + bad, bad != null);
            Check("add rdp", new ServerDialog(this, catalog, kind: ServerKind.Rdp).SubmitForTest("Тестовый RDP", "10.1.1.1", "", "user", 2) is null);
            var desktop = Find(ServerKind.Rdp, "Тестовый RDP");
            Check("rdp: port 3389, second tab", desktop is { Port: 3389 } && desktop.TabId == catalog.Groups.Items[1].Id);
            int bastion = catalog.Servers.Where(item => item.Kind == ServerKind.Ssh).Select(item => item.Name).ToList().IndexOf("bastion") + 1;
            Check("add vnc via bastion", new ServerDialog(this, catalog, kind: ServerKind.Vnc).SubmitForTest("Тестовый VNC", "10.2.2.2", "5901", "", 0, bastion) is null);
            var vnc = Find(ServerKind.Vnc, "Тестовый VNC");
            Check("vnc: via bastion, not probed", vnc is { Port: 5901, Probe: false } && vnc.Vnc.Via == "bastion");
            new ServerDialog(this, catalog, desktop).DeleteForTest();
            new ServerDialog(this, catalog, vnc).DeleteForTest();
            new ServerDialog(this, catalog, renamed).DeleteForTest();
            Reload();
            Check("deleted all three", catalog.Servers.All(item => !item.Name.StartsWith("Тестовый") && item.Name != "test-renamed"));

            // Import from other programs (the shared 1.x rules: free aliases, no passwords).
            string report = ImportDialog.Apply(catalog, new List<FoundConnection>
            {
                new(false, "web-prod", "10.7.7.7", 2222, "admin", "", "PuTTY"),
                new(true, "Офис RDP", "10.7.7.8", 3389, "ivan", "CORP", "mRemoteNG"),
                new(false, "Склад VNC", "10.7.7.9", 5900, "", "", "MobaXterm", vnc: true),
            }, catalog.Groups.Items[0].Id);
            Reload();
            Check("import: " + report, report.StartsWith("Импортировано подключений: 3"));
            Check("import: clashing alias renamed to web-prod-2", catalog.Servers.Any(item => item.Name == "web-prod-2" && item.Port == 2222 && item.TabId == catalog.Groups.Items[0].Id));
            Check("import: RDP and VNC profiles", catalog.Servers.Any(item => item.Kind == ServerKind.Rdp && item.Name == "Офис RDP" && item.Rdp.Domain == "CORP") &&
                catalog.Servers.Any(item => item.Kind == ServerKind.Vnc && item.Name == "Склад VNC"));

            // Backup and restore: protected archive, a server deleted in between comes back.
            string archive = Path.Combine(Path.GetTempPath(), "rm-backup-" + Guid.NewGuid().ToString("N") + ".sshbackup");
            try
            {
                await Backups.Export(this, catalog, archive, "Backup-Test-1", quiet: true);
                Check("backup: archive written and protected", File.Exists(archive) && BackupArchive.IsProtected(archive));
                var inside = BackupArchive.Read(archive, "Backup-Test-1");
                Check("backup: ssh config is inside", inside.TryGetValue(BackupSnapshot.ConfigEntry, out var configBytes) && configBytes.Length > 0);
                BackupSnapshot.ClearPasswords(inside);
                new ServerDialog(this, catalog, catalog.Servers.First(item => item.Name == "web-prod-2")).DeleteForTest();
                Reload();
                bool restored = await Backups.Import(this, catalog, archive, "Backup-Test-1", confirmed: true);
                Reload();
                Check("backup: restored the deleted server", restored && catalog.Servers.Any(item => item.Name == "web-prod-2"));
                bool wrong;
                try { await Backups.Import(this, catalog, archive, "wrong", confirmed: true); wrong = false; }
                catch (Exception error) when (Backups.IsBackupError(error)) { wrong = true; }
                Check("backup: wrong password refused", wrong);
            }
            finally { File.Delete(archive); }

            // Known hosts: search and delete.
            File.WriteAllLines(Path.Combine(catalog.SshDirectory, "known_hosts"), new[]
            {
                "10.0.4.21 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl",
                "[127.0.0.1]:2224 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFUeY3w8WkzQ6Yb3i1gCq3vS0L1v3bJm2RXxj8YQ0kAa",
            });
            var hosts = new KnownHostsDialog(this, catalog.SshDirectory);
            hosts.Load();
            Check("known hosts: two keys, search finds one", hosts.CountForTest("") == 2 && hosts.CountForTest("10.0.4.21") == 1);
            hosts.SelectAllForTest();
            hosts.DeleteForTest();
            Check("known hosts: key deleted", hosts.CountForTest("") == 1 && !File.ReadAllText(Path.Combine(catalog.SshDirectory, "known_hosts")).Contains("10.0.4.21"));

            // Update check: version order and which releases a beta or a release build sees.
            Check("updates: version order", AppUpdates.Compare("2.0.0-beta.2", "2.0.0-beta.1") > 0 && AppUpdates.Compare("2.0.0", "2.0.0-beta.9") > 0 &&
                AppUpdates.Compare("2.0.1", "2.0.0") > 0 && AppUpdates.Compare("2.0.0-beta.10", "2.0.0-beta.9") > 0);
            const string feed = "[{\"tag_name\":\"v2.0.0-beta.3\",\"html_url\":\"b3\",\"draft\":false},{\"tag_name\":\"v1.21.0\",\"html_url\":\"x\",\"draft\":false},{\"tag_name\":\"v2.0.0-beta.2\",\"html_url\":\"b2\",\"draft\":false},{\"tag_name\":\"v2.0.1\",\"html_url\":\"r\",\"draft\":true}]";
            Check("updates: a beta sees the newest beta", AppUpdates.Newest(feed, "2.0.0-beta.2")?.Url == "b3");
            Check("updates: a release ignores betas and drafts", AppUpdates.Newest(feed, "2.0.0") == null);
        }
        catch (Exception error) { lines.Add("FAIL exception " + error); }
        File.WriteAllLines(output, lines);
        Close();
    }

    // --- `--ssh-live-test REPORT` (bench, docs/testing): host-key question in the terminal, saved password via askpass
    // RM_TEST_PASSWORD is the bench's test password; it is stored for the test server and removed afterwards.

    private async Task SshLiveTest(string output)
    {
        var lines = new List<string>();
        void Check(string what, bool ok) => lines.Add((ok ? "ok   " : "FAIL ") + what);
        async Task<bool> WaitFor(Func<bool> condition, int seconds)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until) { if (condition()) return true; await Task.Delay(100); }
            return condition();
        }
        PasswordTarget target = null;
        try
        {
            var item = catalog.Servers.First(server => server.Kind == ServerKind.Ssh && server.Name == "rm-bench");
            target = PasswordTarget.From(item.Ssh);
            var secret = SshPasswords.Encode(Environment.GetEnvironmentVariable("RM_TEST_PASSWORD") ?? "");
            try { SshPasswords.Set(target, secret); } finally { SshPasswords.Clear(secret); }
            OpenServer(item);
            var view = sessions.Last().View;
            Check("host key question shown in the terminal", await WaitFor(() => view.VisibleText.Contains("(yes/no"), 20));
            view.TypeForTest("yes\r");
            await Task.Delay(4000);
            view.TypeForTest("echo RM-$((40+2))\r");
            Check("logged in with the saved password", await WaitFor(() => view.VisibleText.Contains("RM-42"), 15));
            if (!view.VisibleText.Contains("RM-42"))
                foreach (var row in view.VisibleText.Split('\n').Where(row => row.Trim().Length > 0).Take(20)) lines.Add("     screen: " + row.TrimEnd());
            Check("no password prompt on screen", !view.VisibleText.Contains("password:", StringComparison.OrdinalIgnoreCase));
            SendSnippet(new Snippet("Проверка", "echo RM-$((6*7))X\necho RM-$((6*8))Y"));
            Check("saved command with two lines ran", await WaitFor(() => view.VisibleText.Contains("RM-42X") && view.VisibleText.Contains("RM-48Y"), 10));
            await Task.Delay(300);
            Screenshot(Path.ChangeExtension(output, ".png"));
            var session = sessions.Last();
            view.TypeForTest("exit\r");
            Check("session ended after exit, state «завершён»", await WaitFor(() => !view.IsRunning, 10) && session.State == "завершён");

            session.Reconnect();
            await Task.Delay(4000);
            view.TypeForTest("echo RM-$((50+3))\r");
            Check("reconnected with the saved password", await WaitFor(() => view.VisibleText.Contains("RM-53"), 15));

            // A dropped connection (the server side of this session killed) reconnects by itself when enabled.
            catalog.Groups.Preferences.AutoReconnect = true;
            await WaitFor(() => DateTime.UtcNow - view.StartedAt > TimeSpan.FromSeconds(11), 15);
            view.TypeForTest("kill -9 $PPID\r");
            Check("lost connection, reconnect scheduled", await WaitFor(() => session.ReconnectAt != null, 15) && session.Lost);
            await Task.Delay(1200);
            Screenshot(Path.Combine(Path.GetDirectoryName(output)!, "lost.png"));
            Check("reconnected by itself", await WaitFor(() => view.IsRunning, 12));
            await Task.Delay(4000);
            view.TypeForTest("echo RM-$((60+4))\r");
            Check("works after the automatic reconnect", await WaitFor(() => view.VisibleText.Contains("RM-64"), 15));
            view.TypeForTest("exit\r");
            Check("session ended after exit", await WaitFor(() => !view.IsRunning, 10));
            await FilesLiveTest(item, Check, WaitFor);
            await VncLiveTest(Check, WaitFor);
            await RdpLiveTest(Check, WaitFor);
        }
        catch (Exception error) { lines.Add("FAIL exception " + error); }
        finally
        {
            if (target != null) try { SshPasswords.Set(target, null); } catch (Exception) { }
        }
        File.WriteAllLines(output, lines);
        Close();
    }

    /// <summary>VNC on the bench: directly (127.0.0.1:5901) and through the SSH tunnel of rm-bench; RM_TEST_VNC_PASSWORD is
    /// stored for the two test profiles and removed afterwards.</summary>
    private async Task VncLiveTest(Action<string, bool> Check, Func<Func<bool>, int, Task<bool>> WaitFor)
    {
        string secret = Environment.GetEnvironmentVariable("RM_TEST_VNC_PASSWORD");
        if (string.IsNullOrEmpty(secret)) { Check("vnc: skipped (no RM_TEST_VNC_PASSWORD)", true); return; }
        var direct = new VncProfile(Guid.NewGuid().ToString("N"), "vnc-direct", "127.0.0.1", 5901, "", null);
        var tunnelled = new VncProfile(Guid.NewGuid().ToString("N"), "vnc-tunnel", "127.0.0.1", 5901, "", null, via: "rm-bench");
        new GroupFile(catalog.TabsFile).Update(groups => { groups.SaveVnc(direct, false); groups.SaveVnc(tunnelled, false); });
        Reload();
        try
        {
            VncPasswords.Set(direct, secret);
            VncPasswords.Set(tunnelled, secret);
            foreach (var name in new[] { "vnc-direct", "vnc-tunnel" })
            {
                var item = catalog.Servers.First(server => server.Kind == ServerKind.Vnc && server.Name == name);
                var view = OpenVnc(item);
                var session = sessions.Last();
                Check(name + ": desktop received", await WaitFor(() => view.FrameSize.Width >= 640, 30));
                Check(name + ": session shown as connected", session.Running && session.State == "подключён");
                int colors = 0;
                Check(name + ": frame has a real picture", await WaitFor(() => (colors = view.SampleColors()) > 20, 10));
                Check(name + ": colours in the frame sample: " + colors, true);
                await Task.Delay(800);
                Screenshot(Path.Combine(Path.GetTempPath(), "rm-live-" + name + ".png"));
                view.SaveFrame(Path.Combine(Path.GetTempPath(), "rm-live-" + name + "-frame.png"));
                CloseSession(session);
                Check(name + ": closed", !session.Running);
            }
        }
        finally
        {
            try { VncPasswords.Set(direct, null); VncPasswords.Set(tunnelled, null); } catch (Exception) { }
        }
    }

    /// <summary>RDP on the xrdp bench (127.0.0.1:3390, user tester) with RM_TEST_RDP_PASSWORD; embedded on Windows only.</summary>
    private async Task RdpLiveTest(Action<string, bool> Check, Func<Func<bool>, int, Task<bool>> WaitFor)
    {
        string secret = Environment.GetEnvironmentVariable("RM_TEST_RDP_PASSWORD");
        if (string.IsNullOrEmpty(secret)) { Check("rdp: skipped (no RM_TEST_RDP_PASSWORD)", true); return; }
        var profile = new RdpProfile(Guid.NewGuid().ToString("N"), "rdp-bench", Environment.GetEnvironmentVariable("RM_TEST_RDP_HOST") ?? "127.0.0.1", 3390, "tester", "", null);
        new GroupFile(catalog.TabsFile).Update(groups => groups.SaveDesktop(profile, false));
        Reload();
        trustCertificatesForTest = true;
        try
        {
            RdpPasswords.Set(profile, secret);
            var item = catalog.Servers.First(server => server.Kind == ServerKind.Rdp && server.Name == "rdp-bench");
            var body = OpenRdp(item);
            var session = sessions.Last();
            if (body is Desktop.ExternalRdp)
            {
                // Linux and macOS: FreeRDP's own window. A wrong password or certificate ends it within seconds.
                await Task.Delay(15000);
                Check("rdp (FreeRDP window): still connected after 15 s" + (session.Running ? "" : ": " + body.EndMessage), session.Running);
                Screenshot(Path.Combine(Path.GetTempPath(), "rm-live-rdp.png"));
                CloseSession(session);
                Check("rdp (FreeRDP window): closed with the session", !session.Running);
                return;
            }
            var view = (Desktop.RdpView)body;
            Check("rdp: desktop received", await WaitFor(() => view.FrameSize.Width >= 640, 45));
            Check("rdp: session shown as connected", session.Running && session.State == "подключён");
            await Task.Delay(3000);
            Screenshot(Path.Combine(Path.GetTempPath(), "rm-live-rdp.png"));
            view.SaveFrame(Path.Combine(Path.GetTempPath(), "rm-live-rdp-frame.png"));
            CloseSession(session);
            Check("rdp: closed", !session.Running);
        }
        finally
        {
            trustCertificatesForTest = false;
            try { RdpPasswords.Set(profile, null); } catch (Exception) { }
        }
    }

    /// <summary>Files against the same bench: folder, upload (Cyrillic name), rename, download, edit and save back, delete.</summary>
    private async Task FilesLiveTest(ServerItem item, Action<string, bool> Check, Func<Func<bool>, int, Task<bool>> WaitFor)
    {
        var files = OpenFiles(item, newPanel: true);
        Check("files: connected over SFTP", await WaitFor(() => files.StatusText.StartsWith("Подключено"), 25));
        string home = files.RemoteDirectory, work = Path.Combine(Path.GetTempPath(), "rm-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(work, "down"));
        const string name = "Отчёт тест.txt";
        File.WriteAllText(Path.Combine(work, name), "привет 2.0");
        string folder = "rm-test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await files.NewFolder(folder);
            Check("files: folder created", files.RemoteNames.Contains(folder));
            await files.LoadRemote(SftpClient.Join(home, folder));
            await files.Upload(new[] { Path.Combine(work, name) });
            Check("files: uploaded a Cyrillic name", files.RemoteNames.Contains(name));
            await files.Rename(files.FindRemote(name), "renamed.txt");
            Check("files: renamed", files.RemoteNames.SequenceEqual(new[] { "renamed.txt" }));
            files.LoadLocal(Path.Combine(work, "down"));
            files.SelectRemote("renamed.txt");
            await files.Download();
            Check("files: downloaded with the same content", File.ReadAllText(Path.Combine(work, "down", "renamed.txt")) == "привет 2.0");

            var entry = files.FindRemote("renamed.txt");
            await files.OpenRemote(entry, choose: false, launch: false);
            string copy = files.EditCopy(entry.Path);
            Check("files: opened into a local copy", copy != null && File.Exists(copy));
            await Task.Delay(1200);
            File.WriteAllText(copy, "изменено в 2.0");
            Check("files: saved change went back to the server", await WaitFor(() => files.StatusText.StartsWith("Сохранено на сервере"), 15));
            File.Delete(Path.Combine(work, "down", "renamed.txt"));
            files.SelectRemote("renamed.txt");
            await files.Download();
            Check("files: server has the edited text", File.ReadAllText(Path.Combine(work, "down", "renamed.txt")) == "изменено в 2.0");
            Screenshot(Path.Combine(Path.GetTempPath(), "rm-live-files.png"));

            await files.LoadRemote(home);
            files.SelectRemote(folder);
            await files.Delete(confirmed: true);
            Check("files: folder deleted with its contents", !files.RemoteNames.Contains(folder));
        }
        finally { try { Directory.Delete(work, true); } catch (IOException) { } }
    }

    // --- `--echo-test REPORT`: a local shell, 20 keystrokes, key-to-screen times and a screenshot ---------

    private async Task EchoTest(string output)
    {
        var local = new ServerItem { Kind = ServerKind.Ssh, Name = "локальная оболочка", Host = "localhost", Port = 22, Probe = false };
        var shell = new Session(local, local.Name);
        shell.View.Start(OperatingSystem.IsWindows() ? "powershell.exe" : Environment.GetEnvironmentVariable("SHELL") ?? "/bin/sh",
            OperatingSystem.IsWindows() ? new[] { "-NoLogo" } : Array.Empty<string>(), local.Name);
        sessions.Add(shell);
        ShowSession(shell);
        await Task.Delay(2500);
        var times = new List<double>();
        for (int i = 0; i < 20; i++)
        {
            shell.View.TypeForTest(i % 2 == 0 ? "a" : "\u007f");
            var waited = DateTime.UtcNow;
            while (shell.View.LastEchoMilliseconds == 0 && DateTime.UtcNow - waited < TimeSpan.FromSeconds(1)) await Task.Delay(1);
            if (shell.View.LastEchoMilliseconds > 0) times.Add(shell.View.LastEchoMilliseconds);
            await Task.Delay(60);
        }
        times.Sort();
        string report = times.Count == 0 ? "no echo measured"
            : $"echo ms: median {times[times.Count / 2]:0.0}, p90 {times[(int)(times.Count * 0.9) - 1]:0.0}, max {times[^1]:0.0}, n {times.Count}";
        await Task.Delay(300);
        Screenshot(Path.ChangeExtension(output, ".png"));
        File.WriteAllText(output, report + Environment.NewLine);
        Close();
    }

    /// <summary>`--scale S` renders screenshots at S × 96 dpi (1.25, 1.5, 2 for the scaling checks).</summary>
    private double shotScale = 1;

    internal void Screenshot(string path) => Screenshot(this, path);

    private void Screenshot(Window window, string path)
    {
        var size = new PixelSize((int)Math.Round(window.Bounds.Width * shotScale), (int)Math.Round(window.Bounds.Height * shotScale));
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96 * shotScale, 96 * shotScale));
        bitmap.Render(window);
        bitmap.Save(path);
    }
}

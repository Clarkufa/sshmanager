using System.Threading.Channels;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Renci.SshNet;
using RemoteManager.Catalog;
using RemoteManager.Terminal;

namespace RemoteManager.Mobile;

public sealed partial class MainActivity
{
    private void Open(ServerItem item, bool newSession = false)
    {
        if (archiveBusy) return;
        HideKeyboard();
        if (item.Kind == ServerKind.Rdp) { OpenRdp(item); return; }
        if (item.Kind == ServerKind.Vnc) { OpenVnc(item, newSession); return; }

        var session = newSession ? null : terminals.FirstOrDefault(entry => entry.Item.Key == item.Key);
        if (session != null) { ShowTerminal(session); return; }
        session = new TerminalPage(item);
        terminals.Add(session);
        ShowTerminal(session);
        session.Connect();
    }

    private void ShowSessions()
    {
        Begin(Page.Sessions, "Сеансы");
        var list = Column();
        list.SetPadding(Dp(Gutter), 0, Dp(Gutter), Dp(16));
        body.AddView(Scroller(list), Match(1));
        if (terminals.Count == 0 && desktops.Count == 0)
        {
            Space(list, 32);
            list.AddView(Label("Нет открытых сеансов", 20, bold: true));
            Space(list, 12);
            list.AddView(ActionButton("К серверам", ShowServers, icon: Symbol.Servers), Match());
            return;
        }
        foreach (var terminal in terminals)
            SessionCard(list, terminal.Item, terminal.Status, () => ShowTerminal(terminal), () =>
            {
                terminals.Remove(terminal);
                terminal.Dispose();
                ShowSessions();
            });
        foreach (var desktop in desktops)
            SessionCard(list, desktop.Item, desktop.Status, () => ShowVnc(desktop), () =>
            {
                desktops.Remove(desktop);
                desktop.Dispose();
                ShowSessions();
            });
    }

    private void SessionCard(LinearLayout list, ServerItem item, string status, Action show, Action close)
    {
        var row = Row();
        row.SetPadding(Dp(10), Dp(8), Dp(4), Dp(8));
        row.Background = ActionSurface(Surface, 16, true);
        row.AddView(ProtocolTile(item.Kind, item.KindLabel), new LinearLayout.LayoutParams(Dp(52), Dp(56)));
        Space(row, 12);
        var title = Column();
        title.AddView(Label(item.Name, 16, bold: true));
        title.AddView(Label(status, 13, muted: true));
        title.SetMinimumHeight(Dp(48));
        title.SetGravity(GravityFlags.CenterVertical);
        row.Click += (_, _) => show();
        row.Focusable = true;
        row.AddView(title, Share());
        var closeButton = IconButton(Symbol.Close, "Завершить сеанс " + item.Name, close);
        row.AddView(closeButton, new LinearLayout.LayoutParams(Dp(48), -2));
        list.AddView(row, Match());
        Space(list, 8);
    }

    private void ShowTerminal(TerminalPage terminal)
    {
        activeTerminal = terminal;
        terminal.Attach(this);
        Begin(Page.Terminal, terminal.Item.Name, terminal.Item.Address, false, ShowSessions);
        var status = Row();
        status.SetPadding(Dp(12), Dp(4), Dp(8), Dp(4));
        status.SetBackgroundColor(Panel);
        var signal = Label(terminal.Status, 13, muted: true);
        signal.SetMaxLines(2);
        status.AddView(signal, Share());
        var menu = MenuButton("Действия сеанса", () =>
        [
            (Symbol.Refresh, "Переподключиться", terminal.Connect),
            (Symbol.Folder, "Файлы", () => ShowFiles(terminal.Item)),
            (Symbol.Copy, "Копировать экран", () => Copy(terminal.Surface.VisibleText())),
            (Symbol.Stop, "Завершить сеанс", () =>
            {
                terminals.Remove(terminal);
                terminal.Dispose();
                ShowSessions();
            })
        ]);
        status.AddView(menu, new LinearLayout.LayoutParams(Dp(48), -2));
        body.AddView(status, Match());
        terminal.StatusView = signal;

        if (terminal.Surface.Parent is ViewGroup previous) previous.RemoveView(terminal.Surface);
        body.AddView(terminal.Surface, Match(1));
        var keys = Row();
        keys.SetPadding(Dp(8), Dp(6), Dp(8), Dp(6));
        keys.SetBackgroundColor(Panel);
        var surface = terminal.Surface;
        Button Key(string title, string description, Action action, bool compact = true)
        {
            if (keys.ChildCount > 0) Space(keys, 5);
            var button = ActionButton(title, action, quiet: true);
            button.ContentDescription = description;
            if (compact) button.SetPadding(Dp(4), 0, Dp(4), 0);
            keys.AddView(button, new LinearLayout.LayoutParams(compact ? Dp(48) : -2, -2));
            return button;
        }

        void IconKey(int icon, string label, Action action)
        {
            if (keys.ChildCount > 0) Space(keys, 4);
            keys.AddView(IconButton(icon, label, action), new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        }

        IconKey(Symbol.Keyboard, "Открыть клавиатуру", surface.ShowKeyboard);
        Button ctrl = null, alt = null;
        ctrl = Key("Ctrl", "Ctrl", () => { surface.Ctrl = !surface.Ctrl; UpdateModifiers(); });
        void UpdateModifiers()
        {
            ctrl.Background = ActionSurface(surface.Ctrl ? Selected : Color.Transparent, 12);
            ctrl.Selected = surface.Ctrl;
            ctrl.SetTextColor(surface.Ctrl ? SelectedInk : Ink);
            ctrl.ContentDescription = surface.Ctrl ? "Ctrl, включено" : "Ctrl";
            alt.Background = ActionSurface(surface.Alt ? Selected : Color.Transparent, 12);
            alt.Selected = surface.Alt;
            alt.SetTextColor(surface.Alt ? SelectedInk : Ink);
            alt.ContentDescription = surface.Alt ? "Alt, включено" : "Alt";
        }
        Key("Esc", "Escape", () => surface.Type("\x1b"));
        Key("Tab", "Tab", () => surface.Type("\t"));
        IconKey(Symbol.Left, "Стрелка влево", () => surface.Special("Left"));
        IconKey(Symbol.Down, "Стрелка вниз", () => surface.Special("Down"));
        IconKey(Symbol.Up, "Стрелка вверх", () => surface.Special("Up"));
        IconKey(Symbol.Right, "Стрелка вправо", () => surface.Special("Right"));
        alt = Key("Alt", "Alt", () => { surface.Alt = !surface.Alt; UpdateModifiers(); });
        surface.ModifiersChanged += UpdateModifiers;
        keys.ViewDetachedFromWindow += (_, _) => surface.ModifiersChanged -= UpdateModifiers;
        UpdateModifiers();
        IconKey(Symbol.Enter, "Enter", () => surface.Type("\r"));
        Key("Home", "Home", () => surface.Special("Home"));
        Key("End", "End", () => surface.Special("End"));
        Key("PgUp", "Page Up", () => surface.Special("PageUp"));
        Key("PgDn", "Page Down", () => surface.Special("PageDown"));
        Key("Del", "Delete", () => surface.Special("Delete"));
        IconKey(Symbol.Clipboard, "Вставить", () =>
        {
            var clipboard = (ClipboardManager)GetSystemService(ClipboardService);
            if (clipboard?.PrimaryClip?.GetItemAt(0)?.Text is string text) surface.Paste(text);
        });
        Key("Команды", "Сохранённые команды", () => ShowSnippets(surface), compact: false);
        var keyScroll = new HorizontalScrollView(this) { FillViewport = true, HorizontalScrollBarEnabled = false };
        keyScroll.AddView(keys);
        body.AddView(keyScroll, Match());
    }

    private void Copy(string text)
    {
        var clipboard = (ClipboardManager)GetSystemService(ClipboardService);
        if (clipboard != null) clipboard.PrimaryClip = ClipData.NewPlainText("Remote Manager", text);
    }

    private SshRoute Route() => new(catalog.SshDirectory, catalog.Servers.ToArray(),
        (host, fingerprint, token) => AskSessionUi(token,
            activity => activity.Confirm("Ключ сервера", host + "\n\n" + fingerprint, "Доверять")),
        (title, prompt, token) => AskSessionUi(token,
            activity => activity.Prompt(title, prompt, secret: prompt != "Пользователь")));

    private static Task<T> AskSessionUi<T>(CancellationToken token, Func<MainActivity, Task<T>> prompt) =>
        OnSessionUi(async () =>
        {
            if (token.IsCancellationRequested || sessionActivity is not { IsFinishing: false } activity) return default;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, activity.activityLifetime.Token);
            return await prompt(activity).WaitAsync(lifetime.Token);
        });

    private sealed class TerminalPage : IDisposable
    {
        private CancellationTokenSource cancellation;
        private Channel<Action<ShellStream>> output;
        private TerminalScreen screen;

        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal ServerItem Item { get; }
        internal TerminalSurface Surface { get; private set; }
        internal string Status { get; private set; } = "Подключение…";
        internal TextView StatusView { private get; set; }
        internal bool IsLive => cancellation != null;
        private (int Columns, int Rows) ScreenGrid => (screen.Engine.VisibleColumns, screen.Engine.VisibleRows);

        internal TerminalPage(ServerItem item)
        {
            Item = item;
            screen = new TerminalScreen(80, 24, Write);
        }

        private void Write(byte[] bytes) => output?.Writer.TryWrite(shell =>
        {
            shell.Write(bytes, 0, bytes.Length);
            shell.Flush();
        });

        internal void Attach(MainActivity activity)
        {
            if (Surface != null) return;
            Surface = new TerminalSurface(activity, activity.terminalSize, screen);
            Surface.Send += Write;
            Surface.GridChanged += (cols, rows) => output?.Writer.TryWrite(shell =>
                shell.ChangeWindowSize((uint)cols, (uint)rows, 0, 0));
        }

        internal void Detach()
        {
            if (Surface?.Parent is ViewGroup parent) parent.RemoveView(Surface);
            Surface = null;
            StatusView = null;
        }

        internal void SetFontSize(int size) => Surface?.SetFontSize(size);

        internal void Connect()
        {
            if (sessionActivity is not { } activity) return;
            cancellation?.Cancel();
            var job = new CancellationTokenSource();
            cancellation = job;
            SessionService.Update();
            var writes = Channel.CreateBounded<Action<ShellStream>>(512);
            output = writes;
            var grid = Surface?.Grid ?? ScreenGrid;
            screen = new TerminalScreen(grid.Columns, grid.Rows, Write);
            Surface?.SetScreen(screen);
            SetStatus("Подключение…");
            var route = activity.Route();
            _ = Task.Run(async () =>
            {
                var token = job.Token;
                try
                {
                    using var client = await route.ConnectShell(Item, token);
                    using var shell = client.CreateShellStream("xterm-256color", (uint)grid.Columns, (uint)grid.Rows, 0, 0, 16384);
                    using var stopShell = token.Register(shell.Dispose);
                    await OnSessionUi(() =>
                    {
                        if (cancellation == job && !token.IsCancellationRequested)
                        {
                            SetStatus("Подключено");
                            sessionActivity?.catalog.RecordRecent(Item);
                            var current = ScreenGrid;
                            writes.Writer.TryWrite(active => active.ChangeWindowSize((uint)current.Columns, (uint)current.Rows, 0, 0));
                        }
                        return Task.FromResult(true);
                    });
                    var send = Send(shell, writes.Reader, token);
                    var read = Receive(shell, job);
                    try { await await Task.WhenAny(read, send); }
                    finally
                    {
                        writes.Writer.TryComplete();
                        shell.Dispose();
                        try { await Task.WhenAll(read, send); }
                        catch when (token.IsCancellationRequested) { }
                    }
                    Report("Сеанс завершён");
                }
                catch (Exception error) { Report(token.IsCancellationRequested || error is OperationCanceledException ? "Сеанс завершён" : error.Message); }
                finally
                {
                    writes.Writer.TryComplete();
                    route.Dispose();
                    sessionHandler.Post(() =>
                    {
                        if (cancellation == job)
                        {
                            cancellation = null;
                            output = null;
                            SessionService.Update();
                        }
                        job.Dispose();
                    });
                }
            });

            void Report(string message) => sessionHandler.Post(() =>
            {
                if (cancellation == job) SetStatus(message);
            });
        }

        private async Task Receive(ShellStream shell, CancellationTokenSource job)
        {
            var data = new byte[16384];
            for (int count; (count = await shell.ReadAsync(data, 0, data.Length, job.Token)) != 0;)
            {
                var chunk = data[..count];
                await OnSessionUi(() =>
                {
                    if (cancellation == job && !job.IsCancellationRequested)
                    {
                        screen.Feed(chunk);
                        Surface?.Invalidate();
                    }
                    return Task.FromResult(true);
                });
            }
        }

        private static async Task Send(ShellStream shell, ChannelReader<Action<ShellStream>> writes, CancellationToken token)
        {
            await foreach (var action in writes.ReadAllAsync(token)) action(shell);
        }

        private void SetStatus(string value)
        {
            Status = value;
            if (StatusView != null) StatusView.Text = value;
            if (sessionActivity is { page: Page.Sessions } activity && terminals.Contains(this)) activity.ShowSessions();
        }

        public void Dispose()
        {
            var active = cancellation;
            cancellation = null;
            output?.Writer.TryComplete();
            output = null;
            if (active != null) _ = active.CancelAsync();
            Detach();
            SessionService.Update();
        }
    }
}

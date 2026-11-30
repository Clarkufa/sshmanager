using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using RemoteManager.Terminal;

namespace RemoteManager;

/// <summary>Prototype window: columns «Серверы» and «Сеансы», a workspace split into two terminal panels.
/// Double-click a server to open `ssh alias` in the active panel; the status bar shows its echo time.</summary>
public partial class MainWindow : Window
{
    private readonly TerminalView left = new(), right = new();
    private TerminalView active;

    public MainWindow() : this(Array.Empty<string>()) { }

    public MainWindow(string[] args)
    {
        InitializeComponent();
        LeftFrame.Child = Panel(left);
        RightFrame.Child = Panel(right);
        Activate(left);

        // Test runs never show the user's own servers (screenshots are saved): demo names only.
        bool testing = Array.IndexOf(args, "--echo-test") >= 0;
        Servers.ItemsSource = testing ? new List<string> { "web-prod", "db-main", "api-gateway", "office-pc", "build-server" } : ReadAliases();
        Servers.DoubleTapped += (_, _) => { if (Servers.SelectedItem is string alias) Open(active, "ssh", new[] { alias }, alias); };
        ThemeButton.Click += (_, _) => RequestedThemeVariant = ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;

        // `--ssh ALIAS…` opens SSH in the left panel; otherwise a local shell, so the terminal can be tried at once.
        int ssh = Array.IndexOf(args, "--ssh");
        if (ssh >= 0 && ssh + 1 < args.Length) Open(left, "ssh", args[(ssh + 1)..], args[^1]); // the host is the last argument
        else Open(left, OperatingSystem.IsWindows() ? "powershell.exe" : Environment.GetEnvironmentVariable("SHELL") ?? "/bin/sh",
            OperatingSystem.IsWindows() ? new[] { "-NoLogo" } : Array.Empty<string>(), "локальная оболочка");

        var status = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => UpdateStatus());
        status.Start();
        Closed += (_, _) => { left.Stop(); right.Stop(); };

        int test = Array.IndexOf(args, "--echo-test");
        if (test >= 0 && test + 1 < args.Length) Opened += async (_, _) => await EchoTest(args[test + 1]);
    }

    /// <summary>Types 20 characters into the left panel, records key-to-screen times, saves a screenshot, closes.</summary>
    private async Task EchoTest(string output)
    {
        await Task.Delay(2500); // the shell prints its prompt first
        var times = new List<double>();
        for (int i = 0; i < 20; i++)
        {
            left.TypeForTest(i % 2 == 0 ? "a" : "\u007f");
            var waited = DateTime.UtcNow;
            while (left.LastEchoMilliseconds == 0 && DateTime.UtcNow - waited < TimeSpan.FromSeconds(1)) await Task.Delay(1);
            if (left.LastEchoMilliseconds > 0) times.Add(left.LastEchoMilliseconds);
            await Task.Delay(60);
        }
        times.Sort();
        string report = times.Count == 0 ? "no echo measured"
            : $"echo ms: median {times[times.Count / 2]:0.0}, p90 {times[(int)(times.Count * 0.9) - 1]:0.0}, max {times[^1]:0.0}, n {times.Count}";
        UpdateStatus();
        await Task.Delay(300);
        var size = new PixelSize((int)Bounds.Width, (int)Bounds.Height);
        using (var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size))
        {
            bitmap.Render(this);
            bitmap.Save(Path.ChangeExtension(output, ".png"));
        }
        File.WriteAllText(output, report + Environment.NewLine);
        Close();
    }

    private Control Panel(TerminalView view)
    {
        view.GotFocus += (_, _) => Activate(view);
        return view;
    }

    private void Activate(TerminalView view)
    {
        active = view;
        LeftFrame.Classes.Set("active", view == left);
        RightFrame.Classes.Set("active", view == right);
    }

    private void Open(TerminalView view, string program, IReadOnlyList<string> arguments, string title)
    {
        try
        {
            view.Start(program, arguments, title);
            view.Exited += RefreshSessions;
            view.Focus();
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            StatusLeft.Text = error.Message;
        }
        RefreshSessions();
    }

    private void RefreshSessions()
    {
        var items = new[] { left, right }.Where(view => view.Title.Length > 0)
            .Select(view => view.Title + (view.IsRunning ? " · подключён" : " · завершён")).ToList();
        Sessions.ItemsSource = items;
        SessionsTitle.Text = "СЕАНСЫ · " + items.Count;
    }

    private void UpdateStatus()
    {
        StatusLeft.Text = active.Title.Length == 0 ? "Дважды щёлкните сервер, чтобы открыть его в активной панели" : active.Title;
        StatusRight.Text = active.LastEchoMilliseconds > 0 ? $"Эхо: {active.LastEchoMilliseconds:0} мс · 2.0 прототип" : "2.0 прототип";
    }

    /// <summary>Plain `Host` aliases of ~/.ssh/config (no patterns) — enough for the prototype.</summary>
    private static List<string> ReadAliases()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
        if (!File.Exists(path)) return new List<string>();
        return File.ReadLines(path).Select(line => line.Trim())
            .Where(line => line.StartsWith("Host ", StringComparison.OrdinalIgnoreCase))
            .SelectMany(line => line[5..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(alias => alias.IndexOfAny(new[] { '*', '?', '!' }) < 0)
            .Distinct().ToList();
    }
}

using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteManager.Catalog;
using RemoteManager.Ui;
using SshManager;

namespace RemoteManager.Desktop;

/// <summary>
/// RDP on Linux and macOS, as in 1.x: the desktop opens in FreeRDP's own window (xfreerdp/sdl-freerdp; on macOS
/// without FreeRDP, Windows App through an .rdp file). The panel shows what is going on; the session lasts as long
/// as that window. FreeRDP 3 gets its arguments, password included, from an environment variable, not argv.
/// </summary>
internal sealed class ExternalRdp : Border, ISessionView
{
    private const string ArgumentsVariable = "REMOTE_MANAGER_RDP_ARGS";
    private readonly ServerItem server;
    private readonly TextBlock title = UiKit.Text("", 18, FontWeight.SemiBold), detail = UiKit.Text("", 13, color: "Muted");
    private Process process;
    private bool stopped, launched;
    private int? exitCode;
    private readonly System.Text.StringBuilder errors = new();

    public event Action Exited;
    public DateTime StartedAt { get; private set; }
    public bool IsRunning => !stopped && launched && (process == null || !process.HasExited);
    public int? ExitCode => IsRunning ? null : exitCode ?? 0;
    public string EndMessage { get; private set; }
    public Func<string, string, string, Task<(string User, string Domain, string Password)?>> AskLogin;

    public ExternalRdp(ServerItem server)
    {
        this.server = server;
        this.Res(BackgroundProperty, "Side");
        detail.TextWrapping = TextWrapping.Wrap;
        detail.MaxWidth = 460;
        detail.TextAlignment = TextAlignment.Center;
        Child = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Children = { title, detail } };
    }

    private RdpProfile Profile => server.Rdp;

    public async void Connect()
    {
        stopped = false;
        exitCode = null;
        EndMessage = null;
        errors.Clear();
        StartedAt = DateTime.UtcNow;
        string client = FindFreeRdp();
        try
        {
            if (client == null && OperatingSystem.IsMacOS())
            {
                // Windows App (Microsoft Remote Desktop) opens .rdp files; it asks for the password itself.
                string file = Path.Combine(Path.GetTempPath(), "RemoteManager-" + Profile.Id + ".rdp");
                Profile.Export(file);
                using (Process.Start(new ProcessStartInfo("open") { ArgumentList = { file }, UseShellExecute = false })) { }
                launched = true;
                process = null;
                Show("Рабочий стол открыт в Windows App", "Окно подключения открыто в Windows App. Закройте сеанс здесь, когда закончите.");
                return;
            }
            if (client == null) throw new InvalidOperationException("Установите клиент FreeRDP из репозитория вашего дистрибутива (пакет freerdp3-x11 или freerdp3-wayland).");
            string password = RdpPasswords.Read(Profile) ?? "";
            string user = Profile.User, domain = Profile.Domain;
            if (password.Length == 0 && AskLogin != null)
            {
                var login = await AskLogin(Profile.Name, Profile.Address, Profile.User);
                if (login == null) { End(0, "Подключение отменено."); return; }
                (user, domain, password) = (login.Value.User, login.Value.Domain.Length > 0 ? login.Value.Domain : domain, login.Value.Password);
            }
            var arguments = Arguments(user, domain, password);
            var start = new ProcessStartInfo(client) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            if (Major(client) >= 3)
            {
                start.ArgumentList.Add("/args-from:env:" + ArgumentsVariable);
                start.Environment[ArgumentsVariable] = string.Join("\n", arguments);
            }
            else foreach (var argument in arguments) start.ArgumentList.Add(argument); // FreeRDP 2 hides /p: right after parsing
            var started = Process.Start(start) ?? throw new IOException("Не удалось запустить " + client + ".");
            process = started;
            launched = true;
            started.EnableRaisingEvents = true;
            started.ErrorDataReceived += (_, e) => Collect(e.Data);
            started.OutputDataReceived += (_, e) => Collect(e.Data);
            started.BeginErrorReadLine();
            started.BeginOutputReadLine();
            started.Exited += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(process, started) || stopped) return;
                int code = started.ExitCode;
                string last;
                lock (errors) last = errors.ToString().Trim().Split('\n').LastOrDefault()?.Trim();
                End(code == 0 ? 0 : 1, code == 0 ? null : "FreeRDP завершился с кодом " + code + (string.IsNullOrEmpty(last) ? "." : ": " + last));
            });
            Show("Рабочий стол открыт в окне FreeRDP", "«" + Profile.Name + "» (" + Profile.Address + ") — в отдельном окне. Сеанс закроется вместе с ним.");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            End(1, error.Message);
        }
    }

    private void Collect(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (errors)
        {
            if (errors.Length > 4000) errors.Remove(0, 2000);
            errors.AppendLine(text.Length > 300 ? text[..300] : text);
        }
    }

    private List<string> Arguments(string user, string domain, string password)
    {
        if (password.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0) throw new InvalidOperationException("Пароль RDP должен быть одной строкой.");
        var list = new List<string> { "/v:" + Profile.Address, "/t:" + Profile.Name, Profile.Clipboard ? "+clipboard" : "-clipboard", "+auto-reconnect", "/cert:tofu" };
        if (user.Length > 0) list.Add("/u:" + user);
        if (domain.Length > 0) list.Add("/d:" + domain);
        if (password.Length > 0) list.Add("/p:" + password);
        list.Add(Profile.Width > 0 ? "/size:" + Profile.Width.ToString(CultureInfo.InvariantCulture) + "x" + Profile.Height.ToString(CultureInfo.InvariantCulture) : "/size:80%");
        if (Profile.Width == 0) list.Add("/dynamic-resolution");
        if (Profile.FullScreen) list.Add("/f");
        int index = 0;
        foreach (var path in Profile.Options.Drives) list.Add("/drive:" + (Path.GetFileName(path.TrimEnd('/')) is { Length: > 0 } name ? name : "drive") + (++index) + "," + path);
        if (Profile.Options.Printers) list.Add("/printer");
        if (Profile.Options.Multimon) list.Add("/multimon");
        if (Profile.Options.Gateway.Length > 0)
            list.Add("/gateway:g:" + Profile.Options.Gateway + (Profile.Options.GatewayUser.Length > 0 ? ",u:" + Profile.Options.GatewayUser : ""));
        return list;
    }

    internal static string FindFreeRdp()
    {
        bool wayland = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
        string[] x11 = { "xfreerdp3", "xfreerdp" }, sdl = { "sdl-freerdp3", "sdl-freerdp", "wlfreerdp3", "wlfreerdp" };
        foreach (var name in OperatingSystem.IsMacOS() ? sdl.Concat(x11) : wayland ? sdl.Concat(x11) : x11.Concat(sdl))
        {
            try { return PtyFactory(name); } catch (FileNotFoundException) { }
        }
        return null;
    }

    private static string PtyFactory(string name) => RemoteManager.Pty.PtyFactory.Resolve(name);

    private static int Major(string client)
    {
        if (Path.GetFileName(client).EndsWith('3')) return 3;
        try
        {
            using var version = Process.Start(new ProcessStartInfo(client, "/version") { RedirectStandardOutput = true, UseShellExecute = false });
            string text = version?.StandardOutput.ReadToEnd() ?? "";
            version?.WaitForExit(5000);
            var match = System.Text.RegularExpressions.Regex.Match(text, @"version\s+(\d+)\.");
            return match.Success ? int.Parse(match.Groups[1].Value) : 2;
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return 2; }
    }

    private void Show(string heading, string text)
    {
        title.Text = heading;
        detail.Text = text;
    }

    private void End(int code, string message)
    {
        launched = launched || code != 0;
        exitCode = code;
        EndMessage = message;
        process = null;
        launched = false;
        Show(code == 0 ? "Окно рабочего стола закрыто" : "Не удалось открыть рабочий стол", message ?? "");
        Exited?.Invoke();
    }

    public void Stop()
    {
        stopped = true;
        try { if (process is { HasExited: false }) process.Kill(); }
        catch (InvalidOperationException) { }
        process = null;
        launched = false;
    }
}

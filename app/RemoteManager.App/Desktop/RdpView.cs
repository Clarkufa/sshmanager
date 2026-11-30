using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using RemoteManager.Catalog;
using RemoteManager.Ui;
using SshManager;
using Packet = SshManager.RdpWorker.Packet;

namespace RemoteManager.Desktop;

/// <summary>
/// The embedded RDP desktop on Windows (1.x RdpDesktop on Avalonia): the FreeRDP worker process of 1.x
/// (native/rdp/worker.c, src/RdpWorker.cs) connects; frames come through shared memory, input and clipboard through
/// its pipe. Keys go as scan codes, so the server's keyboard layout applies. The remote resolution follows the panel.
/// </summary>
internal sealed class RdpView : Control, ISessionView, IDesktopView
{
    private readonly ServerItem server;
    private readonly DispatcherTimer updates, resize;
    private readonly HashSet<int> pressed = new();
    private RdpWorker worker;
    private WriteableBitmap bitmap;
    private (string User, string Domain, string Password) credential;
    private bool connected, connecting, stopped, awaitingPrompt;
    private int? exitCode;
    private string lastClipboard, error;
    private Point? pointer;

    public event Action Exited;
    public event Action Connected;
    public DateTime StartedAt { get; private set; }
    public bool IsRunning => !stopped && (connecting || connected);
    public int? ExitCode => IsRunning ? null : exitCode ?? 0;
    public string EndMessage { get; private set; }
    public PixelSize FrameSize => bitmap?.PixelSize ?? default;
    public bool Ready => connected;

    /// <summary>Questions to the user (set by the window).</summary>
    public Func<string, string, Task<bool>> ConfirmCertificate;
    public Func<string, string, string, Task<(string User, string Domain, string Password)?>> AskLogin;

    public RdpView(ServerItem server)
    {
        this.server = server;
        Focusable = true;
        ClipToBounds = true;
        updates = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => Tick());
        resize = new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Background, (_, _) => { resize.Stop(); SendSize(); });
        SizeChanged += (_, _) => { if (connected) { resize.Stop(); resize.Start(); } };
    }

    private RdpProfile Profile => server.Rdp;

    // --- connection -------------------------------------------------------------------------------------------

    public async void Connect()
    {
        Release();
        stopped = false;
        connected = false;
        connecting = true;
        exitCode = null;
        EndMessage = error = lastClipboard = null;
        StartedAt = DateTime.UtcNow;
        InvalidateVisual();
        string password = "";
        try { password = RdpPasswords.Read(Profile) ?? ""; }
        catch (Exception problem) when (problem is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        credential = (Profile.User, Profile.Domain, password);
        if (password.Length == 0 && AskLogin != null)
        {
            var login = await AskLogin(Profile.Name, Profile.Address, Profile.User);
            if (login == null) { Finish(0, "Подключение отменено."); return; }
            credential = (login.Value.User, login.Value.Domain.Length > 0 ? login.Value.Domain : Profile.Domain, login.Value.Password);
        }
        try
        {
            var next = new RdpWorker();
            worker = next;
            next.Received += (type, bytes) => Dispatcher.UIThread.Post(() => { if (worker == next) _ = Receive(type, bytes); });
            next.Ended += reason => Dispatcher.UIThread.Post(() => { if (worker == next) Finish(connected ? 255 : 1, error ?? reason); });
            next.Start(Arguments());
            updates.Start();
        }
        catch (Exception problem) when (problem is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        {
            Finish(1, problem.Message);
        }
    }

    private IEnumerable<string> Arguments()
    {
        var size = TargetSize();
        yield return "/v:" + Profile.Address;
        yield return "/size:" + size.Width.ToString(CultureInfo.InvariantCulture) + "x" + size.Height.ToString(CultureInfo.InvariantCulture);
        yield return "/bpp:32";
        var layout = new StringBuilder(9);
        if (GetKeyboardLayoutName(layout)) yield return "/kbd:layout:0x" + layout;
        yield return "/dynamic-resolution";
        yield return "/timeout:15000";
        yield return "+auto-reconnect";
        yield return "/auto-reconnect-max-retries:3";
        yield return Profile.Clipboard ? "+clipboard" : "-clipboard";
        if (credential.User.Length != 0) yield return "/u:" + credential.User;
        if (credential.Domain.Length != 0) yield return "/d:" + credential.Domain;
        if (credential.Password.Length != 0) yield return "/p:" + credential.Password;
        if (Profile.Options.Gateway.Length != 0)
        {
            yield return "/gateway:g:" + Profile.Options.Gateway;
            if (Profile.Options.GatewayUser.Length != 0) yield return "/gu:" + Profile.Options.GatewayUser;
        }
        if (Profile.Options.Printers) yield return "/printer";
        foreach (string folder in Profile.Options.Drives) yield return "/sshm-folder:" + (folder.Length == 2 ? folder + "\\" : folder);
    }

    private async Task Receive(Packet type, byte[] bytes)
    {
        switch (type)
        {
            case Packet.Connected:
                connected = true;
                connecting = false;
                SendSize();
                SyncFocus();
                Connected?.Invoke();
                break;
            case Packet.Error:
                if (bytes.Length == 4) error = "Код FreeRDP: 0x" + BitConverter.ToUInt32(bytes, 0).ToString("X8");
                break;
            case Packet.Certificate:
                var details = Encoding.UTF8.GetString(bytes).Split('\n', 3);
                if (details.Length != 3) break;
                awaitingPrompt = true;
                try
                {
                    var source = worker;
                    string title = details[0] == "1" ? "Сертификат RDP изменился" : "Не удалось проверить сертификат RDP";
                    bool allow = ConfirmCertificate != null && await ConfirmCertificate(title, details[1] + "\n" + details[2]);
                    if (source == worker) worker?.Send(Packet.TrustCertificate, new[] { (byte)(allow ? 1 : 0) });
                }
                finally { awaitingPrompt = false; }
                break;
            case Packet.RemoteClipboard:
                if (Profile.Clipboard && IsFocused && Clipboard != null)
                {
                    lastClipboard = Encoding.UTF8.GetString(bytes);
                    await Clipboard.SetTextAsync(lastClipboard);
                }
                break;
            case Packet.Authenticate:
                if (bytes.Length != 1 || AskLogin == null) break;
                bool gateway = bytes[0] != 0;
                var peer = worker;
                awaitingPrompt = true;
                try
                {
                    var login = gateway
                        ? await AskLogin(Profile.Name, Profile.Options.Gateway, Profile.Options.GatewayUser)
                        : await AskLogin(Profile.Name, Profile.Address, credential.User);
                    if (peer == worker)
                        peer.Send(Packet.Credentials, login == null ? Array.Empty<byte>()
                            : Encoding.UTF8.GetBytes(login.Value.User + "\0" + login.Value.Domain + "\0" + login.Value.Password + "\0"));
                }
                finally { awaitingPrompt = false; }
                break;
        }
    }

    private void Finish(int code, string reason)
    {
        bool normal = stopped || (reason == null && connected);
        Release();
        connected = connecting = false;
        exitCode = normal ? 0 : code;
        EndMessage = normal ? null : reason ?? "Процесс FreeRDP завершился.";
        InvalidateVisual();
        Exited?.Invoke();
    }

    private void Release()
    {
        updates.Stop();
        resize.Stop();
        var old = worker;
        worker = null;
        old?.Dispose();
        pressed.Clear();
        pointer = null;
    }

    public void Stop()
    {
        stopped = true;
        Release();
        connected = connecting = false;
    }

    // --- frames and size --------------------------------------------------------------------------------------

    private void Tick()
    {
        if (worker == null) return;
        if (!awaitingPrompt && worker.SecondsSinceActivity > (connected ? 25 : 45)) { Finish(connected ? 255 : 1, "Процесс FreeRDP перестал отвечать."); return; }
        if (pointer is Point at) { SendPointer(0x0800, at); pointer = null; }
        if (worker.ReadFrame(CopyFrame)) InvalidateVisual();
    }

    private int[] line = Array.Empty<int>();

    private void CopyFrame(IntPtr source, int width, int height)
    {
        if (bitmap == null || bitmap.PixelSize.Width != width || bitmap.PixelSize.Height != height)
        {
            bitmap?.Dispose();
            bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        }
        using var target = bitmap.Lock();
        if (line.Length < width) line = new int[width];
        for (int row = 0; row < height; row++)
        {
            Marshal.Copy(source + row * width * 4, line, 0, width);
            for (int column = 0; column < width; column++) line[column] |= unchecked((int)0xFF000000);
            Marshal.Copy(line, 0, target.Address + row * target.RowBytes, width);
        }
    }

    private PixelSize TargetSize()
    {
        if (Profile.Width > 0) return new PixelSize(Profile.Width, Profile.Height);
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        int width = (int)(Bounds.Width * scale), height = (int)(Bounds.Height * scale);
        return new PixelSize(Math.Max(640, Math.Min(8192, width)) & ~1, Math.Max(480, Math.Min(8192, height)));
    }

    private void SendSize()
    {
        var size = TargetSize();
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        worker?.Send(Packet.Resize, size.Width, size.Height, (int)Math.Round(96 * scale));
    }

    private Rect Area()
    {
        if (bitmap == null || Bounds.Width <= 0 || Bounds.Height <= 0) return default;
        double scale = Math.Min(Bounds.Width / bitmap.PixelSize.Width, Bounds.Height / bitmap.PixelSize.Height);
        double width = bitmap.PixelSize.Width * scale, height = bitmap.PixelSize.Height * scale;
        return new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height);
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(new SolidColorBrush(Color.FromRgb(0x11, 0x13, 0x18)), new Rect(Bounds.Size));
        if (bitmap != null)
        {
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
                context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), Area());
        }
        else if (connecting)
        {
            var text = new FormattedText("Подключение к " + server.Name + "…", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Inter"), 14, new SolidColorBrush(Color.FromRgb(0xA0, 0xA7, 0xB4)));
            context.DrawText(text, new Point((Bounds.Width - text.Width) / 2, (Bounds.Height - text.Height) / 2));
        }
    }

    internal void SaveFrame(string path) => bitmap?.Save(path);

    // --- input ------------------------------------------------------------------------------------------------

    private void SendPointer(int flags, Point point)
    {
        var area = Area();
        if (!connected || worker == null || area.Width <= 0) return;
        int x = Math.Clamp((int)((point.X - area.X) * bitmap.PixelSize.Width / area.Width), 0, bitmap.PixelSize.Width - 1);
        int y = Math.Clamp((int)((point.Y - area.Y) * bitmap.PixelSize.Height / area.Height), 0, bitmap.PixelSize.Height - 1);
        worker.Send(Packet.Mouse, flags, x, y);
    }

    private static int ButtonFlags(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => 0x1000,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => 0x2000,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => 0x4000,
        PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton1Released => 0x10001,
        PointerUpdateKind.XButton2Pressed or PointerUpdateKind.XButton2Released => 0x10002,
        _ => 0,
    };

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        pointer = null;
        var point = e.GetCurrentPoint(this);
        if (Area().Contains(point.Position)) SendPointer(ButtonFlags(point.Properties.PointerUpdateKind) | 0x8000, point.Position);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        pointer = null;
        var point = e.GetCurrentPoint(this);
        SendPointer(ButtonFlags(point.Properties.PointerUpdateKind), point.Position);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e) => pointer = e.GetPosition(this);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        int delta = Math.Clamp((int)(e.Delta.Y * 120), -255, 255);
        if (delta != 0) SendPointer(0x0200 | (delta & 0x1ff), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e) => SendKey(e, false);
    protected override void OnKeyUp(KeyEventArgs e) => SendKey(e, true);

    private void SendKey(KeyEventArgs e, bool up)
    {
        if (!connected || worker == null) return;
        // Ctrl+Alt+Enter is the window's (full screen).
        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
        int scan = ScanCodes.Of(e.PhysicalKey);
        e.Handled = true;
        if (scan == 0) return;
        if (up) pressed.Remove(scan); else pressed.Add(scan);
        worker.Send(Packet.Key, (up ? 0x8000 : 0) | (scan & 0x100), scan & 0xff);
    }

    /// <summary>Ctrl+Alt+Del on the server.</summary>
    public void SendCtrlAltDel()
    {
        if (!connected || worker == null) return;
        foreach (int scan in new[] { 0x1D, 0x38, 0x153 }) worker.Send(Packet.Key, scan & 0x100, scan & 0xff);
        foreach (int scan in new[] { 0x153, 0x38, 0x1D }) worker.Send(Packet.Key, 0x8000 | (scan & 0x100), scan & 0xff);
        Focus();
    }

    protected override void OnGotFocus(Avalonia.Input.GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        SyncFocus();
    }

    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
    {
        foreach (int scan in pressed) worker?.Send(Packet.Key, 0x8000 | (scan & 0x100), scan & 0xff);
        pressed.Clear();
        base.OnLostFocus(e);
    }

    private IClipboard Clipboard => TopLevel.GetTopLevel(this)?.Clipboard;

    private async void SyncFocus()
    {
        if (!connected || worker == null || !IsFocused) return;
        int toggles = (Toggled(0x91) ? 1 : 0) | (Toggled(0x90) ? 2 : 0) | (Toggled(0x14) ? 4 : 0); // Scroll, Num, Caps Lock
        worker.Send(Packet.Focus, toggles);
        if (!Profile.Clipboard || Clipboard == null) return;
        string text = await Clipboard.TryGetTextAsync();
        if (text == null || text == lastClipboard || Encoding.UTF8.GetByteCount(text) > 1024 * 1024) return;
        if (worker?.Send(Packet.LocalClipboard, Encoding.UTF8.GetBytes(text)) == true) lastClipboard = text;
    }

    private static bool Toggled(int key) => OperatingSystem.IsWindows() && (GetKeyState(key) & 1) != 0;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetKeyboardLayoutName(StringBuilder layout);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);
}

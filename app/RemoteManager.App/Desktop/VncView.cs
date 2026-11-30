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

namespace RemoteManager.Desktop;

/// <summary>
/// A VNC desktop in a workspace panel (1.x VncDesktop on Avalonia): the shared RFB client (src/VncClient.cs) fills a
/// 0x00RRGGBB frame; it is copied into a bitmap and drawn to fit the panel (or 1:1 for «Исходный размер»). Mouse and
/// keyboard go to the server unless the profile is view-only; text copied on the server lands in the clipboard here,
/// and the local clipboard is offered to the server when the desktop gets focus. «Через SSH-сервер» opens the tunnel
/// first (src/VncTunnel.cs).
/// </summary>
internal sealed class VncView : Control, ISessionView, IDesktopView
{
    private readonly ServerItem server;
    private readonly string configPath;
    private VncClient client;
    private SshTunnel tunnel;
    private WriteableBitmap bitmap;
    private bool dirty, connecting, stopped, everConnected;
    private int? exitCode;
    private string lastClipboard;
    private int buttons;
    private readonly DispatcherTimer frames;
    private int[] line = Array.Empty<int>();

    public event Action Exited;
    public event Action Connected;
    public DateTime StartedAt { get; private set; }
    public bool IsRunning => !stopped && (connecting || client != null);
    public int? ExitCode => IsRunning ? null : exitCode ?? 0;
    public string EndMessage { get; private set; }
    public string DesktopName => client?.DesktopName ?? "";
    public PixelSize FrameSize => bitmap?.PixelSize ?? default;

    /// <summary>Tests: the frame as PNG.</summary>
    internal void SaveFrame(string path) => bitmap?.Save(path);

    /// <summary>Tests: how many different colours a sample of the frame has (a real desktop has many).</summary>
    internal int SampleColors()
    {
        var frame = client?.Frame;
        if (frame?.Pixels == null) return 0;
        lock (frame.Lock) return frame.Pixels.Where((_, index) => index % 13 == 0).Distinct().Count();
    }
    /// <summary>The password of this connection (TightVNC file transfer opens its own connection with it).</summary>
    internal string Password { get; private set; }
    public bool Ready => client != null && !connecting;

    /// <summary>Ctrl+Alt+Del on the server (the local one would go to this computer).</summary>
    public void SendCtrlAltDel()
    {
        if (!Interactive) return;
        foreach (uint key in new uint[] { 0xffe3, 0xffe9, 0xffff }) client.SendKey(key, true);
        foreach (uint key in new uint[] { 0xffff, 0xffe9, 0xffe3 }) client.SendKey(key, false);
        Focus();
    }

    /// <summary>Password asked before connecting when none is saved (set by the window).</summary>
    public Func<Task<string>> AskPassword;

    public VncView(ServerItem server, string configPath)
    {
        this.server = server;
        this.configPath = configPath;
        Focusable = true;
        ClipToBounds = true;
        // At most ~60 copies of the frame per second; the decoder thread only marks it dirty.
        frames = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => CopyFrame());
        GotFocus += (_, _) => _ = OfferClipboard();
    }

    // --- connection -------------------------------------------------------------------------------------------

    public async void Connect()
    {
        Close();
        stopped = false;
        exitCode = null;
        EndMessage = null;
        connecting = true;
        everConnected = false;
        StartedAt = DateTime.UtcNow;
        InvalidateVisual();
        var profile = server.Vnc;
        try
        {
            string password = VncPasswords.Read(profile);
            if (string.IsNullOrEmpty(password) && AskPassword != null)
            {
                password = await AskPassword();
                if (password == null) { Fail(0, "Подключение отменено."); return; }
            }
            Password = password ?? "";
            string host = profile.Host;
            int port = profile.Port;
            if (profile.Via.Length > 0)
            {
                SshTunnel.ConfigOverride = configPath;
                tunnel = await Task.Run(() => SshTunnel.Open(profile.Via, profile.Host, profile.Port));
                host = "127.0.0.1";
                port = tunnel.LocalPort;
            }
            var vnc = new VncClient { ViewOnly = profile.ViewOnly, ClipboardEnabled = profile.Clipboard };
            vnc.Connected += () => Dispatcher.UIThread.Post(() => { connecting = false; everConnected = true; frames.Start(); Connected?.Invoke(); });
            vnc.Resized += _ => { dirty = true; };
            vnc.Updated += _ => { dirty = true; };
            vnc.ClipboardReceived += text => Dispatcher.UIThread.Post(() => _ = SetClipboard(text));
            vnc.Disconnected += error => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(client, vnc)) return;
                client = null;
                frames.Stop();
                tunnel?.Dispose();
                tunnel = null;
                if (error == null) { Fail(0, null); return; }
                Fail(everConnected ? 255 : 1, error.Message);
            });
            client = vnc;
            vnc.Start(host, port, password ?? "");
        }
        catch (Exception error) when (error is RfbException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Fail(1, error.Message);
        }
    }

    private void Fail(int code, string message)
    {
        connecting = false;
        exitCode = code;
        EndMessage = message;
        InvalidateVisual();
        Exited?.Invoke();
    }

    private void Close()
    {
        frames.Stop();
        var old = client;
        client = null;
        old?.Dispose();
        tunnel?.Dispose();
        tunnel = null;
    }

    public void Stop()
    {
        stopped = true;
        Close();
    }

    // --- frame ------------------------------------------------------------------------------------------------

    private void CopyFrame()
    {
        if (!dirty || client == null) return;
        dirty = false;
        var frame = client.Frame;
        lock (frame.Lock)
        {
            if (frame.Pixels == null) return;
            if (bitmap == null || bitmap.PixelSize.Width != frame.Width || bitmap.PixelSize.Height != frame.Height)
            {
                bitmap?.Dispose();
                bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            }
            using var target = bitmap.Lock();
            // 0x00RRGGBB little-endian is B, G, R, 0; the alpha byte is set to 0xFF so every renderer treats it as opaque.
            if (line.Length < frame.Width) line = new int[frame.Width];
            for (int row = 0; row < frame.Height; row++)
            {
                int start = row * frame.Width;
                for (int column = 0; column < frame.Width; column++) line[column] = frame.Pixels[start + column] | unchecked((int)0xFF000000);
                System.Runtime.InteropServices.Marshal.Copy(line, 0, target.Address + row * target.RowBytes, frame.Width);
            }
        }
        InvalidateVisual();
    }

    /// <summary>Where the frame is drawn: fitted into the panel keeping proportions, or 1:1 at the top left.</summary>
    private Rect Placement()
    {
        if (bitmap == null) return default;
        double width = bitmap.PixelSize.Width, height = bitmap.PixelSize.Height;
        if (server.Vnc?.Scale == VncProfile.NativeScale) return new Rect(0, 0, width, height);
        double scale = Math.Min(Bounds.Width / width, Bounds.Height / height);
        if (double.IsNaN(scale) || scale <= 0) scale = 1;
        return new Rect((Bounds.Width - width * scale) / 2, (Bounds.Height - height * scale) / 2, width * scale, height * scale);
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(new SolidColorBrush(Color.FromRgb(0x11, 0x13, 0x18)), new Rect(Bounds.Size));
        if (bitmap != null)
        {
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
                context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), Placement());
        }
        else if (connecting)
        {
            var text = new FormattedText("Подключение к " + server.Name + "…", System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Inter"), 14, new SolidColorBrush(Color.FromRgb(0xA0, 0xA7, 0xB4)));
            context.DrawText(text, new Point((Bounds.Width - text.Width) / 2, (Bounds.Height - text.Height) / 2));
        }
    }

    // --- input ------------------------------------------------------------------------------------------------

    private bool Interactive => client != null && !connecting && server.Vnc?.ViewOnly != true;

    private (int X, int Y)? ToFrame(Point point)
    {
        var place = Placement();
        if (bitmap == null || place.Width <= 0) return null;
        int x = (int)((point.X - place.X) * bitmap.PixelSize.Width / place.Width);
        int y = (int)((point.Y - place.Y) * bitmap.PixelSize.Height / place.Height);
        return (Math.Clamp(x, 0, bitmap.PixelSize.Width - 1), Math.Clamp(y, 0, bitmap.PixelSize.Height - 1));
    }

    private void SendPointer(PointerEventArgs e, int extra = 0)
    {
        if (!Interactive || ToFrame(e.GetPosition(this)) is not { } at) return;
        var properties = e.GetCurrentPoint(this).Properties;
        buttons = (properties.IsLeftButtonPressed ? 1 : 0) | (properties.IsMiddleButtonPressed ? 2 : 0) | (properties.IsRightButtonPressed ? 4 : 0);
        client.SendPointer(buttons | extra, at.X, at.Y);
        if (extra != 0) client.SendPointer(buttons, at.X, at.Y);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        SendPointer(e);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) { SendPointer(e); e.Handled = true; }
    protected override void OnPointerMoved(PointerEventArgs e) => SendPointer(e);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        // Wheel up is button 4 (mask 8), down button 5 (16); left/right 6 and 7.
        int mask = e.Delta.Y > 0 ? 8 : e.Delta.Y < 0 ? 16 : e.Delta.X > 0 ? 64 : e.Delta.X < 0 ? 32 : 0;
        if (mask != 0) SendPointer(e, mask);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!Interactive) return;
        bool shortcut = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (VncKeysAvalonia.Special(e.Key) is uint special) { client.SendKey(special, true); held.Add(e.Key, special); e.Handled = true; }
        else if (shortcut && VncKeysAvalonia.Plain(e.Key, e.KeyModifiers.HasFlag(KeyModifiers.Shift)) is uint plain)
        {
            // Ctrl+C and the like: no TextInput comes, so the letter goes from here.
            client.SendKey(plain, true);
            client.SendKey(plain, false);
            e.Handled = true;
        }
    }

    private readonly Dictionary<Key, uint> held = new();

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (client == null) return;
        if (held.Remove(e.Key, out uint keysym)) { client.SendKey(keysym, false); e.Handled = true; }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (!Interactive || string.IsNullOrEmpty(e.Text)) return;
        foreach (var rune in e.Text.EnumerateRunes())
        {
            if (rune.Value < 0x20 || rune.Value == 0x7f) continue; // Enter, Tab, Backspace come as keys
            uint keysym = VncKeysAvalonia.FromCharacter(rune.Value);
            client.SendKey(keysym, true);
            client.SendKey(keysym, false);
        }
        e.Handled = true;
    }

    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
    {
        // Release modifiers still down on the server (Alt+Tab away, for example).
        foreach (var keysym in held.Values) client?.SendKey(keysym, false);
        held.Clear();
        base.OnLostFocus(e);
    }

    // --- clipboard --------------------------------------------------------------------------------------------

    private IClipboard Clipboard => TopLevel.GetTopLevel(this)?.Clipboard;

    private async Task SetClipboard(string text)
    {
        if (Clipboard == null || text == null) return;
        lastClipboard = text;
        await Clipboard.SetTextAsync(text);
    }

    private async Task OfferClipboard()
    {
        if (client == null || server.Vnc?.Clipboard != true || Clipboard == null) return;
        string text = await Clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text) || text == lastClipboard) return;
        lastClipboard = text;
        client?.SendClipboard(text);
    }
}

/// <summary>Avalonia keys → X11 keysyms for VNC KeyEvent (the 1.x table, src/VncKeys.cs, for WinForms keys).</summary>
internal static class VncKeysAvalonia
{
    public static uint? Special(Key key) => key switch
    {
        Key.Back => 0xff08, Key.Tab => 0xff09, Key.Enter => 0xff0d, Key.Escape => 0xff1b, Key.Insert => 0xff63, Key.Delete => 0xffff,
        Key.Home => 0xff50, Key.Left => 0xff51, Key.Up => 0xff52, Key.Right => 0xff53, Key.Down => 0xff54,
        Key.PageUp => 0xff55, Key.PageDown => 0xff56, Key.End => 0xff57,
        Key.LeftShift => 0xffe1, Key.RightShift => 0xffe2, Key.LeftCtrl => 0xffe3, Key.RightCtrl => 0xffe4,
        Key.LeftAlt => 0xffe9, Key.RightAlt => 0xffea, Key.LWin => 0xffeb, Key.RWin => 0xffec,
        Key.CapsLock => 0xffe5, Key.Apps => 0xff67, Key.Pause => 0xff13, Key.PrintScreen => 0xff61,
        >= Key.F1 and <= Key.F24 => 0xffbe + (uint)(key - Key.F1),
        _ => null,
    };

    /// <summary>Letters and digits for shortcuts (Ctrl+C), where no text input arrives.</summary>
    public static uint? Plain(Key key, bool shift) => key switch
    {
        >= Key.A and <= Key.Z => (uint)((shift ? 'A' : 'a') + (key - Key.A)),
        >= Key.D0 and <= Key.D9 => (uint)('0' + (key - Key.D0)),
        Key.Space => 0x20,
        _ => null,
    };

    /// <summary>Latin-1 characters are their own keysym; others use the Unicode keysym range.</summary>
    public static uint FromCharacter(int codepoint) => codepoint switch
    {
        '\r' or '\n' => 0xff0d,
        '\t' => 0xff09,
        >= 0x20 and <= 0x7e or >= 0xa0 and <= 0xff => (uint)codepoint,
        _ => 0x01000000u | (uint)codepoint,
    };
}

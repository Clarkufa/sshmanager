using System.Text;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using RemoteManager.Catalog;
using SshManager;
using Uri = Android.Net.Uri;

namespace RemoteManager.Mobile;

public sealed partial class MainActivity
{
    private void OpenRdp(ServerItem item)
    {
        var profile = item.Rdp;
        string host = profile.Host.Contains(':') ? "[" + profile.Host + "]" : profile.Host;
        var options = new List<string>
        {
            "full%20address=s:" + System.Uri.EscapeDataString(host + ":" + profile.Port),
            "redirectclipboard=i:" + (profile.Clipboard ? "1" : "0")
        };
        if (profile.User.Length != 0) options.Add("username=s:" + System.Uri.EscapeDataString(profile.User));
        if (profile.Domain.Length != 0) options.Add("domain=s:" + System.Uri.EscapeDataString(profile.Domain));
        if (profile.Options.Gateway.Length != 0)
        {
            options.Add("gatewayhostname=s:" + System.Uri.EscapeDataString(profile.Options.Gateway));
            options.Add("gatewayusagemethod=i:1");
        }
        try
        {
            // aFreeRDP handles the Microsoft scheme differently. Give it a standard .rdp document.
            if (OpenFreeRdp(profile))
            {
                catalog.RecordRecent(item);
                return;
            }
            using var intent = new Intent(Intent.ActionView, Uri.Parse("rdp://" + string.Join('&', options)));
            intent.AddFlags(ActivityFlags.NewTask);
            StartActivity(intent);
            catalog.RecordRecent(item);
        }
        catch (ActivityNotFoundException)
        {
            Message("Подключение RDP", "Для открытия этого подключения установите Windows App или aFreeRDP.");
        }
        catch (Exception error) { Message("Подключение RDP", error.Message); }
    }

    private bool OpenFreeRdp(RdpProfile profile)
    {
        const string freeRdp = "com.freerdp.afreerdp";
        try { using var installed = PackageManager!.GetApplicationInfo(freeRdp, 0); }
        catch (global::Android.Content.PM.PackageManager.NameNotFoundException) { return false; }
        var uri = RdpDocumentProvider.Prepare(this, profile);
        using var launch = new Intent(Intent.ActionView);
        launch.SetPackage(freeRdp);
        launch.SetDataAndType(uri, RdpDocumentProvider.Mime);
        launch.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
        try { StartActivity(launch); return true; }
        catch (ActivityNotFoundException) { return false; }
    }

    private void OpenVnc(ServerItem item, bool newSession)
    {
        var existing = newSession ? null : desktops.FirstOrDefault(session => session.Item.Key == item.Key);
        if (existing != null) { ShowVnc(existing); return; }
        var desktop = new VncPage(item);
        desktops.Add(desktop);
        ShowVnc(desktop);
        desktop.Connect();
    }

    private void ShowVnc(VncPage desktop)
    {
        activeDesktop = desktop;
        desktop.Attach(this);
        Begin(Page.Desktop, desktop.Item.Name, desktop.Item.Address, false, ShowSessions);
        var status = Row();
        status.SetPadding(Dp(12), Dp(4), Dp(8), Dp(4));
        status.SetBackgroundColor(Panel);
        var signal = Label(desktop.Status, 13, muted: true);
        status.AddView(signal, Share());
        desktop.StatusView = signal;
        var menu = MenuButton("Действия сеанса", () =>
        {
            var actions = new List<(int, string, Action)>
            {
                (Symbol.Refresh, "Переподключиться", desktop.Connect),
                (Symbol.Stop, "Завершить сеанс", () => { desktops.Remove(desktop); desktop.Dispose(); ShowSessions(); })
            };
            if (desktop.Item.Vnc.FilesVia.Length != 0) actions.Insert(1, (Symbol.Folder, "Файлы", () => ShowFiles(desktop.Item)));
            return actions.ToArray();
        });
        status.AddView(menu, new LinearLayout.LayoutParams(Dp(48), -2));
        body.AddView(status, Match());

        if (desktop.Surface.Parent is ViewGroup previous) previous.RemoveView(desktop.Surface);
        body.AddView(desktop.Surface, Match(1));
        var controls = Row();
        controls.SetBackgroundColor(Panel);
        controls.SetPadding(Dp(8), Dp(5), Dp(8), Dp(5));
        controls.AddView(ActionButton("Клавиатура", () => _ = EnterText(), icon: Symbol.Keyboard), new LinearLayout.LayoutParams(-2, -2));
        Space(controls, 6);
        controls.AddView(ActionButton("Правая кнопка", desktop.Surface.RightClick, icon: Symbol.Mouse), new LinearLayout.LayoutParams(-2, -2));
        Space(controls, 6);
        controls.AddView(ActionButton("Ctrl+Alt+Del", desktop.SendCtrlAltDel), new LinearLayout.LayoutParams(-2, -2));
        Space(controls, 6);
        controls.AddView(ActionButton("Вставить", () =>
        {
            var clipboard = (ClipboardManager)GetSystemService(ClipboardService);
            if (clipboard?.PrimaryClip?.GetItemAt(0)?.Text is string text) desktop.SendClipboard(text);
        }, icon: Symbol.Clipboard), new LinearLayout.LayoutParams(-2, -2));
        var scroll = new HorizontalScrollView(this) { FillViewport = true, HorizontalScrollBarEnabled = false };
        scroll.AddView(controls);
        body.AddView(scroll, Match());

        async Task EnterText()
        {
            string text = await Prompt("Клавиатура", "Текст", secret: false);
            if (text != null) desktop.SendText(text);
        }
    }

    private sealed class VncPage : IDisposable
    {
        private CancellationTokenSource cancellation;
        private VncClient client;
        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal ServerItem Item { get; }
        internal VncSurface Surface { get; private set; }
        internal TextView StatusView { private get; set; }
        internal string Status { get; private set; } = "Подключение…";
        internal bool IsLive => cancellation != null;

        internal VncPage(ServerItem item) => Item = item;

        internal void Attach(MainActivity activity) => Surface ??= new VncSurface(activity) { Client = client };

        internal void Detach()
        {
            if (Surface?.Parent is ViewGroup parent) parent.RemoveView(Surface);
            if (Surface != null) Surface.Client = null;
            Surface = null;
            StatusView = null;
        }

        internal void Connect()
        {
            if (sessionActivity is not { } activity) return;
            var route = activity.Route();
            var jump = activity.catalog.Servers.FirstOrDefault(item => item.Kind == ServerKind.Ssh &&
                item.Name.Equals(Item.Vnc.Via, StringComparison.OrdinalIgnoreCase));
            DisposeConnection();
            var job = new CancellationTokenSource();
            cancellation = job;
            SessionService.Update();
            SetStatus("Подключение…");
            _ = Open(job, route, jump);
        }

        private async Task Open(CancellationTokenSource job, SshRoute route, ServerItem jump)
        {
            var token = job.Token;
            bool started = false;
            VncClient next = null;
            try
            {
                string host = Item.Host;
                uint port = (uint)Item.Port;
                string secret = VncPasswords.Read(Item.Vnc);
                if (secret == null) secret = await AskSessionUi(token, activity => activity.Prompt(Item.Name, "Пароль VNC"));
                token.ThrowIfCancellationRequested();
                if (secret == null) throw new OperationCanceledException();
                if (Item.Vnc.Via.Length > 0)
                {
                    if (jump == null) throw new InvalidOperationException("SSH-сервер для туннеля не найден.");
                    string target = host;
                    port = await Task.Run(() => route.Tunnel(jump, target, port, token), token);
                    host = "127.0.0.1";
                }
                token.ThrowIfCancellationRequested();
                client = next = new VncClient { ViewOnly = Item.Vnc.ViewOnly, ClipboardEnabled = Item.Vnc.Clipboard };
                if (Surface != null) Surface.Client = next;
                next.Connected += () => sessionHandler.Post(() =>
                {
                    if (cancellation != job) return;
                    SetStatus("Подключено");
                    sessionActivity?.catalog.RecordRecent(Item);
                });
                next.Updated += _ => Surface?.PostInvalidateOnAnimation();
                next.ClipboardReceived += text => sessionHandler.Post(() =>
                {
                    if (cancellation == job && sessionActivity is { page: Page.Desktop } activity && activity.activeDesktop == this)
                        activity.Copy(text);
                });
                next.Disconnected += error =>
                {
                    var finished = next;
                    sessionHandler.Post(() =>
                    {
                        if (cancellation == job)
                        {
                            cancellation = null;
                            if (Surface != null) Surface.Client = null;
                            client = null;
                            SetStatus(error?.Message ?? "Сеанс завершён");
                            SessionService.Update();
                        }
                        finished.Dispose();
                        job.Dispose();
                    });
                    route.Dispose();
                };
                next.Start(host, (int)port, secret);
                started = true;
            }
            catch (Exception error)
            {
                if (cancellation == job)
                {
                    cancellation = null;
                    if (Surface != null) Surface.Client = null;
                    client = null;
                    SetStatus(error is OperationCanceledException ? "Сеанс завершён" : error.Message);
                    SessionService.Update();
                }
            }
            finally
            {
                if (!started)
                {
                    next?.Dispose();
                    route.Dispose();
                    job.Dispose();
                }
            }
        }

        private void SetStatus(string value)
        {
            Status = value;
            if (StatusView != null) StatusView.Text = value;
            if (sessionActivity is { page: Page.Sessions } activity && desktops.Contains(this)) activity.ShowSessions();
        }

        internal void SendCtrlAltDel()
        {
            var current = client;
            if (current == null) return;
            foreach (uint key in new uint[] { 0xffe3, 0xffe9, 0xffff }) current.SendKey(key, true);
            foreach (uint key in new uint[] { 0xffff, 0xffe9, 0xffe3 }) current.SendKey(key, false);
        }

        internal void SendText(string text)
        {
            var current = client;
            if (current == null) return;
            foreach (var rune in text.EnumerateRunes())
            {
                uint key = rune.Value switch
                {
                    '\n' or '\r' => 0xff0d,
                    '\t' => 0xff09,
                    <= 0xff => (uint)rune.Value,
                    _ => 0x01000000u | (uint)rune.Value
                };
                current.SendKey(key, true);
                current.SendKey(key, false);
            }
        }

        internal void SendClipboard(string text) => client?.SendClipboard(text);

        private void DisposeConnection()
        {
            var active = cancellation;
            cancellation = null;
            active?.Cancel();
            client?.Close();
            client = null;
            if (Surface != null) Surface.Client = null;
        }

        public void Dispose()
        {
            DisposeConnection();
            Detach();
            SessionService.Update();
        }
    }

    private sealed class VncSurface : View
    {
        private VncClient client;
        private Bitmap frame;
        private int[] pixels = [];
        private RectF display = new();
        private float zoom = 1, left, top, startX, startY, lastX, lastY, span;
        private int x, y;
        private bool panning, touched;

        internal VncSurface(Context context) : base(context)
        {
            ContentDescription = "Удалённый рабочий стол";
            SetBackgroundColor(Color.ParseColor("#0F141C"));
        }

        internal VncClient Client
        {
            set
            {
                if (client == value) return;
                client = value;
                frame?.Dispose();
                frame = null;
                pixels = [];
                zoom = 1;
                left = top = 0;
                Invalidate();
            }
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            if (client == null) return;
            var source = client.Frame;
            lock (source.Lock)
            {
                if (source.Pixels == null) return;
                if (frame == null || frame.Width != source.Width || frame.Height != source.Height)
                {
                    frame?.Dispose();
                    frame = Bitmap.CreateBitmap(source.Width, source.Height, Bitmap.Config.Argb8888!);
                    pixels = new int[source.Pixels.Length];
                }
                for (int i = 0; i < pixels.Length; i++) pixels[i] = source.Pixels[i] | unchecked((int)0xff000000);
            }
            frame!.SetPixels(pixels, 0, frame.Width, 0, 0, frame.Width, frame.Height);
            float scale = Math.Min(Width / (float)frame.Width, Height / (float)frame.Height) * zoom;
            float w = frame.Width * scale, h = frame.Height * scale;
            left = Math.Clamp(left, -Math.Max(0, (w - Width) / 2), Math.Max(0, (w - Width) / 2));
            top = Math.Clamp(top, -Math.Max(0, (h - Height) / 2), Math.Max(0, (h - Height) / 2));
            float offsetX = (Width - w) / 2 + left, offsetY = (Height - h) / 2 + top;
            display.Set(offsetX, offsetY, offsetX + w, offsetY + h);
            canvas.DrawBitmap(frame, null, display, null);
        }

        public override bool OnTouchEvent(MotionEvent motion)
        {
            if (frame == null || client == null) return false;
            float px = motion.GetX(), py = motion.GetY();
            switch (motion.ActionMasked)
            {
                case MotionEventActions.Down:
                    startX = lastX = px;
                    startY = lastY = py;
                    panning = false;
                    touched = false;
                    return true;
                case MotionEventActions.PointerDown:
                    if (touched) client.SendPointer(0, x, y);
                    touched = false;
                    panning = true;
                    span = Span(motion);
                    return true;
                case MotionEventActions.Move when motion.PointerCount > 1:
                    float next = Span(motion);
                    if (span > 0) zoom = Math.Clamp(zoom * next / span, 1, 5);
                    float centerX = (motion.GetX(0) + motion.GetX(1)) / 2;
                    float centerY = (motion.GetY(0) + motion.GetY(1)) / 2;
                    if (panning && span > 0) { left += centerX - lastX; top += centerY - lastY; }
                    lastX = centerX;
                    lastY = centerY;
                    span = next;
                    Invalidate();
                    return true;
                case MotionEventActions.Move:
                    if (panning) return true;
                    if (!touched && Math.Abs(px - startX) + Math.Abs(py - startY) > ViewConfiguration.Get(Context!)!.ScaledTouchSlop)
                        touched = true;
                    if (touched) Point(px, py, 1);
                    return true;
                case MotionEventActions.Up:
                    if (!panning)
                    {
                        if (!touched) Point(px, py, 1);
                        Point(px, py, 0);
                        PerformClick();
                    }
                    return true;
                case MotionEventActions.Cancel:
                    client.SendPointer(0, x, y);
                    return true;
                default:
                    return true;
            }
        }

        public override bool PerformClick() { base.PerformClick(); return true; }

        private static float Span(MotionEvent motion)
        {
            float dx = motion.GetX(0) - motion.GetX(1), dy = motion.GetY(0) - motion.GetY(1);
            return MathF.Sqrt(dx * dx + dy * dy);
        }

        private void Point(float px, float py, int mask)
        {
            if (frame == null || display.Width() <= 0 || display.Height() <= 0) return;
            x = Math.Clamp((int)((px - display.Left) * frame.Width / display.Width()), 0, frame.Width - 1);
            y = Math.Clamp((int)((py - display.Top) * frame.Height / display.Height()), 0, frame.Height - 1);
            client?.SendPointer(mask, x, y);
        }

        internal void RightClick()
        {
            client?.SendPointer(4, x, y);
            client?.SendPointer(0, x, y);
        }
    }
}

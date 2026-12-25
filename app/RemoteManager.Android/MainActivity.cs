using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Window;
using Android.Widget;
using RemoteManager.Catalog;
using SshManager;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;
using View = Android.Views.View;
using Uri = Android.Net.Uri;

namespace RemoteManager.Mobile;

[Activity(Label = "Remote Manager", Icon = "@mipmap/rm_launcher", MainLauncher = true, Exported = true,
    Theme = "@android:style/Theme.Material.NoActionBar",
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.Keyboard,
    WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed partial class MainActivity : Activity
{
    private enum Page { Servers, Sessions, Settings, Updates, Editor, Terminal, Files, Desktop }

    private LinearLayout root, body;
    private ServerCatalog catalog;
    private Page page;
    private bool dark, archiveBusy;
    private string search = "";
    private ServerKind? filter;
    private int terminalSize = 14;
    // The foreground service keeps this connection state alive between Activity instances.
    private static readonly List<TerminalPage> terminals = new();
    private static readonly List<VncPage> desktops = new();
    private static readonly Handler sessionHandler = new(Looper.MainLooper!);
    private static MainActivity sessionActivity;
    private static FilesPage activeFiles;
    private readonly CancellationTokenSource activityLifetime = new();
    private TerminalPage activeTerminal;
    private VncPage activeDesktop;
    private const int DocumentRequest = 81;
    private const int NotificationRequest = 83;
    private TaskCompletionSource<Uri> documentRequest;
    private BackCallback backCallback;

    internal static bool HasLiveSessions => terminals.Any(session => session.IsLive) ||
        desktops.Any(session => session.IsLive) || activeFiles?.IsLive == true;

    private Color Background => Color.ParseColor(dark ? "#101721" : "#F2F5FB");
    private Color Surface => Color.ParseColor(dark ? "#1B2533" : "#FFFFFF");
    private Color Panel => Color.ParseColor(dark ? "#18212E" : "#E9EFF8");
    private Color Line => Color.ParseColor(dark ? "#344254" : "#DCE5F2");
    private Color Ink => Color.ParseColor(dark ? "#EDF3FB" : "#15243B");
    private Color Muted => Color.ParseColor(dark ? "#AFBED1" : "#51627B");
    private Color Accent => Color.ParseColor(dark ? "#93B7FF" : "#2455CB");
    private Color AccentInk => Color.ParseColor(dark ? "#0B1220" : "#FFFFFF");
    private Color Selected => Color.ParseColor(dark ? "#243855" : "#DEE9FF");
    private Color SelectedInk => Color.ParseColor(dark ? "#B8D0FF" : "#1744A5");
    private Color Danger => Color.ParseColor(dark ? "#FF979D" : "#BA2332");

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var prefs = GetPreferences(FileCreationMode.Private)!;
        dark = prefs.GetBoolean("dark", (Resources!.Configuration!.UiMode & UiMode.NightMask) == UiMode.NightYes);
        terminalSize = Math.Clamp(prefs.GetInt("terminal-font", 14), 9, 24);

        string directory = NoBackupFilesDir!.AbsolutePath;
        string ssh = Path.Combine(directory, ".ssh");
        Directory.CreateDirectory(ssh);
        var application = ApplicationContext!;
        CoreSetup.Initialize(() => new AndroidCredentialStore(application));
        catalog = new ServerCatalog(ssh, Path.Combine(directory, "tabs.xml"));
        catalog.Load();

        root = Column();
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && !OperatingSystem.IsAndroidVersionAtLeast(35))
            Window!.SetDecorFitsSystemWindows(false);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            backCallback = new BackCallback(HandleBack);
            OnBackInvokedDispatcher!.RegisterOnBackInvokedCallback(0, backCallback);
        }
        root.SetOnApplyWindowInsetsListener(new SystemInsets());
        SetContentView(root);
        sessionActivity = this;
        RestoreSessionPage(savedInstanceState);
        StartUpdateChecks();
    }

    private void RestoreSessionPage(Bundle state)
    {
        var savedPage = (Page)(state?.GetInt("session-page", -1) ?? -1);
        string id = state?.GetString("session-id");
        if (savedPage == Page.Terminal && terminals.FirstOrDefault(session => session.Id == id) is { } terminal)
            ShowTerminal(terminal);
        else if (savedPage == Page.Desktop && desktops.FirstOrDefault(session => session.Id == id) is { } desktop)
            ShowVnc(desktop);
        else if ((savedPage == Page.Files || state == null) && activeFiles != null)
            ShowFilesPage(activeFiles);
        else if (savedPage == Page.Sessions || (state == null && (terminals.Count > 0 || desktops.Count > 0)))
            ShowSessions();
        else
            ShowServers();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutInt("session-page", (int)page);
        if (page == Page.Terminal) outState.PutString("session-id", activeTerminal?.Id);
        if (page == Page.Desktop) outState.PutString("session-id", activeDesktop?.Id);
    }

    private sealed class SystemInsets : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var safe = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
                view.SetPadding(safe.Left, safe.Top, safe.Right, safe.Bottom);
            }
            return insets;
        }
    }

    protected override void OnDestroy()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && backCallback != null)
            OnBackInvokedDispatcher?.UnregisterOnBackInvokedCallback(backCallback);
        updateLifetime.Cancel();
        activityLifetime.Cancel();
        activityLifetime.Dispose();
        documentRequest?.TrySetResult(null);
        if (sessionActivity == this)
        {
            sessionActivity = null;
            foreach (var terminal in terminals) terminal.Detach();
            foreach (var desktop in desktops) desktop.Detach();
            activeFiles?.Detach();
        }
        base.OnDestroy();
    }

    private sealed class BackCallback(Action back) : Java.Lang.Object, IOnBackInvokedCallback
    {
        public void OnBackInvoked() => back();
    }

    public override void OnBackPressed() => HandleBack();

    private void HandleBack()
    {
        if (archiveBusy) return;
        if (page == Page.Files)
            CloseFiles();
        else if (page == Page.Updates) ShowSettings();
        else if (page is Page.Terminal or Page.Desktop) ShowSessions();
        else if (page != Page.Servers) ShowServers();
        else MoveTaskToBack(false);
    }

    internal int Dp(float value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);
    private LinearLayout Column() => new(this) { Orientation = Orientation.Vertical };
    private LinearLayout Row()
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        return row;
    }
    private LinearLayout.LayoutParams Match(float weight = 0) => new(-1, weight > 0 ? 0 : -2, weight);
    private LinearLayout.LayoutParams Share() => new(0, -2, 1);
    private GradientDrawable Shape(Color fill, float radius = 12, bool border = false)
    {
        var shape = new GradientDrawable();
        shape.SetColor(fill);
        shape.SetCornerRadius(Dp(radius));
        if (border) shape.SetStroke(Dp(1), Line);
        return shape;
    }

    private TextView Label(string text, float size = 14, bool muted = false, bool bold = false)
    {
        var label = new TextView(this) { Text = text, TextSize = size };
        label.SetTextColor(muted ? Muted : Ink);
        if (bold) label.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        return label;
    }

    private Button ActionButton(string text, Action action, bool primary = false, bool selected = false,
        int icon = 0, bool quiet = false, bool alignStart = false)
    {
        var button = new Button(this) { Text = text, TextSize = 14, Gravity = GravityFlags.Center, StateListAnimator = null, Elevation = 0 };
        button.SetAllCaps(false);
        button.SetMinHeight(Dp(48));
        button.SetMinWidth(0);
        button.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
        button.Background = ActionSurface(primary ? Accent : selected ? Selected : quiet ? Color.Transparent : Surface,
            12, !primary && !selected && !quiet);
        var foreground = primary ? AccentInk : selected ? SelectedInk : Ink;
        button.SetTextColor(foreground);
        button.Selected = selected;
        if (alignStart || primary && icon != 0) button.Gravity = GravityFlags.Start | GravityFlags.CenterVertical;
        if (icon != 0)
        {
            button.SetCompoundDrawablesRelative(IconDrawable(icon, foreground, 20), null, null, null);
            button.CompoundDrawablePadding = Dp(8);
        }
        button.Click += (_, _) => action();
        return button;
    }

    private EditText Input(string hint, string text = "", InputTypes type = InputTypes.ClassText, bool multiline = false)
    {
        var input = new EditText(this) { Hint = hint, Text = text, TextSize = 16, InputType = type };
        input.SetSingleLine(!multiline);
        input.InputType = type;
        input.SetMinHeight(Dp(48));
        input.SetTextColor(Ink);
        input.SetHintTextColor(Muted);
        input.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        var field = new StateListDrawable();
        var focused = Shape(Surface, 12);
        focused.SetStroke(Dp(2), Accent);
        field.AddState([global::Android.Resource.Attribute.StateFocused], focused);
        field.AddState([], Shape(Surface, 12, true));
        input.Background = field;
        return input;
    }

    private void Space(LinearLayout layout, int dp)
    {
        int size = Dp(dp);
        layout.AddView(new View(this), layout.Orientation == Orientation.Vertical
            ? new LinearLayout.LayoutParams(1, size) : new LinearLayout.LayoutParams(size, 1));
    }

    private ScrollView Scroller(LinearLayout content)
    {
        var scroll = new ScrollView(this) { FillViewport = true };
        scroll.SetClipToPadding(false);
        scroll.AddView(content);
        return scroll;
    }

    private void HideKeyboard()
    {
        if (CurrentFocus is { } focus)
            ((InputMethodManager)GetSystemService(InputMethodService))?.HideSoftInputFromWindow(focus.WindowToken, HideSoftInputFlags.None);
    }

    private void Begin(Page target, string title, string subtitle = null, bool tabs = true, Action back = null)
    {
        HideKeyboard();
        page = target;
        updateIndicator = null;
        updateStatusView = null;
        updateAction = null;
        root.RemoveAllViews();
        root.SetBackgroundColor(Background);
        ApplySystemBars();
        root.FocusableInTouchMode = true;
        root.RequestFocus();

        var top = Row();
        top.SetPadding(Dp(Gutter), Dp(tabs ? 14 : 6), Dp(Gutter), Dp(12));
        if (back != null)
        {
            var button = IconButton(Symbol.Back, "Назад", back);
            top.AddView(button, new LinearLayout.LayoutParams(Dp(48), -2));
            Space(top, 12);
        }
        var heading = Column();
        var headingText = Label(title, back == null ? 30 : 21, bold: true);
        if (OperatingSystem.IsAndroidVersionAtLeast(28)) headingText.AccessibilityHeading = true;
        headingText.SetMaxLines(2);
        headingText.Ellipsize = TextUtils.TruncateAt.End;
        heading.AddView(headingText);
        if (!string.IsNullOrEmpty(subtitle)) heading.AddView(Label(subtitle, 13, muted: true));
        top.AddView(heading, Share());
        if (target == Page.Servers)
        {
            updateIndicator = IconButton(Symbol.Download, "Доступно обновление", ShowUpdates, highlighted: true);
            top.AddView(updateIndicator, new LinearLayout.LayoutParams(Dp(48), -2));
            RefreshUpdateViews();
            top.AddView(MenuButton("Действия", () =>
            [
                (Symbol.Download, "Импорт резервной копии", () => _ = ImportBackup()),
                (Symbol.Upload, "Экспорт резервной копии", () => _ = ExportBackup())
            ]), new LinearLayout.LayoutParams(Dp(48), -2));
        }
        root.AddView(top, Match());

        body = Column();
        root.AddView(body, Match(1));
        if (!tabs) return;
        var navigation = Row();
        navigation.SetBackgroundColor(Surface);
        navigation.SetPadding(Dp(Gutter), Dp(4), Dp(Gutter), Dp(4));
        Divider(root);
        navigation.AddView(NavigationItem(Symbol.Servers, "Серверы", target == Page.Servers, ShowServers), NavigationCell());
        navigation.AddView(NavigationItem(Symbol.Terminal, "Сеансы", target == Page.Sessions, ShowSessions), NavigationCell());
        navigation.AddView(NavigationItem(Symbol.Settings, "Настройки", target is Page.Settings or Page.Updates, ShowSettings), NavigationCell());
        root.AddView(navigation, Match());
    }

    private void ApplySystemBars()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30)) return;
        var bars = Window!.InsetsController;
        const int lightStatusBars = 1 << 3, lightNavigationBars = 1 << 4;
        const int light = lightStatusBars | lightNavigationBars;
        bars?.SetSystemBarsAppearance(dark ? 0 : light, light);
    }

    private void Message(string title, string message)
    {
        if (IsFinishing || IsDestroyed) return;
        DialogBuilder().SetTitle(title)!.SetMessage(message)!.SetPositiveButton("Закрыть", (_, _) => { })!.Show();
    }

    private Task<bool> Confirm(string title, string message, string positive)
    {
        if (IsFinishing || IsDestroyed) return Task.FromResult(false);
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = DialogBuilder().SetTitle(title)!.SetMessage(message)!
            .SetPositiveButton(positive, (_, _) => result.TrySetResult(true))!
            .SetNegativeButton("Отмена", (_, _) => result.TrySetResult(false))!.Create()!;
        dialog.DismissEvent += (_, _) => result.TrySetResult(false);
        dialog.Show();
        return result.Task;
    }

    private Task<string> Prompt(string title, string label, bool secret = true, bool newPassword = false, string initial = "")
    {
        if (IsFinishing || IsDestroyed) return Task.FromResult<string>(null);
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var form = Column();
        form.SetPadding(Dp(20), Dp(12), Dp(20), 0);
        var text = Input(label, initial, InputTypes.ClassText | (secret ? InputTypes.TextVariationPassword : InputTypes.TextFlagNoSuggestions));
        form.AddView(text, Match());
        var repeat = newPassword ? Input("Повторите пароль", type: InputTypes.ClassText | InputTypes.TextVariationPassword) : null;
        if (repeat != null)
        {
            Space(form, 10);
            form.AddView(repeat, Match());
        }
        var dialog = DialogBuilder().SetTitle(title)!.SetView(form)!
            .SetPositiveButton("Продолжить", (_, _) => { })!.SetNegativeButton("Отмена", (_, _) => { })!.Create()!;
        dialog.DismissEvent += (_, _) => result.TrySetResult(null);
        dialog.Show();
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
        {
            string value = text.Text ?? "";
            if (newPassword && value.Length == 0) { text.Error = "Введите пароль"; return; }
            if (repeat != null && repeat.Text != value) { repeat.Error = "Пароли не совпадают"; return; }
            result.TrySetResult(value);
            dialog.Dismiss();
        };
        return result.Task;
    }

    private static Task<T> OnSessionUi<T>(Func<Task<T>> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        sessionHandler.Post(async () =>
        {
            try { result.TrySetResult(await action()); }
            catch (Exception error) { result.TrySetException(error); }
        });
        return result.Task;
    }

    private Task<Uri> PickDocument(bool save, string suggested = null, string mime = "application/octet-stream")
    {
        if (documentRequest != null) return Task.FromResult<Uri>(null);
        using var intent = new Intent(save ? Intent.ActionCreateDocument : Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType(mime);
        if (suggested != null) intent.PutExtra(Intent.ExtraTitle, suggested);
        var request = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        documentRequest = request;
        try { StartActivityForResult(intent, DocumentRequest); }
        catch (Exception error) { documentRequest = null; request.TrySetException(error); }
        return request.Task;
    }

    /// <summary>Android 13 hides the notification of active sessions until the user allows it. Asked once, with the first session.</summary>
    internal static void AskForNotifications()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33) || sessionActivity is not { IsFinishing: false } activity ||
            activity.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) == Permission.Granted) return;
        var prefs = activity.GetPreferences(FileCreationMode.Private)!;
        if (prefs.GetBoolean("notifications-asked", false)) return;
        prefs.Edit()!.PutBoolean("notifications-asked", true)!.Apply();
        activity.RequestPermissions([global::Android.Manifest.Permission.PostNotifications], NotificationRequest);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == NotificationRequest && grantResults.Contains(Permission.Granted)) SessionService.Refresh();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == UpdatePermissionRequest) { OnUpdatePermissionReturn(); return; }
        if (requestCode != DocumentRequest) return;
        var pending = documentRequest;
        documentRequest = null;
        pending?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
    }
}

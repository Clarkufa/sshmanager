using Android.App;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using AccessibilityNodeInfo = Android.Views.Accessibility.AccessibilityNodeInfo;
using RemoteManager.Catalog;
using Drawables = global::RemoteManager.Android.Resource.Drawable;

namespace RemoteManager.Mobile;

internal static class Symbol
{
    internal static readonly int Servers = Drawables.ic_servers;
    internal static readonly int Terminal = Drawables.ic_terminal;
    internal static readonly int Monitor = Drawables.ic_monitor;
    internal static readonly int Eye = Drawables.ic_eye;
    internal static readonly int Settings = Drawables.ic_settings;
    internal static readonly int More = Drawables.ic_more;
    internal static readonly int Back = Drawables.ic_back;
    internal static readonly int Chevron = Drawables.ic_chevron;
    internal static readonly int Search = Drawables.ic_search;
    internal static readonly int Add = Drawables.ic_add;
    internal static readonly int Minus = Drawables.ic_minus;
    internal static readonly int Upload = Drawables.ic_upload;
    internal static readonly int Download = Drawables.ic_download;
    internal static readonly int Folder = Drawables.ic_folder;
    internal static readonly int File = Drawables.ic_file;
    internal static readonly int Edit = Drawables.ic_edit;
    internal static readonly int Trash = Drawables.ic_trash;
    internal static readonly int Star = Drawables.ic_star;
    internal static readonly int Play = Drawables.ic_play;
    internal static readonly int Stop = Drawables.ic_stop;
    internal static readonly int Refresh = Drawables.ic_refresh;
    internal static readonly int Key = Drawables.ic_key;
    internal static readonly int Lock = Drawables.ic_lock;
    internal static readonly int Theme = Drawables.ic_theme;
    internal static readonly int Keyboard = Drawables.ic_keyboard;
    internal static readonly int Clipboard = Drawables.ic_clipboard;
    internal static readonly int Copy = Drawables.ic_copy;
    internal static readonly int Check = Drawables.ic_check;
    internal static readonly int Up = Drawables.ic_up;
    internal static readonly int Down = Drawables.ic_down;
    internal static readonly int Left = Drawables.ic_left;
    internal static readonly int Right = Drawables.ic_right;
    internal static readonly int Jump = Drawables.ic_jump;
    internal static readonly int Layers = Drawables.ic_layers;
    internal static readonly int Mouse = Drawables.ic_mouse;
    internal static readonly int Close = Drawables.ic_close;
    internal static readonly int Enter = Drawables.ic_enter;
}

public sealed partial class MainActivity
{
    private int Gutter => Resources!.Configuration!.ScreenWidthDp >= 600 ? 32 : 16;

    private AlertDialog.Builder DialogBuilder() => new(this, dark
        ? global::Android.Resource.Style.ThemeMaterialDialogAlert
        : global::Android.Resource.Style.ThemeMaterialLightDialogAlert);

    private Drawable IconDrawable(int icon, Color color, int size)
    {
        var drawable = GetDrawable(icon)!.Mutate()!;
        drawable.SetTint(color);
        drawable.SetBounds(0, 0, Dp(size), Dp(size));
        return drawable;
    }

    private RippleDrawable ActionSurface(Color background, float radius, bool border = false)
    {
        var states = new StateListDrawable();
        var focused = Shape(background, radius);
        focused.SetStroke(Dp(2), Accent);
        states.AddState([global::Android.Resource.Attribute.StateFocused], focused);
        states.AddState([], Shape(background, radius, border));
        return new RippleDrawable(ColorStateList.ValueOf(Color.ParseColor(dark ? "#42A1C2FF" : "#254578CA")),
            states, Shape(Color.White, radius));
    }

    private ImageButton IconButton(int icon, string label, Action action, bool highlighted = false)
    {
        var button = new ImageButton(this)
        {
            ContentDescription = label, StateListAnimator = null, Elevation = 0,
            Background = ActionSurface(highlighted ? Selected : Color.Transparent, 14),
        };
        button.SetMinimumHeight(Dp(48));
        button.SetMinimumWidth(Dp(48));
        button.SetImageDrawable(IconDrawable(icon, highlighted ? SelectedInk : Ink, 22));
        button.SetScaleType(ImageView.ScaleType.Center);
        button.SetPadding(0, 0, 0, 0);
        button.Click += (_, _) => action();
        return button;
    }

    private ImageView SymbolView(int icon, Color color)
    {
        var view = new ImageView(this) { ImportantForAccessibility = ImportantForAccessibility.No };
        view.SetImageDrawable(IconDrawable(icon, color, 22));
        view.SetScaleType(ImageView.ScaleType.Center);
        return view;
    }

    private void Divider(LinearLayout layout)
    {
        var divider = new View(this);
        divider.SetBackgroundColor(Line);
        divider.ImportantForAccessibility = ImportantForAccessibility.No;
        layout.AddView(divider, new LinearLayout.LayoutParams(-1, Dp(1)));
    }

    private static LinearLayout.LayoutParams NavigationCell() => new(0, -1, 1);

    private View NavigationItem(int icon, string caption, bool selected, Action action)
    {
        var item = Column();
        item.SetGravity(GravityFlags.Center);
        item.SetMinimumHeight(Dp(60));
        item.SetPadding(Dp(2), Dp(4), Dp(2), Dp(4));
        item.Background = ActionSurface(Color.Transparent, 14);
        item.Focusable = true;
        item.Selected = selected;
        item.ContentDescription = caption;
        item.SetAccessibilityDelegate(new NavigationAccessibility());
        var tile = SymbolView(icon, selected ? SelectedInk : Muted);
        if (selected) tile.Background = Shape(Selected, 20);
        item.AddView(tile, new LinearLayout.LayoutParams(Dp(58), Dp(30)));
        Space(item, 2);
        var label = Label(caption, 12, muted: !selected, bold: selected);
        label.Gravity = GravityFlags.Center;
        label.ImportantForAccessibility = ImportantForAccessibility.No;
        item.AddView(label, Match());
        item.Click += (_, _) => action();
        return item;
    }

    private sealed class NavigationAccessibility : View.AccessibilityDelegate
    {
        public override void OnInitializeAccessibilityNodeInfo(View host, AccessibilityNodeInfo info)
        {
            base.OnInitializeAccessibilityNodeInfo(host, info);
            info.ClassName = "android.widget.Button";
        }
    }

    private static int ProtocolSymbol(ServerKind kind) => kind switch
    {
        ServerKind.Rdp => Symbol.Monitor,
        ServerKind.Vnc => Symbol.Eye,
        _ => Symbol.Terminal
    };

    private (Color Background, Color Ink) ProtocolColors(ServerKind kind) => kind switch
    {
        ServerKind.Rdp => (Color.ParseColor(dark ? "#372C52" : "#EEE7FA"), Color.ParseColor(dark ? "#E3CDFF" : "#573794")),
        ServerKind.Vnc => (Color.ParseColor(dark ? "#1D3D3C" : "#DDF2F0"), Color.ParseColor(dark ? "#ADE7E0" : "#155F5A")),
        _ => (Selected, SelectedInk)
    };

    private View ProtocolTile(ServerKind kind, string caption)
    {
        var (background, ink) = ProtocolColors(kind);
        var tile = Column();
        tile.SetGravity(GravityFlags.Center);
        tile.Background = Shape(background, 13);
        tile.AddView(SymbolView(ProtocolSymbol(kind), ink), new LinearLayout.LayoutParams(Dp(23), Dp(23)));
        var label = Label(caption, 12, bold: true);
        label.SetTextColor(ink);
        label.Gravity = GravityFlags.Center;
        label.SetIncludeFontPadding(false);
        tile.AddView(label, Match());
        return tile;
    }

    private void AddSettingsGroup(LinearLayout page, string title, params (int Icon, string Title, Action Action)[] items)
    {
        page.AddView(Label(title, 14, muted: true, bold: true), Match());
        Space(page, 8);
        var group = Column();
        group.SetPadding(Dp(4), Dp(4), Dp(4), Dp(4));
        group.Background = Shape(Surface, 16, true);
        foreach (var (icon, label, action) in items)
            group.AddView(ActionButton(label, action, icon: icon, quiet: true, alignStart: true), Match());
        page.AddView(group, Match());
        Space(page, 20);
    }

    private ImageButton MenuButton(string label, Func<(int Icon, string Title, Action Action)[]> content)
    {
        ImageButton button = null;
        button = IconButton(Symbol.More, label, () => ShowMenu(button, content()));
        return button;
    }

    private void ShowMenu(View anchor, params (int Icon, string Title, Action Action)[] items)
    {
        var content = Column();
        content.SetPadding(Dp(4), Dp(6), Dp(4), Dp(6));
        var scroll = new ScrollView(this);
        scroll.AddView(content);
        int width = Math.Min(Dp(292), Resources!.DisplayMetrics!.WidthPixels - Dp(32));
        var popup = new PopupWindow(scroll, width, ViewGroup.LayoutParams.WrapContent, focusable: true)
        {
            OutsideTouchable = true, Elevation = Dp(9),
            InputMethodMode = InputMethod.NotNeeded
        };
        popup.SetBackgroundDrawable(Shape(Surface, 16, true));
        foreach (var (icon, title, action) in items)
        {
            var row = ActionButton(title, () => { popup.Dismiss(); action(); }, icon: icon, quiet: true, alignStart: true);
            if (icon == Symbol.Trash) row.SetTextColor(Danger);
            content.AddView(row, Match());
        }

        content.Measure(View.MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly),
            View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));
        using var frame = new Rect();
        anchor.GetWindowVisibleDisplayFrame(frame);
        var location = new int[2];
        anchor.GetLocationOnScreen(location);
        int gap = Dp(4);
        int above = location[1] - frame.Top - gap;
        int below = frame.Bottom - location[1] - anchor.Height - gap;
        bool openAbove = content.MeasuredHeight > below && above > below;
        popup.Height = Math.Clamp(openAbove ? above : below, 1, content.MeasuredHeight);
        int offset = openAbove ? -anchor.Height - gap - popup.Height : gap;
        popup.ShowAsDropDown(anchor, 0, offset, GravityFlags.End);
    }
}

using System.Text;
using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Views.InputMethods;
using RemoteManager.Terminal;
using VtNetCore.VirtualTerminal.Model;

namespace RemoteManager.Mobile;

internal sealed class TerminalSurface : View
{
    private static readonly Color CanvasBackground = Color.ParseColor("#0F141C");
    private static readonly Color CanvasForeground = Color.ParseColor("#D8DEE8");
    private static readonly Color Cursor = Color.ParseColor("#93B4FF");
    private readonly Paint paint = new(PaintFlags.AntiAlias);
    private readonly Typeface mono = Typeface.Monospace;
    private readonly float inset;
    private TerminalScreen screen;
    private float cellWidth, lineHeight, baseline, startY, lastY, wheel;
    private bool dragging;

    internal event Action<byte[]> Send;
    internal event Action<int, int> GridChanged;
    internal event Action ModifiersChanged;
    internal bool Ctrl { get; set; }
    internal bool Alt { get; set; }

    internal TerminalSurface(Context context, int fontSize) : base(context)
    {
        Focusable = true;
        FocusableInTouchMode = true;
        ImportantForAccessibility = ImportantForAccessibility.Yes;
        ContentDescription = "Терминал";
        inset = 8 * Resources!.DisplayMetrics!.Density;
        SetFontSize(fontSize);
        Reset();
    }

    internal (int Columns, int Rows) Grid => Width <= inset * 2 || Height <= inset * 2
        ? (80, 24) : (Math.Clamp((int)((Width - inset * 2) / cellWidth), 2, 400),
                      Math.Clamp((int)((Height - inset * 2) / lineHeight), 2, 200));

    internal void Reset()
    {
        var (columns, rows) = Grid;
        screen = new TerminalScreen(columns, rows, bytes => Send?.Invoke(bytes));
        Invalidate();
    }

    internal void SetFontSize(int size)
    {
        paint.SetTypeface(mono);
        paint.TextSize = TypedValue.ApplyDimension(ComplexUnitType.Sp, size, Resources!.DisplayMetrics!);
        cellWidth = Math.Max(1f, paint.MeasureText("M"));
        using var font = paint.GetFontMetrics()!;
        baseline = -font.Ascent;
        lineHeight = (float)Math.Ceiling(font.Descent - font.Ascent + 1);
        Fit();
    }

    protected override void OnSizeChanged(int width, int height, int oldWidth, int oldHeight)
    {
        base.OnSizeChanged(width, height, oldWidth, oldHeight);
        Fit();
    }

    private void Fit()
    {
        if (screen == null) return;
        var (columns, rows) = Grid;
        if (screen.Engine.VisibleColumns == columns && screen.Engine.VisibleRows == rows) return;
        screen.Engine.ResizeView(columns, rows);
        GridChanged?.Invoke(columns, rows);
        Invalidate();
    }

    internal void Feed(byte[] bytes)
    {
        screen.Feed(bytes);
        Invalidate();
    }

    internal string VisibleText() => screen.VisibleText();

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        canvas.DrawColor(CanvasBackground);
        var engine = screen.Engine;
        int first = Math.Max(0, engine.ViewPort.TopRow - screen.HistoryOffset);
        for (int row = 0; row < engine.VisibleRows; row++)
        {
            var line = engine.ViewPort.GetLine(first + row);
            if (line == null) continue;
            float y = inset + row * lineHeight;
            for (int start = 0; start < Math.Min(engine.VisibleColumns, line.Count);)
            {
                TerminalAttribute attribute = line[start].Attributes;
                int end = start + 1;
                while (end < Math.Min(engine.VisibleColumns, line.Count) && line[end].Attributes.Equals(attribute)) end++;
                bool inverse = engine.CursorState.ReverseVideoMode ^ attribute.Reverse;
                var fg = ColorFor(inverse ? attribute.BackgroundWebColor : attribute.WebColor, true);
                var bg = ColorFor(inverse ? attribute.WebColor : attribute.BackgroundWebColor, false);
                float left = inset + start * cellWidth, right = inset + end * cellWidth;
                if (bg != CanvasBackground)
                {
                    paint.Color = bg;
                    canvas.DrawRect(left, y, right, y + lineHeight, paint);
                }
                if (!attribute.Hidden)
                {
                    var text = new StringBuilder(end - start);
                    for (int cell = start; cell < end; cell++)
                    {
                        text.Append(line[cell].Char == '\0' ? ' ' : line[cell].Char);
                        text.Append(line[cell].CombiningCharacters);
                    }
                    paint.Color = fg;
                    paint.FakeBoldText = attribute.Bright;
                    paint.UnderlineText = attribute.Underscore;
                    canvas.DrawText(text.ToString(), left, y + baseline, paint);
                    paint.FakeBoldText = false;
                    paint.UnderlineText = false;
                }
                start = end;
            }
        }
        var cursor = engine.ViewPort.CursorPosition;
        if (screen.HistoryOffset == 0 && engine.CursorState.ShowCursor &&
            cursor.Row >= 0 && cursor.Row < engine.VisibleRows && cursor.Column >= 0 && cursor.Column < engine.VisibleColumns)
        {
            paint.Color = Cursor;
            float x = inset + cursor.Column * cellWidth, y = inset + (cursor.Row + 1) * lineHeight;
            canvas.DrawRect(x, y - 2, x + cellWidth, y, paint);
        }
    }

    private static Color ColorFor(string value, bool foreground)
    {
        if (value is not { Length: 7 }) return foreground ? CanvasForeground : CanvasBackground;
        if (!foreground && value == "#000000") return CanvasBackground;
        if (foreground && (value == "#FFFFFF" || value == "#C0C0C0")) return CanvasForeground;
        return Color.ParseColor(value);
    }

    internal void ShowKeyboard()
    {
        RequestFocus();
        ((InputMethodManager)Context!.GetSystemService(Context.InputMethodService))
            ?.ShowSoftInput(this, ShowFlags.Implicit);
    }

    public override bool OnTouchEvent(MotionEvent motion)
    {
        float y = motion.GetY();
        switch (motion.ActionMasked)
        {
            case MotionEventActions.Down: startY = lastY = y; dragging = false; wheel = 0; return true;
            case MotionEventActions.Move:
                if (Math.Abs(y - startY) > ViewConfiguration.Get(Context!)!.ScaledTouchSlop) dragging = true;
                if (dragging)
                {
                    wheel += (y - lastY) / lineHeight;
                    int lines = (int)wheel;
                    if (lines != 0)
                    {
                        wheel -= lines;
                        screen.HistoryOffset = Math.Clamp(screen.HistoryOffset + lines, 0, screen.Engine.ViewPort.TopRow);
                        Invalidate();
                    }
                }
                lastY = y;
                return true;
            case MotionEventActions.Up:
                if (!dragging) PerformClick();
                return true;
            case MotionEventActions.Cancel: return true;
            default: return base.OnTouchEvent(motion);
        }
    }

    public override bool PerformClick()
    {
        base.PerformClick();
        ShowKeyboard();
        return true;
    }

    public override bool OnCheckIsTextEditor() => true;

    public override IInputConnection OnCreateInputConnection(EditorInfo editor)
    {
        editor.InputType = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions | InputTypes.TextVariationVisiblePassword;
        editor.ImeOptions = ImeFlags.NoExtractUi | ImeFlags.NoPersonalizedLearning;
        return new TerminalInput(this);
    }

    private sealed class TerminalInput(TerminalSurface view) : BaseInputConnection(view, false)
    {
        private string composition = "";

        public override bool CommitText(Java.Lang.ICharSequence text, int newCursorPosition)
        {
            composition = "";
            view.Type(text?.ToString() ?? "");
            return true;
        }

        public override bool SetComposingText(Java.Lang.ICharSequence text, int newCursorPosition)
        {
            composition = text?.ToString() ?? "";
            return true;
        }

        public override bool FinishComposingText()
        {
            string text = composition;
            composition = "";
            view.Type(text);
            return true;
        }

        public override bool DeleteSurroundingText(int beforeLength, int afterLength)
        {
            if (composition.Length > 0) return true;
            if (beforeLength > 0) view.Type(new string('\x7f', Math.Min(beforeLength, 1024)));
            for (int i = 0; i < Math.Min(afterLength, 1024); i++) view.Special("Delete");
            return true;
        }

        public override bool DeleteSurroundingTextInCodePoints(int beforeLength, int afterLength) =>
            DeleteSurroundingText(beforeLength, afterLength);

        public override bool PerformEditorAction(ImeAction action)
        {
            view.Type("\r");
            return true;
        }
    }

    public override bool OnKeyDown(Keycode code, KeyEvent input)
    {
        string named = code switch
        {
            Keycode.DpadLeft => "Left", Keycode.DpadRight => "Right",
            Keycode.DpadUp => "Up", Keycode.DpadDown => "Down", Keycode.MoveHome => "Home", Keycode.MoveEnd => "End",
            Keycode.PageUp => "PageUp", Keycode.PageDown => "PageDown", Keycode.Insert => "Insert", Keycode.ForwardDel => "Delete",
            >= Keycode.F1 and <= Keycode.F12 => "F" + (code - Keycode.F1 + 1),
            _ => null
        };
        if (named != null) { Special(named, input.IsCtrlPressed, input.IsShiftPressed); return true; }
        string text = code switch
        {
            Keycode.Enter or Keycode.NumpadEnter => "\r",
            Keycode.Del => "\x7f",
            Keycode.Tab => "\t",
            Keycode.Escape => "\x1b",
            _ => null
        };
        if (text == null && input.IsCtrlPressed && code is >= Keycode.A and <= Keycode.Z)
            text = ((char)('a' + (code - Keycode.A))).ToString();
        if (text == null && Rune.TryCreate(input.UnicodeChar, out var rune) && !Rune.IsControl(rune))
            text = rune.ToString();
        if (text == null) return base.OnKeyDown(code, input);
        Type(text, input.IsCtrlPressed, input.IsAltPressed);
        return true;
    }

    internal void Special(string key, bool ctrl = false, bool shift = false)
    {
        var bytes = screen.Engine.GetKeySequence(key, Ctrl || ctrl, shift);
        if (bytes != null) Emit(bytes, Alt);
    }

    internal void Type(string text, bool ctrl = false, bool alt = false)
    {
        if (text.Length == 0) return;
        text = text.Replace("\r\n", "\r").Replace("\n", "\r");
        if ((Ctrl || ctrl) && text.Length == 1)
        {
            char value = char.ToUpperInvariant(text[0]);
            if (value is >= '@' and <= '_') text = ((char)(value & 31)).ToString();
            else if (value == ' ') text = "\0";
            else if (value == '?') text = "\x7f";
        }
        Emit(Encoding.UTF8.GetBytes(text), Alt || alt);
    }

    internal void Paste(string text)
    {
        if (screen.Engine.BracketedPasteMode)
            Emit(Encoding.UTF8.GetBytes("\x1b[200~" + text + "\x1b[201~"), false);
        else Emit(Encoding.UTF8.GetBytes(text), false);
    }

    private void Emit(byte[] bytes, bool escape)
    {
        if (escape) bytes = [27, .. bytes];
        Ctrl = false;
        Alt = false;
        ModifiersChanged?.Invoke();
        screen.HistoryOffset = 0;
        Invalidate();
        Send?.Invoke(bytes);
    }
}

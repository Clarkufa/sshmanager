using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteManager.Pty;
using VtNetCore.VirtualTerminal;
using VtNetCore.VirtualTerminal.Model;

namespace RemoteManager.Terminal;

/// <summary>
/// The terminal drawn by Avalonia (Skia): VtNetCore screen, pty output pumped as soon as it arrives, smooth wheel
/// scrolling, text input with Cyrillic and composition, selection and the clipboard. Logic follows
/// src/NativeTerminal.cs of 1.x; colours are docs/ui-spec.md §2.0.1 «terminal».
/// </summary>
public sealed class TerminalView : Control, RemoteManager.Ui.ISessionView
{
    private static readonly Color Background = Color.Parse("#0F141C");
    private static readonly Color Foreground = Color.Parse("#D8DEE8");
    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Background);
    private static readonly IBrush SelectionBrush = new SolidColorBrush(Color.Parse("#2B4F62"));
    private static readonly IPen CursorPen = new Pen(new SolidColorBrush(Color.Parse("#93B4FF")), 2);
    private static readonly IPen CursorPenIdle = new Pen(new SolidColorBrush(Color.Parse("#93B4FF")), 1);
    private const double Inset = 10;
    public const string DefaultFonts = "JetBrains Mono, Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace";

    /// <summary>«Настройки → Терминал» for new terminals: a font name (empty: the default list) and points.</summary>
    public static string Font = "";
    public static double Points = SshManager.Preferences.DefaultTerminalSize;

    private Typeface normal, bold;
    private readonly Dictionary<string, IBrush> brushes = new();
    private double fontSize, cellWidth, lineHeight;
    private TerminalScreen screen;
    private IPty pty;
    private TextRange selection;
    private bool selecting;
    private double wheel;
    private int pumpQueued;
    private readonly DispatcherTimer fallback;

    // Echo latency: key sent → its output drawn (shown by the prototype window).
    private long keySentAt, outputSeenAt;
    public double LastEchoMilliseconds { get; private set; }
    public string Title { get; private set; } = "";
    public bool IsRunning => pty != null && !pty.TryGetExitCode(out _);
    public event Action Exited;
    /// <summary>Enter pressed after the program ended (the panel reconnects).</summary>
    public event Action EnterAfterExit;
    /// <summary>The exit code once the program ended; null while it runs.</summary>
    public int? ExitCode => pty != null && pty.TryGetExitCode(out int code) ? code : null;
    public DateTime StartedAt { get; private set; }
    private bool exitReported;

    public TerminalView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        ApplyFont(Font, Points);
        fallback = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => Pump());
    }

    /// <summary>The running program's process id (0 before Start).</summary>
    public int ProcessId => pty?.ProcessId ?? 0;

    public void Start(string executable, IReadOnlyList<string> arguments, string title, IReadOnlyDictionary<string, string> environment = null)
    {
        Title = title;
        var size = GridSize();
        pty?.Dispose();
        pty = PtyFactory.Start(executable, arguments, size.Width, size.Height, environment);
        exitReported = false;
        StartedAt = DateTime.UtcNow;
        screen = new TerminalScreen(size.Width, size.Height, bytes => pty?.Send(bytes));
        pty.OutputAvailable += RequestPump;
        fallback.Start();
        InvalidateVisual();
    }

    public void Stop() { pty?.Dispose(); fallback.Stop(); }

    private void MeasureCell()
    {
        var probe = new FormattedText("MMMMMMMMMMMMMMMM", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, normal, fontSize, Brushes.White);
        cellWidth = probe.WidthIncludingTrailingWhitespace / 16;
        lineHeight = Math.Ceiling(probe.Height) + 1;
    }

    private PixelSize GridSize()
    {
        var bounds = Bounds.Size;
        if (bounds.Width < 40 || bounds.Height < 40) return new PixelSize(80, 24);
        return new PixelSize(Math.Max(2, (int)((bounds.Width - Inset * 2) / cellWidth)), Math.Max(2, (int)((bounds.Height - Inset * 2) / lineHeight)));
    }

    /// <summary>Font and size from the settings (points as in 1.x: 11 pt is about 14.7 screen points); the grid follows.</summary>
    public void ApplyFont(string font, double points)
    {
        var family = new FontFamily(string.IsNullOrWhiteSpace(font) ? DefaultFonts : font.Trim() + ", " + DefaultFonts);
        normal = new Typeface(family);
        bold = new Typeface(family, FontStyle.Normal, FontWeight.Bold);
        fontSize = Math.Clamp(points, 6, 48) * 96 / 72;
        MeasureCell();
        FitGrid();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        FitGrid();
    }

    private void FitGrid()
    {
        if (screen == null) { InvalidateVisual(); return; }
        var size = GridSize();
        if (size.Width == screen.Engine.VisibleColumns && size.Height == screen.Engine.VisibleRows) return;
        screen.Engine.ResizeView(size.Width, size.Height);
        pty?.Resize(size.Width, size.Height);
        InvalidateVisual();
    }

    // --- output --------------------------------------------------------------------------------------------

    /// <summary>From the reader thread: one pump on the UI thread now; chunks arriving meanwhile share it.</summary>
    private void RequestPump()
    {
        if (Interlocked.Exchange(ref pumpQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() => { pumpQueued = 0; Pump(); }, DispatcherPriority.Input);
    }

    private void Pump()
    {
        if (pty == null || screen == null) return;
        bool changed = false;
        for (int i = 0; i < 32 && pty.TryRead(out var bytes); i++)
        {
            screen.Feed(bytes);
            changed = true;
        }
        if (changed)
        {
            if (keySentAt != 0 && outputSeenAt == 0) outputSeenAt = Stopwatch.GetTimestamp();
            InvalidateVisual();
        }
        if (!exitReported && pty.TryGetExitCode(out _))
        {
            exitReported = true;
            fallback.Stop();
            InvalidateVisual();
            Exited?.Invoke();
        }
    }

    // --- drawing -------------------------------------------------------------------------------------------

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(BackgroundBrush, new Rect(Bounds.Size));
        if (screen == null) return;
        var engine = screen.Engine;
        int columns = engine.VisibleColumns, rows = engine.VisibleRows;
        int first = Math.Max(0, engine.ViewPort.TopRow - screen.HistoryOffset);
        for (int row = 0; row < rows; row++)
            DrawLine(context, engine, engine.ViewPort.GetLine(first + row), first + row, row, columns);

        var cursor = engine.ViewPort.CursorPosition;
        if (screen.HistoryOffset == 0 && IsRunning && engine.CursorState.ShowCursor &&
            cursor.Row >= 0 && cursor.Row < rows && cursor.Column >= 0 && cursor.Column < columns)
        {
            double x = Inset + cursor.Column * cellWidth, y = Inset + (cursor.Row + 1) * lineHeight - 2;
            context.DrawLine(IsFocused ? CursorPen : CursorPenIdle, new Point(x, y), new Point(x + cellWidth - 1, y));
        }

        if (outputSeenAt != 0)
        {
            LastEchoMilliseconds = (Stopwatch.GetTimestamp() - keySentAt) * 1000.0 / Stopwatch.Frequency;
            keySentAt = outputSeenAt = 0;
        }
    }

    private void DrawLine(DrawingContext context, VirtualTerminalController engine, TerminalLine line, int logicalRow, int viewRow, int columns)
    {
        double y = Inset + viewRow * lineHeight;
        for (int start = 0; start < columns;)
        {
            var attributes = Attributes(engine, line, start);
            bool selected = HasSelection && selection.Contains(start, logicalRow);
            int end = start + 1;
            while (end < columns && attributes.Equals(Attributes(engine, line, end)) &&
                   selected == (HasSelection && selection.Contains(end, logicalRow))) end++;

            bool inverse = engine.CursorState.ReverseVideoMode ^ attributes.Reverse;
            var foreground = BrushFor(inverse ? attributes.BackgroundWebColor : attributes.WebColor, true);
            var background = selected ? SelectionBrush : BrushFor(inverse ? attributes.WebColor : attributes.BackgroundWebColor, false);
            double x = Inset + start * cellWidth, width = (end - start) * cellWidth;
            if (!ReferenceEquals(background, BackgroundBrush)) context.FillRectangle(background, new Rect(x, y, width, lineHeight));

            if (!attributes.Hidden && line != null && start < line.Count)
            {
                var run = new StringBuilder();
                for (int i = start; i < end && i < line.Count; i++)
                {
                    run.Append(line[i].Char == '\0' ? ' ' : line[i].Char);
                    run.Append(line[i].CombiningCharacters);
                }
                if (run.ToString().Trim().Length > 0)
                {
                    var text = new FormattedText(run.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        attributes.Bright ? bold : normal, fontSize, foreground);
                    context.DrawText(text, new Point(x, y));
                }
                if (attributes.Underscore)
                    context.DrawLine(new Pen(foreground), new Point(x, y + lineHeight - 3), new Point(x + width, y + lineHeight - 3));
            }
            start = end;
        }
    }

    private static TerminalAttribute Attributes(VirtualTerminalController engine, TerminalLine line, int column) =>
        line == null || column >= line.Count ? engine.NullAttribute : line[column].Attributes;

    private IBrush BrushFor(string value, bool foreground)
    {
        if (value == null || value.Length != 7) return foreground ? FromCache("fg", Foreground) : BackgroundBrush;
        if (!foreground && value == "#000000") return BackgroundBrush;
        if (foreground && (value.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase) || value.Equals("#C0C0C0", StringComparison.OrdinalIgnoreCase)))
            return FromCache("fg", Foreground);
        return FromCache(value, Color.Parse(value));
    }

    private IBrush FromCache(string key, Color color)
    {
        if (!brushes.TryGetValue(key, out var brush)) brushes[key] = brush = new SolidColorBrush(color).ToImmutable();
        return brush;
    }

    // --- keyboard ------------------------------------------------------------------------------------------

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (screen == null || e.Handled) return;
        var mods = e.KeyModifiers;
        bool control = mods.HasFlag(KeyModifiers.Control), shift = mods.HasFlag(KeyModifiers.Shift), alt = mods.HasFlag(KeyModifiers.Alt);

        if ((control && shift && e.Key == Key.C) || (control && e.Key == Key.Insert) || (control && !shift && e.Key == Key.C && HasSelection)) { _ = CopySelection(); e.Handled = true; return; }
        if ((control && (e.Key == Key.V)) || (shift && e.Key == Key.Insert)) { _ = Paste(); e.Handled = true; return; }
        if (shift && !control && (e.Key == Key.PageUp || e.Key == Key.PageDown))
        {
            Scroll((e.Key == Key.PageUp ? 1 : -1) * Math.Max(1, screen.Engine.VisibleRows - 1));
            e.Handled = true;
            return;
        }
        if (!IsRunning)
        {
            if (pty != null && e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) { EnterAfterExit?.Invoke(); e.Handled = true; }
            return;
        }

        byte[] sequence = null;
        if (control && !alt && e.Key >= Key.A && e.Key <= Key.Z) sequence = new[] { (byte)(e.Key - Key.A + 1) };
        else
        {
            string name = e.Key switch
            {
                Key.Up => "Up", Key.Down => "Down", Key.Left => "Left", Key.Right => "Right", Key.Home => "Home", Key.End => "End",
                Key.PageUp => "PageUp", Key.PageDown => "PageDown", Key.Insert => "Insert", Key.Delete => "Delete",
                >= Key.F1 and <= Key.F12 => "F" + (e.Key - Key.F1 + 1),
                _ => null
            };
            sequence = e.Key switch
            {
                Key.Enter => new byte[] { 13 },
                Key.Back => new byte[] { 127 },
                Key.Escape => new byte[] { 27 },
                Key.Tab => shift ? Encoding.ASCII.GetBytes("\u001b[Z") : new byte[] { 9 },
                _ => name == null ? null : screen.Engine.GetKeySequence(name, control, shift)
            };
        }
        if (sequence == null) return; // printable text arrives in OnTextInput (Cyrillic, composition)
        Send(sequence);
        e.Handled = true;
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (screen == null || !IsRunning || string.IsNullOrEmpty(e.Text) || e.Handled) return;
        if (e.Text.Any(char.IsControl)) return;
        Send(Encoding.UTF8.GetBytes(e.Text));
        e.Handled = true;
    }

    /// <summary>`--echo-test`: types as if from the keyboard and clears the last measurement.</summary>
    /// <summary>A saved command as if typed: line breaks become Enter, and Enter at the end runs it.</summary>
    public void SendCommand(string command)
    {
        if (!IsRunning) return;
        pty.Send(System.Text.Encoding.UTF8.GetBytes(command.Replace("\r\n", "\r").Replace('\n', '\r') + "\r"));
    }

    /// <summary>The text on screen (tests).</summary>
    public string VisibleText => screen?.VisibleText() ?? "";

    public void TypeForTest(string text)
    {
        LastEchoMilliseconds = 0;
        Send(Encoding.UTF8.GetBytes(text));
    }

    private void Send(byte[] bytes)
    {
        if (screen.HistoryOffset != 0) Scroll(-screen.HistoryOffset);
        selection = null;
        if (keySentAt == 0) keySentAt = Stopwatch.GetTimestamp();
        pty?.Send(bytes);
    }

    // --- pointer: selection, paste, wheel --------------------------------------------------------------------

    private bool HasSelection => selection != null && !selection.Start.Equals(selection.End);

    private TextPosition CellAt(Point point)
    {
        var engine = screen.Engine;
        int top = Math.Max(0, engine.ViewPort.TopRow - screen.HistoryOffset);
        return new TextPosition(Math.Clamp((int)((point.X - Inset) / cellWidth), 0, engine.VisibleColumns - 1),
            top + Math.Clamp((int)((point.Y - Inset) / lineHeight), 0, engine.VisibleRows - 1));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (screen == null) return;
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed) { _ = Paste(); return; }
        if (!point.Properties.IsLeftButtonPressed) return;
        var cell = CellAt(point.Position);
        selection = new TextRange { Start = cell, End = cell };
        selecting = true;
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!selecting || screen == null) return;
        selection.End = CellAt(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        selecting = false;
        e.Pointer.Capture(null);
    }

    /// <summary>Delta.Y is in notches (fractions from touchpads): three lines per notch, remainder kept.</summary>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (screen == null) return;
        wheel += e.Delta.Y * 3;
        int lines = (int)wheel;
        if (lines == 0) return;
        wheel -= lines;
        Scroll(lines);
        e.Handled = true;
    }

    private void Scroll(int lines)
    {
        screen.HistoryOffset = Math.Clamp(screen.HistoryOffset + lines, 0, screen.Engine.ViewPort.TopRow);
        InvalidateVisual();
    }

    // --- clipboard -----------------------------------------------------------------------------------------

    private async Task CopySelection()
    {
        if (!HasSelection) return;
        var text = screen.Engine.GetText(selection);
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (!string.IsNullOrEmpty(text) && clipboard != null) await clipboard.SetTextAsync(text);
    }

    private async Task Paste()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null || !IsRunning) return;
        var text = await clipboard.TryGetTextAsync() ?? "";
        text = Regex.Replace(text, @"(?:\x1b\[|\x9b)[0-?]*[ -/]*[@-~]|\^\[\[20[01]~", "");
        text = Regex.Replace(text.Replace("\r\n", "\r").Replace('\n', '\r'), @"[\x00-\x08\x0a-\x0c\x0e-\x1f\x7f-\x9f]", "");
        if (text.Length > 0) Send(Encoding.UTF8.GetBytes(text));
    }
}

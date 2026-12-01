using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RemoteManager.Ui;

/// <summary>One entry of the palette: a server, an open session or an action.</summary>
internal sealed record PaletteCommand(string Section, string Badge, string Title, string Hint, string Key, Action Run, Action RunInNewPanel = null);

/// <summary>
/// The command palette (Ctrl+F / ⌘F, mockup C, docs/ui-spec.md §2.0.4): fuzzy search over servers, open sessions
/// and actions; ↑↓ choose, Enter runs, Ctrl+Enter opens in a new panel, Esc closes.
/// </summary>
internal sealed class CommandPalette : Border
{
    private static readonly string[] Order = { "Серверы", "Открытые сеансы", "Команды", "Действия" };
    private readonly TextBox query = new() { Watermark = "Найти сервер, сеанс или действие", FontSize = 16, Classes = { "bare" } };
    private readonly StackPanel results = new() { Margin = new Thickness(8) };
    private readonly List<(PaletteCommand Command, Button Row)> shown = new();
    private IReadOnlyList<PaletteCommand> commands = Array.Empty<PaletteCommand>();
    private int selected;

    public event Action Dismissed;

    public CommandPalette()
    {
        // The dimming is the Overlay panel's (MainWindow.axaml); this transparent layer only catches clicks beside the card.
        Background = Brushes.Transparent;
        var esc = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 1), VerticalAlignment = VerticalAlignment.Center,
            Child = UiKit.Text("Esc", 12, color: "Muted") }.Res(Border.BorderBrushProperty, "Line");
        var field = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Height = 56, Margin = new Thickness(12, 0, 18, 0) };
        field.Children.Add(query);
        Grid.SetColumn(esc, 1);
        field.Children.Add(esc);
        var fieldBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = field }.Res(Border.BorderBrushProperty, "Line");

        var hints = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(18, 10),
            Children = { UiKit.Text("↑↓ выбрать", 12, color: "Muted"), UiKit.Text("Enter открыть", 12, color: "Muted"), UiKit.Text("Ctrl+Enter в новой панели", 12, color: "Muted") } };
        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = hints }.Res(Border.BorderBrushProperty, "Line");

        var list = new ScrollViewer { Content = results, MaxHeight = 460 };
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        layout.Children.Add(fieldBorder);
        Grid.SetRow(list, 1);
        layout.Children.Add(list);
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);

        var card = new Border
        {
            MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 120, 16, 16),
            CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Child = layout,
        }.Res(Border.BackgroundProperty, "Surface").Res(Border.BorderBrushProperty, "Line");
        Child = card;
        // On a short window (1080p at 200 % is 540 points high) the card moves up and its list gets shorter.
        SizeChanged += (_, e) =>
        {
            double top = Math.Clamp(e.NewSize.Height * 0.12, 16, 120);
            card.Margin = new Thickness(16, top, 16, 16);
            card.MaxHeight = Math.Max(200, e.NewSize.Height - top - 16);
            list.MaxHeight = Math.Min(460, card.MaxHeight - 110);
        };

        query.TextChanged += (_, _) => { selected = 0; Render(); };
        query.KeyDown += OnQueryKey;
        PointerPressed += (_, e) => { if (ReferenceEquals(e.Source, this)) Dismissed?.Invoke(); };
    }

    public void Open(IReadOnlyList<PaletteCommand> available)
    {
        commands = available;
        query.Text = "";
        selected = 0;
        Render();
        query.Focus();
    }

    internal void TypeForTest(string text) => query.Text = text;

    private void OnQueryKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Dismissed?.Invoke(); break;
            case Key.Down: Move(1); break;
            case Key.Up: Move(-1); break;
            case Key.Enter when shown.Count > 0:
                var command = shown[selected].Command;
                Dismissed?.Invoke();
                if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && command.RunInNewPanel != null) command.RunInNewPanel();
                else command.Run();
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void Move(int step)
    {
        if (shown.Count == 0) return;
        selected = (selected + step + shown.Count) % shown.Count;
        for (int i = 0; i < shown.Count; i++) shown[i].Row.Classes.Set("selected", i == selected);
        shown[selected].Row.BringIntoView();
    }

    private void Render()
    {
        results.Children.Clear();
        shown.Clear();
        var words = (query.Text ?? "").Trim();
        var matches = commands.Select(command => (command, score: Score(command.Title + " " + command.Hint, words)))
            .Where(match => match.score >= 0).OrderBy(match => Array.IndexOf(Order, match.command.Section)).ThenByDescending(match => match.score).ToList();
        foreach (var section in Order)
        {
            // Without a query each group shows its first few, so the actions stay in view.
            var items = matches.Where(match => match.command.Section == section).Take(words.Length == 0 ? 4 : 8).ToList();
            if (items.Count == 0) continue;
            results.Children.Add(UiKit.Text(section, 12, FontWeight.SemiBold, "Muted").With(text => text.Margin = new Thickness(10, 10, 10, 4)));
            foreach (var (command, _) in items) results.Children.Add(Row(command));
        }
        if (shown.Count == 0) results.Children.Add(UiKit.Text("Ничего не найдено", 14, color: "Muted").With(text => { text.HorizontalAlignment = HorizontalAlignment.Center; text.Margin = new Thickness(24); }));
        else shown[Math.Min(selected, shown.Count - 1)].Row.Classes.Set("selected", true);
    }

    private Button Row(PaletteCommand command)
    {
        var badge = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(7),
            Child = UiKit.Text(command.Badge, 11, FontWeight.Bold, "Muted").With(text => text.HorizontalAlignment = HorizontalAlignment.Center) }.Res(Border.BackgroundProperty, "Chip");
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { UiKit.Text(command.Title, 14, FontWeight.Medium), UiKit.Text(command.Hint, 12, color: "Muted") } };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12, Margin = new Thickness(10, 8) };
        grid.Children.Add(badge);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var key = UiKit.Text(command.Key ?? "", 12, color: "Muted");
        Grid.SetColumn(key, 2);
        grid.Children.Add(key);
        var row = UiKit.Flat(grid, "flat row");
        int index = shown.Count;
        row.Click += (_, _) => { Dismissed?.Invoke(); command.Run(); };
        row.PointerEntered += (_, _) => { selected = index; for (int i = 0; i < shown.Count; i++) shown[i].Row.Classes.Set("selected", i == index); };
        shown.Add((command, row));
        return row;
    }

    /// <summary>Fuzzy match: -1 when the letters of the query do not appear in order; higher for contiguous and early hits.</summary>
    internal static int Score(string text, string query)
    {
        if (query.Length == 0) return 0;
        int found = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (found >= 0) return 1000 - found;
        int position = 0, score = 0;
        foreach (char ch in query)
        {
            int next = text.IndexOf(char.ToLowerInvariant(ch).ToString(), position, StringComparison.OrdinalIgnoreCase);
            if (next < 0) return -1;
            score += next == position ? 10 : 1;
            position = next + 1;
        }
        return score;
    }
}

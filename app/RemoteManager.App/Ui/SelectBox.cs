using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace RemoteManager.Ui;

/// <summary>
/// The drop-down list of 2.0 (docs/ui-spec.md §2.0.4): a field that opens a list with a search box on top. Typing
/// filters, ↑↓ choose, Enter takes, Esc closes; «Ничего не найдено» when nothing matches. Used instead of ComboBox.
/// </summary>
internal class SelectBox : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    /// <param name="Pinned">Stays in the list whatever is typed («Другой адрес…»).</param>
    private sealed record Option(string Label, FontFamily Font, bool Pinned);

    private readonly List<Option> options = new();
    private readonly TextBlock text = UiKit.Text("", 14);
    private readonly TextBox query = new() { Watermark = "Поиск", Margin = new Thickness(8, 8, 8, 4) };
    private readonly StackPanel rows = new() { Margin = new Thickness(4, 0, 4, 4) };
    private readonly List<(int Index, Button Row)> shown = new();
    private readonly SelectList list;
    private readonly Flyout flyout;
    private int selected = -1, current;

    public event Action SelectionChanged;

    public SelectBox()
    {
        Classes.Add("select");
        HorizontalAlignment = HorizontalAlignment.Stretch;
        var chevron = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M0,0 L4,4 L8,0"), StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center }
            .Res(Avalonia.Controls.Shapes.Shape.StrokeProperty, "Muted");
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        content.Children.Add(text);
        Grid.SetColumn(chevron, 1);
        content.Children.Add(chevron);
        Content = content;
        AutomationProperties.SetControlTypeOverride(this, AutomationControlType.ComboBox);
        AutomationProperties.SetName(query, "Поиск");

        var layout = new DockPanel();
        DockPanel.SetDock(query, Dock.Top);
        layout.Children.Add(query);
        layout.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 300 });
        list = new SelectList { Child = layout };
        flyout = new Flyout { Content = list, Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.FlyoutPresenterClasses.Add("select");
        flyout.Opened += (_, _) => { query.Focus(); BringCurrentIntoView(); };
        query.TextChanged += (_, _) => Render();
        query.AddHandler(KeyDownEvent, OnQueryKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    public IReadOnlyList<string> Labels => options.Select(option => option.Label).ToList();

    /// <summary>-1 when nothing is chosen.</summary>
    public int SelectedIndex
    {
        get => selected;
        set
        {
            if (value < -1 || value >= options.Count) throw new ArgumentOutOfRangeException(nameof(value));
            if (selected == value) return;
            selected = value;
            var option = value < 0 ? null : options[value];
            text.Text = option?.Label ?? "";
            if (option?.Font != null) text.FontFamily = option.Font;
            else text.ClearValue(TextBlock.FontFamilyProperty);
            AutomationProperties.SetName(this, text.Text);
            SelectionChanged?.Invoke();
        }
    }

    public void Add(string label, FontFamily font = null, bool pinned = false) => Insert(options.Count, label, font, pinned);

    public void Insert(int index, string label, FontFamily font = null, bool pinned = false)
    {
        options.Insert(index, new Option(label, font, pinned));
        if (selected >= index) selected++; // the same entry stays chosen
    }

    public void Open()
    {
        list.Width = Math.Max(Bounds.Width, 240);
        query.Text = "";
        Render();
        flyout.ShowAt(this);
    }

    protected override void OnClick()
    {
        base.OnClick();
        Open();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up or Key.F4) { Open(); e.Handled = true; }
        else base.OnKeyDown(e);
    }

    private void OnQueryKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Down: Move(1); break;
            case Key.Up: Move(-1); break;
            case Key.Enter: if (shown.Count > 0) Choose(shown[current].Index); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Close()
    {
        flyout.Hide();
        Focus();
    }

    private void Choose(int index)
    {
        Close();
        SelectedIndex = index;
    }

    private void Move(int step)
    {
        if (shown.Count == 0) return;
        Highlight((current + step + shown.Count) % shown.Count);
        BringCurrentIntoView();
    }

    private void Highlight(int position)
    {
        current = position;
        for (int i = 0; i < shown.Count; i++) shown[i].Row.Classes.Set("selected", i == position);
    }

    private void BringCurrentIntoView()
    {
        if (current < shown.Count) shown[current].Row.BringIntoView();
    }

    private void Render()
    {
        rows.Children.Clear();
        shown.Clear();
        string words = (query.Text ?? "").Trim();
        bool found = false;
        for (int i = 0; i < options.Count; i++)
        {
            bool match = options[i].Label.Contains(words, StringComparison.CurrentCultureIgnoreCase);
            if (!match && !options[i].Pinned) continue;
            found |= match;
            shown.Add((i, Row(i, shown.Count)));
        }
        if (!found) rows.Children.Add(UiKit.Text("Ничего не найдено", 13, color: "Muted").With(empty => empty.Margin = new Thickness(10, 12)));
        rows.Children.AddRange(shown.Select(entry => entry.Row));
        Highlight(words.Length == 0 ? Math.Max(0, shown.FindIndex(entry => entry.Index == selected)) : 0);
    }

    private Button Row(int index, int position)
    {
        var option = options[index];
        var label = UiKit.Text(option.Label, 14);
        if (option.Font != null) label.FontFamily = option.Font;
        if (option.Pinned) label.FontStyle = FontStyle.Italic;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(10, 0), MinHeight = 36 };
        grid.Children.Add(label);
        if (index == selected)
        {
            var mark = UiKit.Text("✓", 14, FontWeight.SemiBold, "AccentText");
            Grid.SetColumn(mark, 1);
            grid.Children.Add(mark);
        }
        var row = UiKit.Flat(grid, "flat row");
        row.Focusable = false; // the keyboard stays in the search box
        AutomationProperties.SetName(row, option.Label);
        row.Click += (_, _) => Choose(index);
        row.PointerEntered += (_, _) => Highlight(position);
        return row;
    }

    /// <summary>True for a key pressed in an open list: Enter and Esc there belong to the list, not to the dialog.</summary>
    internal static bool Owns(object source) => source is Visual visual && visual.FindAncestorOfType<SelectList>(includeSelf: true) != null;

    /// <summary>The opened list (tests look for it in the popup).</summary>
    internal sealed class SelectList : Border;

    internal TextBox QueryForTest => query;
    internal IEnumerable<string> ShownForTest => shown.Select(entry => options[entry.Index].Label);
    internal bool IsOpenForTest => flyout.IsOpen;
}

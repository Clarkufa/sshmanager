using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace RemoteManager.Ui;

/// <summary>
/// A drop-down list of values for a form (the 1.x dialog had these for keys and the like): fixed choices, the
/// current value even when it is not among them, and action entries such as «Выбрать файл…» that ask for a value
/// and select it.
/// </summary>
internal sealed class PickerBox : SelectBox
{
    private readonly List<(string Label, string Value, Func<Task<string>> Ask)> entries = new();
    private int previous;

    public PickerBox()
    {
        SelectionChanged += async () =>
        {
            if (SelectedIndex < 0 || SelectedIndex >= entries.Count) return;
            var ask = entries[SelectedIndex].Ask;
            if (ask == null) { previous = SelectedIndex; return; }
            int back = previous;
            string chosen = await ask();
            if (string.IsNullOrWhiteSpace(chosen)) { SelectedIndex = back; return; }
            Value = chosen.Trim();
        };
    }

    public PickerBox Choice(string label, string value)
    {
        entries.Add((label, value, null));
        Add(label);
        return this;
    }

    public PickerBox Action(string label, Func<Task<string>> ask)
    {
        entries.Add((label, null, ask));
        Add(label, pinned: true);
        return this;
    }

    /// <summary>The chosen value; setting one that is not listed adds it above the action entries.</summary>
    public string Value
    {
        get => SelectedIndex >= 0 && SelectedIndex < entries.Count && entries[SelectedIndex].Ask == null ? entries[SelectedIndex].Value : "";
        set
        {
            value ??= "";
            int index = entries.FindIndex(entry => entry.Ask == null && string.Equals(entry.Value, value, StringComparison.Ordinal));
            if (index < 0)
            {
                index = entries.FindIndex(entry => entry.Ask != null);
                if (index < 0) index = entries.Count;
                entries.Insert(index, (value, value, null));
                Insert(index, value);
            }
            previous = index;
            SelectedIndex = index;
        }
    }
}

/// <summary>Port forwards as rows: the kind (local, remote, SOCKS), the address and «×»; «+ Добавить проброс».</summary>
internal sealed class ForwardList : StackPanel
{
    private static readonly (string Label, string Keyword, string Hint)[] Kinds =
    {
        ("Локальный", "LocalForward", "8080 localhost:80"),
        ("Обратный", "RemoteForward", "9000 localhost:9000"),
        ("SOCKS", "DynamicForward", "1080"),
    };

    private readonly StackPanel rows = new() { Spacing = 6 };
    private readonly List<(SelectBox Kind, TextBox Address, Control Row)> items = new();

    public ForwardList()
    {
        Spacing = 6;
        var add = new Button { Content = "+ Добавить проброс", Classes = { "outline" }, Height = 30, Padding = new Thickness(12, 0), HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += (_, _) => Add(0, "");
        Children.Add(rows);
        Children.Add(add);
    }

    public void Add(int kind, string address)
    {
        var choice = new SelectBox { Width = 130 };
        foreach (var each in Kinds) choice.Add(each.Label);
        choice.SelectedIndex = kind;
        var field = Dialog.Input(address, Kinds[kind].Hint);
        choice.SelectionChanged += () => field.Watermark = Kinds[Math.Max(0, choice.SelectedIndex)].Hint;
        var remove = new Button { Content = "×", Classes = { "quiet" }, Width = 30, Height = 30, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(remove, "Убрать проброс");
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(choice);
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        Grid.SetColumn(remove, 2);
        row.Children.Add(remove);
        var entry = (choice, field, (Control)row);
        remove.Click += (_, _) => { rows.Children.Remove(row); items.Remove(entry); };
        items.Add(entry);
        rows.Children.Add(row);
    }

    /// <summary>"LocalForward 8080 localhost:80" lines of the config.</summary>
    public void Show(IEnumerable<string> forwards)
    {
        rows.Children.Clear();
        items.Clear();
        foreach (var forward in forwards)
        {
            int space = forward.IndexOf(' ');
            string keyword = space < 0 ? forward : forward[..space];
            int kind = Math.Max(0, Array.FindIndex(Kinds, each => each.Keyword.Equals(keyword, StringComparison.OrdinalIgnoreCase)));
            Add(kind, space < 0 ? "" : forward[(space + 1)..]);
        }
    }

    /// <summary>The rows as config lines (empty addresses skipped); ConfigDocument.Validate checks them.</summary>
    public List<string> Lines() => items
        .Where(item => !string.IsNullOrWhiteSpace(item.Address.Text))
        .Select(item => Kinds[Math.Max(0, item.Kind.SelectedIndex)].Keyword + " " + string.Join(" ", item.Address.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
        .ToList();
}

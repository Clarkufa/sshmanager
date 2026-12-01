using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RemoteManager.Ui;

/// <summary>
/// A modal window in the 2.0 style (docs/ui-spec.md §2.0.4): heading, form, an error line and the buttons at the
/// bottom right. Esc closes it, Enter saves (outside multi-line fields).
/// </summary>
internal abstract class Dialog : Window
{
    private readonly TextBlock error = UiKit.Text("", 13).With(text => { text.TextWrapping = TextWrapping.Wrap; text.IsVisible = false; text.Foreground = UiKit.Offline; });
    private readonly TextBlock subtitle = UiKit.Text("", 13, color: "Muted").With(text => text.TextWrapping = TextWrapping.Wrap);
    private readonly TextBlock heading = UiKit.Text("", 20, FontWeight.SemiBold);
    private readonly ContentControl body = new();
    private readonly StackPanel left = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel right = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };

    /// <summary>Screenshot runs with `--size`: the screen height to fit into instead of the real one.</summary>
    internal static double? ScreenHeightForTest;

    /// <summary>True when the dialog saved something; the caller then reloads the catalog.</summary>
    public bool Saved { get; protected set; }

    protected Dialog(Window owner, double width)
    {
        Width = width;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RequestedThemeVariant = owner?.ActualThemeVariant;
        FontSize = 14;
        this.Res(BackgroundProperty, "Bg");
        if (owner != null) FontFamily = owner.FontFamily;

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        footer.Children.Add(left);
        Grid.SetColumn(right, 1);
        footer.Children.Add(right);
        var footerBorder = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 14), Child = footer }
            .Res(Border.BorderBrushProperty, "Line").Res(Border.BackgroundProperty, "Side");
        var top = new StackPanel { Spacing = 4, Margin = new Thickness(24, 22, 24, 0), Children = { heading, subtitle } };
        var middle = new StackPanel { Spacing = 14, Margin = new Thickness(24, 18, 24, 22), Children = { body, error } };
        var layout = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(footerBorder, Dock.Bottom);
        layout.Children.Add(top);
        layout.Children.Add(footerBorder);
        layout.Children.Add(new ScrollViewer { Content = middle });
        Content = layout;
        // Never taller than the screen (1080p at 200 % leaves about 520 points): the form scrolls instead.
        Opened += (_, _) =>
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            double available = ScreenHeightForTest ?? (screen == null ? double.PositiveInfinity : screen.WorkingArea.Height / screen.Scaling);
            MaxHeight = Math.Max(320, available - 40);
        };

        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
            else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && e.Source is not TextBox { AcceptsReturn: true }) { Submit(); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    protected void SetHeading(string title, string text)
    {
        Title = title;
        heading.Text = title;
        subtitle.Text = text ?? "";
        subtitle.IsVisible = !string.IsNullOrEmpty(text);
    }

    protected void SetBody(Control content) => body.Content = content;

    /// <summary>Cancel and the main button on the right; optional extra buttons (such as «Удалить») on the left.</summary>
    protected void SetButtons(string save, params Button[] extra) => SetButtons(save, extra, false);

    /// <summary>With <paramref name="right"/>: no «Отмена»; the extra buttons stand left of the main one (questions).</summary>
    protected void SetButtons(string save, Button[] extra, bool right)
    {
        var cancel = new Button { Content = "Отмена", Classes = { "outline" }, Height = 34, Padding = new Thickness(14, 0) };
        cancel.Click += (_, _) => Close();
        var main = new Button { Content = save, Classes = { "primary" } };
        main.Click += (_, _) => Submit();
        this.right.Children.Clear();
        left.Children.Clear();
        if (right) foreach (var button in extra) this.right.Children.Add(button);
        else
        {
            this.right.Children.Add(cancel);
            foreach (var button in extra) left.Children.Add(button);
        }
        this.right.Children.Add(main);
    }

    /// <summary>Saves; an expected failure (bad input, unreadable file) stays in the window as text.</summary>
    protected void Submit()
    {
        try
        {
            ShowError(null);
            Save();
            Saved = true;
            Close();
        }
        catch (Exception problem) when (problem is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            ShowError(problem.Message);
        }
    }

    protected abstract void Save();

    internal string ErrorText => error.IsVisible ? error.Text : null;

    protected void ShowError(string text)
    {
        error.Text = text ?? "";
        error.IsVisible = !string.IsNullOrEmpty(text);
    }

    // --- form parts -----------------------------------------------------------------------------------------

    public static TextBox Input(string text = "", string watermark = "") => new() { Text = text ?? "", Watermark = watermark, HorizontalAlignment = HorizontalAlignment.Stretch };

    public static Control Field(string label, Control input, string hint = null)
    {
        // A form built again (the SSH / RDP / VNC switch) reuses its inputs: take each out of its old place first,
        // or Avalonia refuses a second parent and the window crashed.
        Detach(input);
        var panel = new StackPanel { Spacing = 6, Children = { UiKit.Text(label, 12, FontWeight.SemiBold, "Muted"), input } };
        if (hint != null) panel.Children.Add(UiKit.Text(hint, 12, color: "Muted").With(text => text.TextWrapping = TextWrapping.Wrap));
        return panel;
    }

    public static void Detach(Control control)
    {
        switch (control.Parent)
        {
            case Panel panel: panel.Children.Remove(control); break;
            case Decorator decorator: decorator.Child = null; break;
            case ContentControl content: content.Content = null; break;
        }
    }

    /// <summary>Fields side by side, e.g. «Адрес» and «Порт» with columns "*,110".</summary>
    public static Grid Row(string columns, params Control[] fields)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 12 };
        for (int i = 0; i < fields.Length; i++)
        {
            Grid.SetColumn(fields[i], i);
            grid.Children.Add(fields[i]);
        }
        return grid;
    }

    public static Control Section(string title, params Control[] fields)
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), Classes = { "caps" } });
        foreach (var field in fields) panel.Children.Add(field);
        return panel;
    }

    public static ComboBox Choice(IEnumerable<string> items, int selected)
    {
        var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 34 };
        foreach (var item in items) box.Items.Add(item);
        box.SelectedIndex = Math.Max(0, selected);
        return box;
    }

    public static int Port(string text, int standard)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return standard;
        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port) || port < 1 || port > 65535)
            throw new ArgumentException("Укажите порт от 1 до 65535.");
        return port;
    }
}

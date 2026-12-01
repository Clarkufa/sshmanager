using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteManager.Catalog;
using SshManager;

namespace RemoteManager.Ui;

/// <summary>«Настройки» (docs/ui-spec.md §2.0): appearance, terminal, defaults for new servers, behaviour. Stored in
/// tabs.xml next to the tabs, as in 1.x, so both versions read the same preferences.</summary>
internal sealed class SettingsDialog : Dialog
{
    private readonly ServerCatalog catalog;
    private readonly List<Button> themes = new();
    private bool dark;
    private readonly TextBox size, scrollback, defaultUser, defaultPort;
    private readonly ComboBox font;
    private readonly List<string> fonts = new() { "" };
    private readonly CheckBox reconnect, tray, updates;

    public SettingsDialog(Window owner, ServerCatalog catalog, bool darkNow) : base(owner, 560)
    {
        this.catalog = catalog;
        dark = darkNow;
        var preferences = catalog.Groups.Preferences;
        font = FontChoice(preferences.TerminalFont);
        size = Input(preferences.TerminalSize.ToString());
        scrollback = Input(preferences.Scrollback.ToString());
        defaultUser = Input(preferences.DefaultUser, "Как в системе");
        defaultPort = Input(preferences.DefaultPort, "22");
        reconnect = new CheckBox { Content = "Переподключать сеанс после обрыва связи", IsChecked = preferences.AutoReconnect };
        tray = new CheckBox { Content = "Кнопка «Закрыть» сворачивает в трей", IsChecked = preferences.CloseToTray };
        updates = new CheckBox { Content = "Проверять обновления при запуске", IsChecked = preferences.CheckUpdates };

        SetHeading("Настройки", null);
        SetBody(new StackPanel
        {
            Spacing = 22,
            Children =
            {
                Section("Оформление", Field("Тема", ThemeSwitch())),
                Section("Терминал", Field("Шрифт", font), Row("*,*", Field("Размер, пт", size), Field("Строк истории", scrollback))),
                Section("Новые SSH-серверы", Row("*,110", Field("Пользователь по умолчанию", defaultUser), Field("Порт", defaultPort))),
                Section("Поведение", new StackPanel { Spacing = 6, Children = { reconnect, tray, updates } }),
            }
        });
        SetButtons("Сохранить");
    }

    /// <summary>The installed fixed-width fonts, each shown in itself; first «По умолчанию» (JetBrains Mono, Cascadia
    /// Mono, Consolas, Menlo… whichever exists). A font is fixed-width when «iiii» and «WWWW» measure the same.</summary>
    private ComboBox FontChoice(string current)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in FontManager.Current.SystemFonts)
        {
            try
            {
                var face = new Typeface(family);
                double narrow = new FormattedText("iiiiiiii", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 14, Brushes.Black).Width;
                double wide = new FormattedText("WWWWWWWW", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 14, Brushes.Black).Width;
                if (narrow > 0 && Math.Abs(narrow - wide) < 0.5) names.Add(family.Name);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException) { }
        }
        if (!string.IsNullOrWhiteSpace(current)) names.Add(current.Trim());
        fonts.AddRange(names);
        var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 34, MaxDropDownHeight = 320 };
        box.Items.Add(new ComboBoxItem { Content = "По умолчанию (JetBrains Mono, Cascadia Mono, Consolas…)" });
        foreach (var name in names) box.Items.Add(new ComboBoxItem { Content = name, FontFamily = new FontFamily(name) });
        box.SelectedIndex = Math.Max(0, fonts.FindIndex(name => string.Equals(name, current?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)));
        return box;
    }

    /// <summary>The theme the user chose; the main window applies it after saving.</summary>
    public bool Dark => dark;

    private Control ThemeSwitch()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 2 };
        foreach (var (label, value, column) in new[] { ("Светлая", false, 0), ("Тёмная", true, 1) })
        {
            var button = new Button { Content = label, Classes = { "segment" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Classes.Set("selected", value == dark);
            button.Click += (_, _) => { dark = value; for (int i = 0; i < themes.Count; i++) themes[i].Classes.Set("selected", (i == 1) == dark); };
            Grid.SetColumn(button, column);
            grid.Children.Add(button);
            themes.Add(button);
        }
        return new Border { CornerRadius = new Avalonia.CornerRadius(9), Padding = new Avalonia.Thickness(3), Child = grid, Width = 260, HorizontalAlignment = HorizontalAlignment.Left }
            .Res(Border.BackgroundProperty, "Chip");
    }

    protected override void Save()
    {
        var preferences = catalog.Groups.Preferences.Copy();
        preferences.TerminalFont = fonts[Math.Max(0, font.SelectedIndex)];
        preferences.TerminalSize = Number(size.Text, 6, 48, "Укажите размер шрифта от 6 до 48.");
        preferences.Scrollback = Number(scrollback.Text, 0, 100000, "Укажите от 0 до 100 000 строк истории.");
        preferences.DefaultUser = defaultUser.Text.Trim();
        if (preferences.DefaultUser.Any(ch => char.IsWhiteSpace(ch) || "#'\"".Contains(ch)))
            throw new ArgumentException("Укажите имя пользователя без пробелов, решётки и кавычек.");
        preferences.DefaultPort = defaultPort.Text.Trim().Length == 0 ? "" : Port(defaultPort.Text, 22).ToString();
        preferences.AutoReconnect = reconnect.IsChecked == true;
        preferences.CloseToTray = tray.IsChecked == true;
        preferences.CheckUpdates = updates.IsChecked == true;
        new GroupFile(catalog.TabsFile).Update(groups => { groups.Preferences = preferences; groups.DarkTheme = dark; });
    }

    private static int Number(string text, int min, int max, string problem) =>
        int.TryParse((text ?? "").Trim(), out int value) && value >= min && value <= max ? value : throw new ArgumentException(problem);
}

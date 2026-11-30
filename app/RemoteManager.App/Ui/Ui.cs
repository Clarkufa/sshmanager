using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteManager.Catalog;

namespace RemoteManager.Ui;

/// <summary>Small builders for the 2.0 design system (docs/ui-spec.md §2.0): theme-bound colours, text, dots, chips.</summary>
internal static class UiKit
{
    public static readonly IBrush Online = Brush("#1A7F4B"), Offline = Brush("#C2283A"), Unknown = Brush("#9AA0AA"), Star = Brush("#E0A100");

    private static readonly Dictionary<string, IBrush> TabColors = new()
    {
        ["blue"] = Brush("#2563EB"), ["green"] = Brush("#20804E"), ["teal"] = Brush("#0E7B82"), ["amber"] = Brush("#B36306"),
        ["red"] = Brush("#C52E49"), ["purple"] = Brush("#7E4CC8"), ["gray"] = Brush("#64748B"), ["favorite"] = Star
    };

    public static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex)).ToImmutable();
    public static IBrush TabColor(string id) => id != null && TabColors.TryGetValue(id, out var brush) ? brush : null;
    public static IBrush StatusBrush(ServerItem item) => !item.Probe ? Unknown : item.State switch { ServerState.Online => Online, ServerState.Offline => Offline, _ => Unknown };

    /// <summary>Binds a property to a theme resource (follows light/dark).</summary>
    public static T Res<T>(this T control, AvaloniaProperty property, string key) where T : Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }

    public static TextBlock Text(string text, double size = 14, FontWeight weight = FontWeight.Normal, string color = "Ink") =>
        new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }
            .Res(TextBlock.ForegroundProperty, color);

    public static TextBlock Caps(string text) =>
        new TextBlock { Text = text.ToUpperInvariant(), FontSize = 12, FontWeight = FontWeight.SemiBold, LetterSpacing = 0.5, VerticalAlignment = VerticalAlignment.Center }
            .Res(TextBlock.ForegroundProperty, "Muted");

    public static Border Dot(IBrush brush, double size = 8) =>
        new() { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = brush, VerticalAlignment = VerticalAlignment.Center };

    public static Border Chip(string text) =>
        new Border { CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 1), VerticalAlignment = VerticalAlignment.Center,
            Child = Text(text, 11, FontWeight.SemiBold, "Muted") }.Res(Border.BackgroundProperty, "Chip");

    /// <summary>A flat button (no Fluent chrome): background on hover comes from the classes in App.axaml.</summary>
    public static Button Flat(Control content, string classes = "flat")
    {
        var button = new Button { Content = content, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        foreach (var name in classes.Split(' ', StringSplitOptions.RemoveEmptyEntries)) button.Classes.Add(name);
        return button;
    }
}

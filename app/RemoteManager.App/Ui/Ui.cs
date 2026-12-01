using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteManager.Catalog;

namespace RemoteManager.Ui;

/// <summary>Small builders for the 2.0 design system (docs/ui-spec.md §2.0): theme-bound colours, text, dots, chips.</summary>
internal static class UiKit
{
    // Header icons (Material Symbols outlines, Apache 2.0), drawn as paths so every system shows the same.
    public static readonly Geometry Gear = Geometry.Parse("M19.14,12.94c0.04-0.3,0.06-0.61,0.06-0.94c0-0.32-0.02-0.64-0.07-0.94l2.03-1.58c0.18-0.14,0.23-0.41,0.12-0.61l-1.92-3.32c-0.12-0.22-0.37-0.29-0.59-0.22l-2.39,0.96c-0.5-0.38-1.03-0.7-1.62-0.94L14.4,2.81c-0.04-0.24-0.24-0.41-0.48-0.41h-3.84c-0.24,0-0.43,0.17-0.47,0.41L9.25,5.35C8.66,5.59,8.12,5.92,7.63,6.29L5.24,5.33c-0.22-0.08-0.47,0-0.59,0.22L2.74,8.87C2.62,9.08,2.66,9.34,2.86,9.48l2.03,1.58C4.84,11.36,4.8,11.69,4.8,12s0.02,0.64,0.07,0.94l-2.03,1.58c-0.18,0.14-0.23,0.41-0.12,0.61l1.92,3.32c0.12,0.22,0.37,0.29,0.59,0.22l2.39-0.96c0.5,0.38,1.03,0.7,1.62,0.94l0.36,2.54c0.05,0.24,0.24,0.41,0.48,0.41h3.84c0.24,0,0.44-0.17,0.47-0.41l0.36-2.54c0.59-0.24,1.13-0.56,1.62-0.94l2.39,0.96c0.22,0.08,0.47,0,0.59-0.22l1.92-3.32c0.12-0.22,0.07-0.47-0.12-0.61L19.14,12.94z M12,15.6c-1.98,0-3.6-1.62-3.6-3.6s1.62-3.6,3.6-3.6s3.6,1.62,3.6,3.6S13.98,15.6,12,15.6z");
    public static readonly Geometry Moon = Geometry.Parse("M12 3c-4.97 0-9 4.03-9 9s4.03 9 9 9 9-4.03 9-9c0-.46-.04-.92-.1-1.36-.98 1.37-2.58 2.26-4.4 2.26-2.98 0-5.4-2.42-5.4-5.4 0-1.81.89-3.42 2.26-4.4-.44-.06-.9-.1-1.36-.1z");
    public static readonly Geometry Sun = Geometry.Parse("M12 7c-2.76 0-5 2.24-5 5s2.24 5 5 5 5-2.24 5-5-2.24-5-5-5zM2 13h2c.55 0 1-.45 1-1s-.45-1-1-1H2c-.55 0-1 .45-1 1s.45 1 1 1zm18 0h2c.55 0 1-.45 1-1s-.45-1-1-1h-2c-.55 0-1 .45-1 1s.45 1 1 1zM11 2v2c0 .55.45 1 1 1s1-.45 1-1V2c0-.55-.45-1-1-1s-1 .45-1 1zm0 18v2c0 .55.45 1 1 1s1-.45 1-1v-2c0-.55-.45-1-1-1s-1 .45-1 1zM5.99 4.58c-.39-.39-1.03-.39-1.41 0-.39.39-.39 1.03 0 1.41l1.06 1.06c.39.39 1.03.39 1.41 0s.39-1.03 0-1.41L5.99 4.58zm12.37 12.37c-.39-.39-1.03-.39-1.41 0-.39.39-.39 1.03 0 1.41l1.06 1.06c.39.39 1.03.39 1.41 0 .39-.39.39-1.03 0-1.41l-1.06-1.06zm1.06-10.96c.39-.39.39-1.03 0-1.41-.39-.39-1.03-.39-1.41 0l-1.06 1.06c-.39.39-.39 1.03 0 1.41s1.03.39 1.41 0l1.06-1.06zM7.05 18.36c.39-.39.39-1.03 0-1.41-.39-.39-1.03-.39-1.41 0l-1.06 1.06c-.39.39-.39 1.03 0 1.41s1.03.39 1.41 0l1.06-1.06z");

    public static PathIcon Icon(Geometry data) => new() { Data = data, Width = 18, Height = 18 };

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

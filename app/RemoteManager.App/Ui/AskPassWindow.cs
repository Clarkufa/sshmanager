using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using SshManager;

namespace RemoteManager.Ui;

/// <summary>
/// The askpass window for ssh started without a terminal (files, VNC tunnel): the question of ssh, an answer field
/// (hidden for passwords) or «Да»/«Нет» for yes/no questions. Runs in the askpass process; the answer goes to ssh.
/// </summary>
internal sealed class AskPassWindow : Window
{
    /// <summary>Set before the app starts in askpass mode; App shows this window instead of the main one.</summary>
    internal static (string Prompt, SshAskPass.PromptKind Kind, bool Dark)? Request;
    internal static string Result;

    public static string Run(string prompt, SshAskPass.PromptKind kind, bool dark)
    {
        Request = (prompt, kind, dark);
        Program.BuildAvaloniaApp().StartWithClassicDesktopLifetime(Array.Empty<string>());
        return Result;
    }

    public AskPassWindow(string prompt, SshAskPass.PromptKind kind, bool dark)
    {
        Title = kind == SshAskPass.PromptKind.Question ? "Подтверждение SSH" : "SSH";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        FontSize = 14;
        this.Res(BackgroundProperty, "Bg").Res(FontFamilyProperty, "InterFont");

        var text = UiKit.Text(prompt.Trim(), 13).With(block => block.TextWrapping = TextWrapping.Wrap);
        var answer = Dialog.Input();
        if (kind == SshAskPass.PromptKind.Secret) answer.PasswordChar = '•';
        var content = new StackPanel { Spacing = 14, Margin = new Thickness(24, 22, 24, 18), Children = { UiKit.Text(Title, 18, FontWeight.SemiBold), text } };
        if (kind == SshAskPass.PromptKind.Secret) content.Children.Add(answer);

        string yes = kind switch { SshAskPass.PromptKind.Question => "Да", SshAskPass.PromptKind.Notice => "Понятно", _ => "OK" };
        var ok = new Button { Content = yes, Classes = { "primary" } };
        var cancel = new Button { Content = kind == SshAskPass.PromptKind.Question ? "Нет" : "Отмена", Classes = { "outline" }, Height = 34, Padding = new Thickness(14, 0) };
        void Answer(string value) { Result = value; Close(); }
        ok.Click += (_, _) => Answer(kind switch { SshAskPass.PromptKind.Question => "yes", SshAskPass.PromptKind.Notice => "", _ => answer.Text ?? "" });
        cancel.Click += (_, _) => Answer(null);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } };
        if (kind == SshAskPass.PromptKind.Notice) buttons.Children.Remove(cancel);
        content.Children.Add(buttons);
        Content = content;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Answer(null); };
        AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter && kind != SshAskPass.PromptKind.Question) { e.Handled = true; Answer(kind == SshAskPass.PromptKind.Notice ? "" : answer.Text ?? ""); } },
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Opened += (_, _) => { Activate(); if (kind == SshAskPass.PromptKind.Secret) answer.Focus(); else cancel.Focus(); };
    }
}

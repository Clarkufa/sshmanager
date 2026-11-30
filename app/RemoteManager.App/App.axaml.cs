using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace RemoteManager;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = Ui.AskPassWindow.Request is { } ask
                ? new Ui.AskPassWindow(ask.Prompt, ask.Kind, ask.Dark)
                : new MainWindow(desktop.Args ?? Array.Empty<string>());
        base.OnFrameworkInitializationCompleted();
    }
}

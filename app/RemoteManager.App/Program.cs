using Avalonia;

namespace RemoteManager;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // `--pty-selftest` checks the PTY layer without a window (CI on all three systems).
        if (args.Length > 0 && args[0] == "--pty-selftest") return SelfTest.Run();
        // ssh starts this program as SSH_ASKPASS: answer it and exit without a window.
        SshManager.CoreSetup.Initialize();
        SshManager.SshAskPass.Window = Ui.AskPassWindow.Run;
        if (SshManager.SshAskPass.TryRun(args, out int askpass)) return askpass;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}

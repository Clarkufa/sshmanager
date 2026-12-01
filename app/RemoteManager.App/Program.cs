using Avalonia;

namespace RemoteManager;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // `--pty-selftest` checks the PTY layer without a window (CI on all three systems).
        if (args.Length > 0 && args[0] == "--pty-selftest") return SelfTest.Run();
        // The copy that finishes a Windows update after the app has closed (Files/SelfUpdate.cs).
        if (args.Length > 0 && args[0] == "--apply-update") return Files.SelfUpdate.Apply(args);
        // The 1.x MSI asks the new program whether the old one still runs (installer/package.py).
        if (args.Length == 2 && args[0] == "--msi-check-running") return Files.SingleInstance.CheckRunning(args[1]);
        // ssh starts this program as SSH_ASKPASS: answer it and exit without a window.
        SshManager.CoreSetup.Initialize();
        SshManager.SshAskPass.Window = Ui.AskPassWindow.Run;
        if (SshManager.SshAskPass.TryRun(args, out int askpass)) return askpass;
        // A plain second start shows the running window instead (tests pass options and run side by side).
        if (args.Length == 0 && Files.SingleInstance.ActivateExisting()) return 0;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}

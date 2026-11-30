using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RemoteManager.Files;

/// <summary>
/// Opening local files in other programs (docs/ui-spec.md §10): the program the system associates with the file
/// type; «Открыть с помощью…» asks the system which one (Windows: its «Open with» window, whose «Always» box
/// Windows keeps; macOS: the application chooser). Linux has no common chooser, so there it opens with xdg-open.
/// </summary>
internal static class SystemFiles
{
    public static bool CanChoose => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public static void Open(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            try { using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { } }
            catch (Win32Exception error) when (error.NativeErrorCode == 1155) { OpenWith(path); } // no associated program
            return;
        }
        Run(OperatingSystem.IsMacOS() ? "open" : "xdg-open", path);
    }

    public static void OpenWith(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new OpenAsInfo { File = path, Flags = 0x1 | 0x4 }; // allow registration, execute
            int result = SHOpenWithDialog(IntPtr.Zero, ref info);
            if (result < 0 && result != unchecked((int)0x800704C7)) // cancelled
                throw new Win32Exception((result & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? result & 0xFFFF : result);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            // The standard chooser; the chosen application opens the file.
            var start = new ProcessStartInfo("osascript") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add("POSIX path of (choose application with prompt \"Открыть с помощью\")");
            using var chooser = Process.Start(start) ?? throw new IOException("Не удалось открыть выбор программы.");
            string app = chooser.StandardOutput.ReadToEnd().Trim();
            chooser.WaitForExit();
            if (chooser.ExitCode != 0 || app.Length == 0) return; // cancelled
            Run("open", "-a", app, path);
            return;
        }
        Open(path);
    }

    private static void Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using (Process.Start(start) ?? throw new IOException("Не удалось запустить " + program + ".")) { }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        public string File;
        public string Class;
        public int Flags;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(IntPtr owner, ref OpenAsInfo info);
}

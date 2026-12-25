using System.Text;
using RemoteManager.Pty;
using RemoteManager.Terminal;

namespace RemoteManager;

/// <summary>`RemoteManager --pty-selftest`: runs a short program in a pseudo terminal, feeds the output to the
/// terminal engine and checks the text, Cyrillic, the window size the program sees (also after a resize) and the exit code.</summary>
internal static class SelfTest
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    public static int Run()
    {
        // A windowed (WinExe) build has no console: write into the one that started it.
        if (OperatingSystem.IsWindows() && AttachConsole(-1))
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
        int failures = 0;
        void Check(string what, bool ok) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) failures++; }

        // The program prints a marker, Cyrillic text and its terminal size, then exits with 3.
        var (program, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/d", "/c", "chcp 65001 >nul & echo marker-ok & echo Привет & mode con | findstr /i \"Columns Lines\" & exit /b 3" })
            : ("/bin/sh", new[] { "-c", "printf 'marker-ok\\nПривет\\n'; stty size; read line; stty size; exit 3" });
        var screen = new TerminalScreen(100, 30, _ => { });
        var text = new StringBuilder();
        using (var pty = PtyFactory.Start(program, arguments, 100, 30))
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            int code;
            bool resized = OperatingSystem.IsWindows();
            while (!pty.TryGetExitCode(out code) && DateTime.UtcNow < deadline)
            {
                if (pty.TryRead(out var bytes)) { screen.Feed(bytes); text.Append(Encoding.UTF8.GetString(bytes)); }
                else Thread.Sleep(20);
                if (!resized && text.ToString().Contains("30 100"))
                {
                    pty.Resize(120, 40);
                    pty.Send("\n"u8.ToArray());
                    resized = true;
                }
            }
            while (pty.TryRead(out var rest)) { screen.Feed(rest); text.Append(Encoding.UTF8.GetString(rest)); }
            Check("program exited with code 3 (got " + code + ")", code == 3);
        }
        string all = text.ToString();
        Check("output reached the host", all.Contains("marker-ok"));
        Check("Cyrillic survives the pty", all.Contains("Привет"));
        Check("program sees 100 columns", OperatingSystem.IsWindows() ? all.Contains("100") : all.Contains("30 100"));
        if (!OperatingSystem.IsWindows()) Check("program sees the new size after a resize", all.Contains("40 120"));
        Check("terminal engine shows the marker", screen.VisibleText().Contains("marker-ok"));
        Console.WriteLine("failures: " + failures);
        return failures;
    }
}

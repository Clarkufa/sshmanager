namespace RemoteManager.Pty;

/// <summary>A child process attached to a pseudo terminal: ConPTY on Windows, a Unix pty elsewhere.</summary>
public interface IPty : IDisposable
{
    /// <summary>Raised on a reader thread when output arrives or ends.</summary>
    event Action OutputAvailable;
    bool TryRead(out byte[] bytes);
    void Send(byte[] bytes);
    void Resize(int columns, int rows);
    bool TryGetExitCode(out int code);
}

public static class PtyFactory
{
    public static IPty Start(string executable, IReadOnlyList<string> arguments, int columns, int rows) =>
        OperatingSystem.IsWindows()
            ? WindowsPty.Start(Resolve(executable), arguments, columns, rows)
            : UnixPty.Start(executable, arguments, columns, rows);

    /// <summary>A bare name such as «ssh» becomes the full path from PATH (CreateProcess needs one).</summary>
    public static string Resolve(string executable)
    {
        if (Path.IsPathRooted(executable)) return executable;
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : new[] { "" };
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var extension in Path.HasExtension(executable) ? new[] { "" } : extensions)
            {
                var candidate = Path.Combine(folder.Trim('"'), executable + extension);
                if (File.Exists(candidate)) return candidate;
            }
        throw new FileNotFoundException("Не найдена программа «" + executable + "».");
    }
}

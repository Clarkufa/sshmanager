using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RemoteManager.Pty;

/// <summary>
/// Linux and macOS: the master side is opened here (posix_openpt); the child is started through rm-pty-helper
/// (native/pty-helper.c), which makes the slave its controlling terminal and execs the program. Forking the
/// .NET process itself is not safe, so the helper does the setsid/TIOCSCTTY part.
/// </summary>
internal sealed class UnixPty : IPty
{
    private readonly BlockingCollection<byte[]> output = new(64);
    private readonly BlockingCollection<byte[]> input = new();
    private readonly CancellationTokenSource closing = new();
    private readonly SafeFileHandle master;
    private readonly Process child;
    public int ProcessId { get; }
    private int disposed;

    public event Action OutputAvailable;

    private UnixPty(SafeFileHandle master, Process child)
    {
        this.master = master;
        this.child = child;
        ProcessId = child.Id; // the helper execs the program, so the id stays the same
        new Thread(ReadOutput) { IsBackground = true }.Start();
        new Thread(WriteInput) { IsBackground = true }.Start();
    }

    public static UnixPty Start(string executable, IReadOnlyList<string> arguments, int columns, int rows, IReadOnlyDictionary<string, string> environment = null)
    {
        int noControllingTerminal = OperatingSystem.IsMacOS() ? 0x20000 : 0x100;
        int fd = posix_openpt(2 | noControllingTerminal); // O_RDWR | O_NOCTTY
        if (fd < 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "posix_openpt");
        var master = new SafeFileHandle(new IntPtr(fd), true);
        try
        {
            fcntl(fd, 2, 1); // F_SETFD FD_CLOEXEC: the helper and the program must not inherit the master side
            if (grantpt(fd) != 0 || unlockpt(fd) != 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "grantpt/unlockpt");
            string slave = Marshal.PtrToStringAnsi(ptsname(fd)) ?? throw new IOException("ptsname returned nothing.");
            var helper = Path.Combine(AppContext.BaseDirectory, "rm-pty-helper");
            if (!File.Exists(helper)) throw new FileNotFoundException("Не найден rm-pty-helper рядом с приложением.", helper);
            var start = new ProcessStartInfo(helper) { UseShellExecute = false };
            foreach (var value in new[] { slave, columns.ToString(), rows.ToString(), executable }.Concat(arguments))
                start.ArgumentList.Add(value);
            foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
            var process = Process.Start(start) ?? throw new IOException("Не удалось запустить " + executable + ".");
            return new UnixPty(master, process);
        }
        catch
        {
            master.Dispose();
            throw;
        }
    }

    public void Send(byte[] bytes)
    {
        if (closing.IsCancellationRequested || input.IsAddingCompleted || bytes.Length == 0) return;
        try { input.Add(bytes); }
        catch (InvalidOperationException) { }
    }

    public void Resize(int columns, int rows)
    {
        if (master.IsClosed) return;
        var size = new WinSize { Rows = (ushort)Math.Clamp(rows, 1, ushort.MaxValue), Columns = (ushort)Math.Clamp(columns, 1, ushort.MaxValue) };
        ioctl(master.DangerousGetHandle().ToInt32(), OperatingSystem.IsMacOS() ? 0x80087467UL : 0x5414UL, ref size); // TIOCSWINSZ
    }

    public bool TryRead(out byte[] bytes) => output.TryTake(out bytes);

    public bool TryGetExitCode(out int code)
    {
        code = 0;
        if (!output.IsCompleted || !child.HasExited) return false;
        code = child.ExitCode;
        return true;
    }

    private void ReadOutput()
    {
        var buffer = new byte[8192];
        try
        {
            using var stream = new FileStream(master, FileAccess.ReadWrite, 1, false);
            int length;
            // Reading the master fails with EIO once the last slave descriptor is closed (the program exited).
            while (!closing.IsCancellationRequested && (length = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Add(buffer.AsSpan(0, length).ToArray(), closing.Token);
                OutputAvailable?.Invoke();
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            input.CompleteAdding();
            child.WaitForExit(2000);
            output.CompleteAdding();
            OutputAvailable?.Invoke();
        }
    }

    private void WriteInput()
    {
        try
        {
            foreach (var bytes in input.GetConsumingEnumerable(closing.Token))
                if (write(master.DangerousGetHandle().ToInt32(), bytes, (nint)bytes.Length) < 0) break;
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        closing.Cancel();
        try { if (!child.HasExited) child.Kill(); } catch (InvalidOperationException) { }
        master.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize { public ushort Rows, Columns, Width, Height; }

    [DllImport("libc", SetLastError = true)] private static extern int posix_openpt(int flags);
    [DllImport("libc", SetLastError = true)] private static extern int grantpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int unlockpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern IntPtr ptsname(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, ulong request, ref WinSize size);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buffer, nint count);
    [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int command, int argument);
}

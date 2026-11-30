using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RemoteManager.Pty;

/// <summary>ConPTY (Windows 10 1809+). Ported from src/PseudoTerminal.cs of Remote Manager 1.x.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPty : IPty
{
    private readonly object gate = new();
    private readonly BlockingCollection<byte[]> output = new(64);
    private readonly BlockingCollection<byte[]> input = new();
    private readonly CancellationTokenSource closing = new();
    private SafeProcessHandle process;
    private IntPtr console;
    private volatile bool exited;
    private uint exitCode;
    private int disposed;

    public event Action OutputAvailable;
    public int ProcessId { get; }

    private WindowsPty(IntPtr console, SafeProcessHandle process, Stream reader, Stream writer)
    {
        this.console = console;
        this.process = process;
        ProcessId = GetProcessId(process);
        StartWorker(() => ReadOutput(reader));
        StartWorker(() => WriteInput(writer));
        StartWorker(WaitForExit);
    }

    public static WindowsPty Start(string executable, IReadOnlyList<string> arguments, int columns, int rows, IReadOnlyDictionary<string, string> environment = null)
    {
        if (!CreatePipe(out var childInput, out var hostInput, IntPtr.Zero, 0)) throw new Win32Exception();
        using (childInput)
        using (hostInput)
        {
            if (!CreatePipe(out var hostOutput, out var childOutput, IntPtr.Zero, 0)) throw new Win32Exception();
            using (childOutput)
            using (hostOutput)
            {
                Marshal.ThrowExceptionForHR(CreatePseudoConsole(new Coord(columns, rows), childInput, childOutput, 0, out var pseudo));
                Stream reader = null, writer = null;
                try
                {
                    reader = new FileStream(Duplicate(hostOutput), FileAccess.Read, 4096, false);
                    writer = new FileStream(Duplicate(hostInput), FileAccess.Write, 4096, false);
                    var child = CreateChild(executable, arguments, pseudo, environment);
                    return new WindowsPty(pseudo, child, reader, writer);
                }
                catch
                {
                    reader?.Dispose();
                    writer?.Dispose();
                    ClosePseudoConsole(pseudo);
                    throw;
                }
            }
        }
    }

    public void Send(byte[] bytes)
    {
        if (closing.IsCancellationRequested || input.IsAddingCompleted || bytes.Length == 0) return;
        try { input.Add(bytes); }
        catch (InvalidOperationException) { /* The process exited while input was queued. */ }
    }

    public void Resize(int columns, int rows)
    {
        lock (gate)
            if (console != IntPtr.Zero) ResizePseudoConsole(console, new Coord(columns, rows));
    }

    public bool TryRead(out byte[] bytes) => output.TryTake(out bytes);

    public bool TryGetExitCode(out int code)
    {
        code = unchecked((int)exitCode);
        return exited && output.IsCompleted;
    }

    private void ReadOutput(Stream reader)
    {
        using (reader)
        {
            var buffer = new byte[8192];
            try
            {
                int length;
                while (!closing.IsCancellationRequested && (length = reader.Read(buffer, 0, buffer.Length)) != 0)
                {
                    output.Add(buffer.AsSpan(0, length).ToArray(), closing.Token);
                    OutputAvailable?.Invoke();
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            finally
            {
                output.CompleteAdding();
                OutputAvailable?.Invoke();
            }
        }
    }

    private void WriteInput(Stream writer)
    {
        using (writer)
        {
            try
            {
                foreach (var bytes in input.GetConsumingEnumerable(closing.Token))
                {
                    writer.Write(bytes, 0, bytes.Length);
                    writer.Flush();
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }
    }

    private void WaitForExit()
    {
        WaitForSingleObject(process, uint.MaxValue);
        if (!GetExitCodeProcess(process, out exitCode)) exitCode = 1;
        IntPtr finished;
        lock (gate)
        {
            process.Dispose();
            process = null;
            finished = console;
            console = IntPtr.Zero;
        }
        input.CompleteAdding();
        ClosePseudoConsole(finished);
        exited = true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        closing.Cancel();
        lock (gate)
            if (process != null) TerminateProcess(process, 1);
    }

    private static void StartWorker(ThreadStart callback) => new Thread(callback) { IsBackground = true }.Start();

    private static SafeFileHandle Duplicate(SafeFileHandle handle)
    {
        var current = GetCurrentProcess();
        if (!DuplicateHandle(current, handle, current, out var result, 0, false, 2)) throw new Win32Exception();
        return result;
    }

    /// <summary>Windows command-line quoting (CommandLineToArgvW rules).</summary>
    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return argument;
        var quoted = new StringBuilder("\"");
        int slashes = 0;
        foreach (char ch in argument)
        {
            if (ch == '\\') { slashes++; continue; }
            quoted.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes);
            slashes = 0;
            quoted.Append(ch);
        }
        quoted.Append('\\', slashes * 2).Append('"');
        return quoted.ToString();
    }

    private static SafeProcessHandle CreateChild(string executable, IReadOnlyList<string> arguments, IntPtr pseudo, IReadOnlyDictionary<string, string> environment)
    {
        // Extra variables (askpass) on top of this process's environment, as a Unicode block sorted by name.
        IntPtr block = IntPtr.Zero;
        if (environment is { Count: > 0 })
        {
            var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables()) all[(string)entry.Key] = (string)entry.Value;
            foreach (var (name, value) in environment) all[name] = value;
            block = Marshal.StringToHGlobalUni(string.Concat(all.Select(entry => entry.Key + "=" + entry.Value + "\0")) + "\0");
        }
        try { return CreateChildWith(executable, arguments, pseudo, block); }
        finally { if (block != IntPtr.Zero) Marshal.FreeHGlobal(block); }
    }

    private static SafeProcessHandle CreateChildWith(string executable, IReadOnlyList<string> arguments, IntPtr pseudo, IntPtr environment)
    {
        IntPtr size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        if (size == IntPtr.Zero) throw new Win32Exception();
        var attributes = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw new Win32Exception();
            try
            {
                if (!UpdateProcThreadAttribute(attributes, 0, new IntPtr(0x00020016), pseudo, new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();
                // STARTF_USESTDHANDLES with empty handles, so the child writes into the pseudo console.
                var startup = new StartupInfoEx { Info = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100 }, Attributes = attributes };
                var command = new StringBuilder(Quote(executable));
                foreach (var argument in arguments) command.Append(' ').Append(Quote(argument));
                if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, false, 0x00080000 | 0x00000400, environment, null,
                        ref startup, out var child)) throw new Win32Exception();
                CloseHandle(child.Thread);
                return new SafeProcessHandle(child.Process, true);
            }
            finally { DeleteProcThreadAttributeList(attributes); }
        }
        finally { Marshal.FreeHGlobal(attributes); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord
    {
        private readonly short columns, rows;
        public Coord(int columns, int rows)
        {
            this.columns = (short)Math.Clamp(columns, 1, short.MaxValue);
            this.rows = (short)Math.Clamp(rows, 1, short.MaxValue);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        private IntPtr reserved, desktop, title;
        private int x, y, width, height, columns, rows, colors;
        public int Flags;
        private short show, reservedSize;
        private IntPtr reservedBytes, input, output, error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Info; public IntPtr Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId; private int threadId; }

    [DllImport("kernel32.dll")] private static extern int GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr security, uint size);
    [DllImport("kernel32.dll")] private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr pseudo);
    [DllImport("kernel32.dll")] private static extern int ResizePseudoConsole(IntPtr pseudo, Coord size);
    [DllImport("kernel32.dll")] private static extern void ClosePseudoConsole(IntPtr pseudo);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr previousSize);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string app, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity, bool inherit, uint flags,
        IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInfo process);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DuplicateHandle(IntPtr source, SafeFileHandle handle, IntPtr target, out SafeFileHandle duplicate, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint code);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeProcessHandle handle, uint code);
}

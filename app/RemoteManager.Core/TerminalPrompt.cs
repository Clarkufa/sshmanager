using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SshManager
{
    /// <summary>
    /// Questions of the askpass (host key, passphrase, one-time code) asked on the terminal of the ssh session that
    /// started it: /dev/tty on Linux and macOS, the console (ConPTY) on Windows. The answer is read without echo
    /// unless it is a yes/no question. Returns null when there is no terminal (ssh then treats it as cancelled).
    /// </summary>
    internal static class TerminalPrompt
    {
        public static void Show(string text)
        {
            if (OperatingSystem.IsWindows()) WindowsConsole.Ask(text, echo: true, readAnswer: false);
            else UnixTerminal.Ask(text, echo: true, readAnswer: false);
        }

        public static string Ask(string prompt, bool echo)
        {
            try
            {
                return OperatingSystem.IsWindows() ? WindowsConsole.Ask(prompt, echo, true) : UnixTerminal.Ask(prompt, echo, true);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static class UnixTerminal
        {
            public static string Ask(string prompt, bool echo, bool readAnswer)
            {
                using var tty = new FileStream("/dev/tty", FileMode.Open, FileAccess.ReadWrite);
                var bytes = Encoding.UTF8.GetBytes(prompt.Replace("\n", "\r\n"));
                tty.Write(bytes, 0, bytes.Length);
                if (!readAnswer) { tty.Write(new[] { (byte)'\r', (byte)'\n' }, 0, 2); return null; }
                tty.Flush();
                if (!echo) Stty("-echo");
                var line = new MemoryStream();
                try
                {
                    int value;
                    while ((value = tty.ReadByte()) >= 0 && value != '\n' && value != '\r') line.WriteByte((byte)value);
                    if (value < 0) return null;
                }
                finally
                {
                    if (!echo)
                    {
                        Stty("echo");
                        tty.Write(new[] { (byte)'\r', (byte)'\n' }, 0, 2);
                    }
                }
                var answer = Encoding.UTF8.GetString(line.ToArray());
                Array.Clear(line.GetBuffer(), 0, (int)line.Length);
                return answer;
            }

            private static void Stty(string mode)
            {
                var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("stty " + mode + " < /dev/tty");
                using var process = Process.Start(start);
                process?.WaitForExit(2000);
            }
        }

        private static class WindowsConsole
        {
            public static string Ask(string prompt, bool echo, bool readAnswer)
            {
                // This program is a GUI one: join the console of ssh (the session's pseudo console) first.
                AttachConsole(-1);
                using var input = Open("CONIN$");
                using var output = Open("CONOUT$");
                Write(output, prompt);
                if (!readAnswer) { Write(output, "\r\n"); return null; }
                GetConsoleMode(input, out uint mode);
                // Line input and Ctrl+C; echo only for yes/no questions.
                SetConsoleMode(input, 0x0002 | 0x0001 | (echo ? 0x0004u : 0));
                try
                {
                    var buffer = new char[1024];
                    var text = new StringBuilder();
                    while (true)
                    {
                        if (!ReadConsoleW(input, buffer, buffer.Length, out int read, IntPtr.Zero) || read == 0) return null;
                        text.Append(buffer, 0, read);
                        Array.Clear(buffer, 0, read);
                        int end = text.ToString().IndexOfAny(new[] { '\r', '\n' });
                        if (end >= 0) return text.ToString(0, end);
                    }
                }
                finally
                {
                    SetConsoleMode(input, mode);
                    if (!echo) Write(output, "\r\n");
                }
            }

            private static SafeFileHandle Open(string name)
            {
                var handle = CreateFileW(name, 0x80000000 | 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (handle.IsInvalid) throw new IOException("Нет консоли сеанса SSH.");
                return handle;
            }

            private static void Write(SafeFileHandle output, string text) => WriteConsoleW(output, text, text.Length, out _, IntPtr.Zero);

            [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
            [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(SafeFileHandle handle, out uint mode);
            [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(SafeFileHandle handle, uint mode);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
            private static extern bool ReadConsoleW(SafeFileHandle handle, [Out] char[] buffer, int length, out int read, IntPtr control);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
            private static extern bool WriteConsoleW(SafeFileHandle handle, string text, int length, out int written, IntPtr reserved);
        }
    }
}

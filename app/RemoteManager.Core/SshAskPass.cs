using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SshManager
{
    /// <summary>
    /// Remote Manager 2.0 askpass for Windows, Linux and macOS (the 1.x one, src/SshAskPass.cs, is Windows-only).
    /// ssh starts this executable as SSH_ASKPASS. For the password prompt of the server it connects to a pipe that
    /// only the current user can open (on Windows, only a child of this ssh process) and prints the saved password,
    /// once. Every other question (host key, key passphrase, one-time code) is asked on the session's own terminal,
    /// as plain ssh would.
    /// </summary>
    internal sealed class SshAskPass : IDisposable
    {
        private const string SessionVariable = "SSH_MANAGER_ASKPASS_SESSION";
        private const string AccountVariable = "SSH_MANAGER_ASKPASS_ACCOUNT";
        private const string PipePrefix = "rm-askpass-";
        private const string TerminalVariable = "SSH_MANAGER_ASKPASS_TTY";
        private const string DarkVariable = "SSH_MANAGER_ASKPASS_DARK";

        /// <summary>What the askpass window shows: a hidden answer, a yes/no question, or a notice.</summary>
        public enum PromptKind { Secret, Question, Notice }

        /// <summary>Questions of ssh started without a terminal (files, VNC tunnel): a small window of the app
        /// (set by Program). Returns null when cancelled.</summary>
        public static Func<string, PromptKind, bool, string> Window;

        /// <summary>The main window's theme, passed on to the askpass window.</summary>
        public static bool Dark;

        /// <summary>True for ssh in a session terminal: its questions are asked in that terminal.</summary>
        public bool InTerminal { get; set; }

        /// <summary>The askpass program: this application (Program.Main hands askpass runs to <see cref="TryRun"/>).</summary>
        public static string Executable = Environment.ProcessPath;

        private readonly string session = Guid.NewGuid().ToString("N");
        private readonly NamedPipeServerStream pipe;
        private readonly PasswordTarget target;
        private int disposed;

        public SshAskPass(PasswordTarget target)
        {
            this.target = target;
            pipe = new NamedPipeServerStream(PipePrefix + session, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }

        public void SetEnvironment(Action<string, string> set)
        {
            set("SSH_ASKPASS", Executable);
            set("SSH_ASKPASS_REQUIRE", "force");
            set(SessionVariable, session);
            set(AccountVariable, target?.Account ?? "");
            set(TerminalVariable, InTerminal ? "1" : "0");
            set(DarkVariable, Dark ? "1" : "0");
        }

        public void Listen(int sshProcessId)
        {
            new Thread(() => Serve(sshProcessId)) { IsBackground = true, Name = "askpass" }.Start();
        }

        private void Serve(int sshProcessId)
        {
            using (pipe)
            {
                try
                {
                    while (Volatile.Read(ref disposed) == 0)
                    {
                        pipe.WaitForConnection();
                        if (OperatingSystem.IsWindows() && !IsSshChild(pipe.SafePipeHandle, sshProcessId))
                        {
                            pipe.Disconnect();
                            continue;
                        }
                        var password = SshPasswords.Read(target);
                        if (password == null) return;
                        try
                        {
                            pipe.Write(password, 0, password.Length);
                            pipe.WriteByte((byte)'\n');
                            pipe.Flush();
                            if (OperatingSystem.IsWindows()) pipe.WaitForPipeDrain();
                        }
                        finally { SshPasswords.Clear(password); }
                        return;
                    }
                }
                catch (IOException) { /* ssh ended or the client went away */ }
                // Linux and macOS: disposing the pipe while it waits ends the wait with a socket error.
                catch (System.Net.Sockets.SocketException) { }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) pipe.Dispose();
        }

        /// <summary>An askpass run: answers ssh and returns true; false when this process was not started as askpass.</summary>
        public static bool TryRun(string[] args, out int code)
        {
            code = 1;
            var session = Environment.GetEnvironmentVariable(SessionVariable);
            if (args.Length != 1 || !Guid.TryParseExact(session, "N", out _)) return false;

            string prompt = args[0], shown = prompt.Trim();
            var account = Environment.GetEnvironmentVariable(AccountVariable);
            // Windows OpenSSH can keep the hint of the previous askpass run, so the bare «Password:» counts too.
            bool password = !string.IsNullOrEmpty(account) && (shown == account + "'s password:" ||
                shown.Equals("(" + account + ") Password:", StringComparison.OrdinalIgnoreCase) ||
                shown.Equals("Password:", StringComparison.OrdinalIgnoreCase));
            if (password && TryReply(session))
            {
                code = 0;
                return true;
            }

            bool terminal = Environment.GetEnvironmentVariable(TerminalVariable) == "1";
            bool dark = Environment.GetEnvironmentVariable(DarkVariable) == "1";
            bool question = shown.EndsWith("?", StringComparison.Ordinal) || shown.Contains("(yes/no", StringComparison.Ordinal);
            // SSH_ASKPASS_PROMPT=none: a notice (touch the security key), nothing to answer.
            if (Environment.GetEnvironmentVariable("SSH_ASKPASS_PROMPT") == "none")
            {
                if (terminal) TerminalPrompt.Show(prompt);
                else Window?.Invoke(prompt, PromptKind.Notice, dark);
                code = 0;
                return true;
            }
            var answer = terminal ? TerminalPrompt.Ask(prompt, echo: question)
                : Window?.Invoke(prompt, question ? PromptKind.Question : PromptKind.Secret, dark);
            code = answer == null ? 1 : Reply(answer);
            return true;
        }

        private static bool TryReply(string session)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipePrefix + session, PipeDirection.In, PipeOptions.CurrentUserOnly);
                client.Connect(650);
                using var output = Console.OpenStandardOutput();
                var buffer = new byte[4096];
                try
                {
                    int count = client.Read(buffer, 0, buffer.Length);
                    if (count == 0) return false;
                    do output.Write(buffer, 0, count);
                    while ((count = client.Read(buffer, 0, buffer.Length)) != 0);
                    output.Flush();
                    return true;
                }
                finally { SshPasswords.Clear(buffer); }
            }
            catch (IOException) { return false; }
            catch (TimeoutException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static int Reply(string answer)
        {
            var bytes = SshPasswords.Encode(answer);
            try
            {
                using var output = Console.OpenStandardOutput();
                output.Write(bytes, 0, bytes.Length);
                output.WriteByte((byte)'\n');
                output.Flush();
                return 0;
            }
            catch (IOException) { return 1; }
            finally { SshPasswords.Clear(bytes); }
        }

        private static bool IsSshChild(SafePipeHandle pipeHandle, int sshProcessId)
        {
            if (!GetNamedPipeClientProcessId(pipeHandle, out uint id)) return false;
            try
            {
                using var process = Process.GetProcessById((int)id);
                return NtQueryInformationProcess(process.Handle, 0, out var info, Marshal.SizeOf<ProcessBasicInformation>(), IntPtr.Zero) == 0 &&
                    info.ParentId.ToInt64() == sshProcessId &&
                    string.Equals(process.MainModule?.FileName, Executable, StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (Win32Exception) { return false; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public IntPtr ExitStatus, Peb, Affinity, Priority, ProcessId, ParentId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr process, int informationClass, out ProcessBasicInformation info, int length, IntPtr returnLength);
    }
}

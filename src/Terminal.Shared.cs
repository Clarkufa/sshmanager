using System;
using System.IO;
using System.Text;

namespace SshManager
{
    /// <summary>The parts of <see cref="Terminal"/> the 2.0 core shares (app/RemoteManager.Core).</summary>
    internal static partial class Terminal
    {
        public static string SshDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

        /// <summary>Quotes one argument for a command line (CommandLineToArgvW rules; .NET parses
        /// ProcessStartInfo.Arguments the same way on Linux and macOS).</summary>
        public static string Quote(string argument)
        {
            var quoted = new StringBuilder().Append('"');
            int backslashes = 0;
            foreach (char ch in argument)
            {
                if (ch == '\\') { backslashes++; continue; }
                quoted.Append('\\', ch == '"' ? backslashes * 2 + 1 : backslashes);
                quoted.Append(ch);
                backslashes = 0;
            }
            return quoted.Append('\\', backslashes * 2).Append('"').ToString();
        }

        /// <summary>The system OpenSSH client: Windows' optional component, elsewhere ssh from PATH.</summary>
        public static string SshExecutable()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':'))
                {
                    if (folder.Length == 0) continue;
                    var candidate = Path.Combine(folder, "ssh");
                    if (File.Exists(candidate)) return candidate;
                }
                throw new IOException("Не найден клиент OpenSSH (ssh). Установите пакет openssh-client.");
            }
            var ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
            if (!File.Exists(ssh))
                throw new IOException("Установите компонент «Клиент OpenSSH» в дополнительных компонентах Windows.");
            return ssh;
        }
    }
}

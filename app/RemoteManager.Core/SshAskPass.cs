using System;

namespace SshManager
{
    /// <summary>
    /// Remote Manager 2.0 stand-in for the 1.x askpass (src/SshAskPass.cs: a Windows named pipe and a WinForms
    /// prompt). Same API, so the shared SFTP client and VNC tunnel compile unchanged; it passes no password yet, so
    /// ssh uses keys and the agent. The cross-platform askpass (Unix socket with peer check) comes with the SSH
    /// sessions in stage 4 of the plan.
    /// </summary>
    internal sealed class SshAskPass : IDisposable
    {
        public SshAskPass(PasswordTarget target) { }

        public void SetEnvironment(Action<string, string> set) { }

        public void Listen(int sshProcessId) { }

        public void Dispose() { }
    }
}

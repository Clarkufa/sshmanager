using System.Diagnostics;
using System.IO.Pipes;
using Microsoft.Win32;

namespace RemoteManager.Files;

/// <summary>
/// One Remote Manager per user, as in 1.x: a second start (Start menu, Dock, `ssh-manager`) shows the window of the
/// running one, also from the tray, and exits. Plus the check the 1.x MSI runs before installing
/// (`--msi-check-running PATH`: 1 while that program runs).
/// </summary>
internal static class SingleInstance
{
    // string.GetHashCode changes from run to run; the name must be the same for every copy of this user.
    private static readonly string Name = "rm-activate-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Environment.UserName)))[..12].ToLowerInvariant();

    /// <summary>True when another copy answered and was asked to show itself.</summary>
    public static bool ActivateExisting()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", Name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(400);
            client.WriteByte(1);
            client.Flush();
            return true;
        }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Listens for later starts; <paramref name="show"/> runs on a background thread.</summary>
    public static void Listen(Action show)
    {
        new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    server.WaitForConnection();
                    if (server.ReadByte() == 1) show();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException or ObjectDisposedException)
                {
                    Thread.Sleep(1000); // name taken by another copy or a transient error
                }
            }
        }) { IsBackground = true, Name = "single instance" }.Start();
    }

    /// <summary>The 1.x MSI custom action: 1 when SshManager.exe at <paramref name="destination"/> (or the installed
    /// one) is running, so Windows Installer asks to close it first.</summary>
    public static int CheckRunning(string destination)
    {
        if (!OperatingSystem.IsWindows()) return 0;
        string installed = null;
        try { using var settings = Registry.CurrentUser.OpenSubKey(@"Software\SshManager\Installer"); installed = settings?.GetValue("InstallPath") as string; }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException) { }
        bool running = false;
        foreach (var process in Process.GetProcessesByName("SshManager"))
        {
            using (process)
            {
                try
                {
                    string path = process.MainModule?.FileName;
                    if (string.Equals(path, destination, StringComparison.OrdinalIgnoreCase) || (installed != null && string.Equals(path, installed, StringComparison.OrdinalIgnoreCase)))
                        running = true;
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return running ? 1 : 0;
    }
}

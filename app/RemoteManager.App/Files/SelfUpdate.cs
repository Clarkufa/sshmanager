using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Update = RemoteManager.Files.GitHubUpdates.Update;

namespace RemoteManager.Files;

/// <summary>
/// Updates of Remote Manager 2.0 from the project's GitHub releases, with the 1.x rules and file names
/// (src/AppUpdates.cs, linux/ssh_manager/updates.py, macos/Sources/AppUpdates.swift):
/// <list type="bullet">
/// <item>Windows: SshManagerSetup.msi for an installed copy (msiexec over it), SshManager.exe for a portable one
/// (replaced in place); a copy of this program finishes the work after the app has closed.</item>
/// <item>Linux: SSH-Manager-Linux.deb / .rpm through pkexec apt-get / dnf for the packages (ssh-manager-desktop),
/// SSH-Manager-Linux.tar.gz for a folder of its own.</item>
/// <item>macOS: SSH-Manager-macOS.dmg; the «SSH Manager.app» inside (same bundle id, the release's version, a valid
/// signature) is swapped in atomically.</item>
/// </list>
/// Every file is checked against the SHA-256 digest GitHub publishes for it and is at most 64 MB. Only the
/// project's GitHub hosts are contacted; nothing about the user is sent.
/// </summary>
internal static class SelfUpdate
{
    public enum Kind { WindowsInstalled, WindowsPortable, LinuxDeb, LinuxRpm, LinuxFolder, MacBundle }

    /// <summary>How this copy was installed, which decides the file to download.</summary>
    public static Kind Installation
    {
        get
        {
            string exe = Environment.ProcessPath ?? "";
            if (OperatingSystem.IsWindows()) return IsMsiInstall(exe) ? Kind.WindowsInstalled : Kind.WindowsPortable;
            if (OperatingSystem.IsMacOS()) return Kind.MacBundle;
            string folder = Path.GetDirectoryName(exe) ?? "";
            return folder == "/usr/lib/ssh-manager" ? Kind.LinuxDeb : folder == "/usr/share/ssh-manager" ? Kind.LinuxRpm : Kind.LinuxFolder;
        }
    }

    public static string AssetName(Kind kind) => kind switch
    {
        Kind.WindowsInstalled => "SshManagerSetup.msi",
        Kind.WindowsPortable => "SshManager.exe",
        Kind.LinuxDeb => "SSH-Manager-Linux.deb",
        Kind.LinuxRpm => "SSH-Manager-Linux.rpm",
        Kind.LinuxFolder => "SSH-Manager-Linux.tar.gz",
        _ => "SSH-Manager-macOS.dmg",
    };

    private const long MaximumSize = 64L * 1024 * 1024;

    public static Task<Update> CheckAsync(string current, CancellationToken token) =>
        GitHubUpdates.CheckAsync(current, AssetName(Installation), MaximumSize, token);

    public static async Task<string> DownloadAsync(Update update, IProgress<int> progress, CancellationToken token)
    {
        string folder = Path.Combine(Path.GetTempPath(), "SSHManager-Updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string file = Path.Combine(folder, update.Asset);
        try
        {
            await GitHubUpdates.DownloadAsync(update, file, progress, token);
            return file;
        }
        catch
        {
            try { Directory.Delete(folder); } catch (IOException) { }
            throw;
        }
    }

    // --- install ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Installs a downloaded update. Windows hands over to a copy of this program (the running EXE cannot replace
    /// itself) and the app must then exit; elsewhere the new version is in place on return and is started by
    /// <see cref="Restart"/>.
    /// </summary>
    public static void Install(Update update, string file)
    {
        switch (Installation)
        {
            case Kind.WindowsInstalled:
            case Kind.WindowsPortable:
                ScheduleWindows(update, file);
                break;
            case Kind.LinuxDeb:
                CheckPackage("/usr/bin/dpkg-deb", new[] { "--showformat=${Package}\n${Version}", "--show", file }, new[] { "ssh-manager-desktop", PackageVersion(update.Version) });
                SystemInstall("/usr/bin/apt-get", file);
                break;
            case Kind.LinuxRpm:
                CheckPackage("/usr/bin/rpm", new[] { "--query", "--package", "--queryformat", "%{NAME}\n%{VERSION}", file }, new[] { "ssh-manager-desktop", PackageVersion(update.Version) });
                SystemInstall("/usr/bin/dnf", file);
                break;
            case Kind.LinuxFolder:
                ReplaceFolder(update, file);
                break;
            case Kind.MacBundle:
                ReplaceBundle(update, file);
                break;
        }
    }

    /// <summary>
    /// Starts the updated copy once this one has exited (not on Windows, where the helper does it). Started at once,
    /// the new copy found this one still running, asked it to show its window and quit, so the old version stayed.
    /// </summary>
    public static void Restart()
    {
        if (OperatingSystem.IsWindows()) return;
        string[] command = OperatingSystem.IsMacOS() && Bundle() is { } app ? new[] { "/usr/bin/open", "-n", app }
            : new[] { Installation is Kind.LinuxDeb or Kind.LinuxRpm ? "/usr/bin/ssh-manager" : Environment.ProcessPath! };
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("while kill -0 \"$1\" 2>/dev/null; do sleep 0.2; done; shift; exec \"$@\"");
        start.ArgumentList.Add("sh");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        foreach (var part in command) start.ArgumentList.Add(part);
        using (Process.Start(start)) { }
    }

    private static void Run(string program, IEnumerable<string> arguments, int seconds, out string output)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить " + program + ".");
        output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        if (!process.WaitForExit(seconds * 1000)) { process.Kill(); throw new IOException(Path.GetFileName(program) + " не ответил вовремя."); }
        if (process.ExitCode != 0) throw new IOException(Path.GetFileName(program) + " завершился с кодом " + process.ExitCode + ".");
    }

    /// <summary>The DEB/RPM spelling of a version: 2.0.0-beta.3 is packaged as 2.0.0~beta.3 (app/packaging/linux.sh).</summary>
    internal static string PackageVersion(string version) => version.Replace('-', '~');

    private static void CheckPackage(string tool, string[] arguments, string[] expected)
    {
        if (!File.Exists(tool)) throw new IOException("Не найден " + tool + ".");
        Run(tool, arguments, 15, out string output);
        if (!output.Split('\n', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(expected))
            throw new InvalidDataException("Загружен пакет другой программы или версии.");
    }

    private static void SystemInstall(string manager, string package)
    {
        if (!File.Exists(manager) || !File.Exists("/usr/bin/pkexec"))
            throw new IOException("Для установки из приложения нужны " + Path.GetFileName(manager) + " и pkexec. Пакет можно установить вручную: " + package);
        Run("/usr/bin/pkexec", new[] { "--disable-internal-agent", manager, "install", "-y", package }, 600, out _);
    }

    // Linux folder: ssh-manager-<version>/ from the archive replaces the folder of this program (renamed aside first).
    private static void ReplaceFolder(Update update, string archive)
    {
        string live = Path.GetDirectoryName(Environment.ProcessPath)!;
        string stage = Path.Combine(Path.GetDirectoryName(live)!, ".ssh-manager-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            Run("/bin/tar", new[] { "-xzf", archive, "-C", stage, "--no-same-owner" }, 120, out _);
            string fresh = Path.Combine(stage, "ssh-manager-" + update.Version);
            if (!File.Exists(Path.Combine(fresh, "ssh-manager")) || Directory.EnumerateFileSystemEntries(stage).Count() != 1)
                throw new InvalidDataException("Архив не содержит приложение нужной версии.");
            string previous = live + ".previous-" + Guid.NewGuid().ToString("N")[..8];
            Directory.Move(live, previous);
            try { Directory.Move(fresh, live); }
            catch { Directory.Move(previous, live); throw; }
            try { Directory.Delete(previous, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        finally { try { Directory.Delete(stage, true); } catch (IOException) { } }
    }

    // macOS: «SSH Manager.app» from the image, same bundle id and the release's version, signature verified,
    // then swapped with the installed bundle in one step (renamex_np RENAME_SWAP).
    private static string Bundle()
    {
        string exe = Environment.ProcessPath ?? "";
        string app = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(exe)!, "..", ".."));
        return app.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? app : null;
    }

    private static void ReplaceBundle(Update update, string image)
    {
        string live = Bundle() ?? throw new IOException("Приложение запущено не из папки .app; обновите его из DMG вручную.");
        string identity = PlistValue(live, "CFBundleIdentifier");
        string mount = Path.Combine(Path.GetDirectoryName(image)!, "volume");
        Directory.CreateDirectory(mount);
        Run("/usr/bin/hdiutil", new[] { "attach", "-readonly", "-nobrowse", "-noautoopen", "-mountpoint", mount, image }, 120, out _);
        try
        {
            string source = Path.Combine(mount, "SSH Manager.app");
            if (!Directory.Exists(source) || PlistValue(source, "CFBundleIdentifier") != identity || PlistValue(source, "CFBundleShortVersionString") != update.Version)
                throw new InvalidDataException("В образе нет приложения нужной версии.");
            string stage = Path.Combine(Path.GetDirectoryName(live)!, ".ssh-manager-update-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            string incoming = Path.Combine(stage, "SSH Manager.app");
            try
            {
                Run("/usr/bin/ditto", new[] { source, incoming }, 300, out _);
                Run("/usr/bin/codesign", new[] { "--verify", "--deep", "--strict", "--all-architectures", incoming }, 120, out _);
                if (renamex_np(live, incoming, 0x2) != 0) // RENAME_SWAP
                    throw new IOException("macOS не разрешил заменить приложение (" + Marshal.GetLastPInvokeError() + "). Разрешите Remote Manager управлять приложениями в «Конфиденциальность и безопасность» или обновите из DMG.");
            }
            finally { try { Directory.Delete(stage, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
        finally { try { Run("/usr/bin/hdiutil", new[] { "detach", mount }, 60, out _); } catch (IOException) { } }
    }

    private static string PlistValue(string bundle, string key)
    {
        Run("/usr/bin/plutil", new[] { "-extract", key, "raw", "-o", "-", Path.Combine(bundle, "Contents", "Info.plist") }, 15, out string value);
        return value.Trim();
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int renamex_np(string from, string to, uint flags);

    // --- Windows: the helper ----------------------------------------------------------------------------------

    private const string HelperName = "SshManagerUpdater.exe";

    private static bool IsMsiInstall(string exe)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var settings = Registry.CurrentUser.OpenSubKey(@"Software\SshManager\Installer");
            if (settings?.GetValue("Shortcut") == null) return false;
            string expected = settings.GetValue("InstallPath") as string ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SSH Manager", "SshManager.exe");
            return string.Equals(expected, exe, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException) { return false; }
    }

    private static void ScheduleWindows(Update update, string file)
    {
        string folder = Path.GetDirectoryName(file)!;
        string helper = Path.Combine(folder, HelperName);
        string exe = Environment.ProcessPath!;
        File.Copy(exe, helper);
        using var current = Process.GetCurrentProcess();
        bool desktop = false;
        try { using var settings = Registry.CurrentUser.OpenSubKey(@"Software\SshManager\Installer"); desktop = settings?.GetValue("DesktopShortcut") != null; }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException) { }
        var start = new ProcessStartInfo(helper) { UseShellExecute = false, WorkingDirectory = folder };
        foreach (var argument in new[] { "--apply-update", current.Id.ToString(), current.StartTime.ToFileTimeUtc().ToString(), exe, update.Version, update.Digest,
                     Installation == Kind.WindowsInstalled ? "msi" : "portable", desktop ? "desktop" : "default" })
            start.ArgumentList.Add(argument);
        using (Process.Start(start)) { }
    }

    /// <summary>`--apply-update` in the helper copy: waits for the app to close, installs, starts the new version.</summary>
    public static int Apply(string[] args)
    {
        string folder = Path.GetDirectoryName(Environment.ProcessPath)!;
        if (!OperatingSystem.IsWindows() || args.Length != 8 || Path.GetFileName(Environment.ProcessPath) != HelperName ||
            !int.TryParse(args[1], out int pid) || !long.TryParse(args[2], out long started) || (args[6] != "msi" && args[6] != "portable")) return 1;
        string destination = args[3], version = args[4], digest = args[5];
        bool installed = args[6] == "msi";
        try
        {
            WaitForApp(pid, started, destination);
            if (FileVersionInfo.GetVersionInfo(destination).ProductName != "SSH Manager")
                throw new IOException("Не удалось определить файл приложения для обновления.");
            string payload = Path.Combine(folder, installed ? "SshManagerSetup.msi" : "SshManager.exe");
            GitHubUpdates.Verify(payload, digest);
            if (installed)
            {
                var msi = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
                var setup = new ProcessStartInfo(msi, MsiArguments(payload, Path.GetDirectoryName(destination), args[7] == "desktop")) { UseShellExecute = false };
                using var process = Process.Start(setup)!;
                process.WaitForExit();
                if (process.ExitCode != 0 && process.ExitCode != 3010) throw new IOException("Windows Installer завершил обновление с кодом " + process.ExitCode + ".");
            }
            else
            {
                string ready = destination + "." + Guid.NewGuid().ToString("N") + ".update", backup = destination + ".bak";
                File.Copy(payload, ready);
                GitHubUpdates.Verify(ready, digest);
                for (int attempt = 0; ; attempt++)
                {
                    try { File.Replace(ready, destination, backup); break; }
                    catch (IOException) when (attempt < 10) { Thread.Sleep(300); }
                }
                try { File.Delete(backup); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            using (Process.Start(new ProcessStartInfo(destination) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(destination) })) { }
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            MessageBoxW(IntPtr.Zero, error.Message, "Обновление Remote Manager", 0x10);
            return 1;
        }
    }

    /// <summary>
    /// The msiexec command line. Properties must be written PROPERTY="value": with the whole argument quoted
    /// ("INSTALLDIR=C:\…\SSH Manager", which ArgumentList produces for a path with a space) msiexec only shows its help.
    /// </summary>
    internal static string MsiArguments(string package, string folder, bool desktop) =>
        "/i \"" + package + "\" /qb /norestart INSTALLDIR=\"" + folder.TrimEnd('\\') + "\"" + (desktop ? " DESKTOPSHORTCUT=1" : "");

    private static void WaitForApp(int pid, long started, string destination)
    {
        Process app;
        try { app = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (app)
        {
            try
            {
                if (app.HasExited || app.StartTime.ToFileTimeUtc() != started) return;
                if (!string.Equals(app.MainModule?.FileName, destination, StringComparison.OrdinalIgnoreCase)) throw new IOException("Путь запущенного приложения изменился.");
                if (!app.WaitForExit(30000)) throw new IOException("Remote Manager не закрылся. Повторите обновление.");
            }
            catch (InvalidOperationException) when (app.HasExited) { }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}

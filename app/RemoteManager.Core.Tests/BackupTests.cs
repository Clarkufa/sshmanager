using Xunit;

namespace SshManager.Tests;

/// <summary>
/// The shared 1.x backup code on every system: ~/.ssh/config and a key named by an absolute path go into the
/// archive (1.x only knew Windows drive paths, so on Linux and macOS config was left out), and a restore brings a
/// changed config back.
/// </summary>
public class BackupTests : IDisposable
{
    // Inside the user's home folder, as ~/.ssh is (the backup refuses links there; macOS temp is under the /var link).
    private readonly string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".rm-backup-test-" + Guid.NewGuid().ToString("N"));
    private string Ssh => Path.Combine(home, ".ssh");
    private string Tabs => Path.Combine(home, "settings", "tabs.xml");

    public BackupTests()
    {
        Directory.CreateDirectory(Ssh);
        Directory.CreateDirectory(Path.GetDirectoryName(Tabs)!);
        File.WriteAllText(Tabs, "<tabs />\n");
        string key = Path.Combine(home, "keys", "id_test");
        Directory.CreateDirectory(Path.GetDirectoryName(key)!);
        File.WriteAllText(key, "-----BEGIN OPENSSH PRIVATE KEY-----\ntest only\n-----END OPENSSH PRIVATE KEY-----\n");
        File.WriteAllText(Path.Combine(Ssh, "config"), "Host bench\n    HostName 127.0.0.1\n    IdentityFile \"" + key.Replace('\\', '/') + "\"\n");
    }

    public void Dispose() => Directory.Delete(home, true);

    [Fact]
    public void ConfigAndAbsoluteKeyAreInTheArchive()
    {
        var snapshot = new BackupSnapshot(Ssh, Tabs);
        Assert.True(snapshot.Files[BackupSnapshot.ConfigEntry].Length > 0, "config is missing from the backup");
        Assert.Equal(0, snapshot.OmittedCount);
        Assert.Contains(snapshot.Files.Keys, name => name.StartsWith(BackupSnapshot.KeyPrefix, StringComparison.Ordinal) ||
                                                    name.Contains("ssh-manager-files", StringComparison.Ordinal));
    }

    [Fact]
    public void RestoreBringsTheConfigBack()
    {
        string archive = Path.Combine(home, "copy.zip");
        BackupArchive.Write(archive, new BackupSnapshot(Ssh, Tabs).Files, null);
        File.WriteAllText(Path.Combine(Ssh, "config"), "Host other\n    HostName 10.0.0.1\n");
        using (var plan = new BackupRestore(BackupArchive.Read(archive, null), Ssh, Tabs))
        {
            Assert.True(plan.ChangeCount > 0);
            plan.Apply();
        }
        // The key path may point at the restored copy of the key; the host itself is back.
        string restored = File.ReadAllText(Path.Combine(Ssh, "config"));
        Assert.Contains("Host bench", restored);
        Assert.Contains("HostName 127.0.0.1", restored);
        Assert.DoesNotContain("Host other", restored);
    }
}

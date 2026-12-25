using Xunit;

namespace SshManager.Tests;

/// <summary>What else belongs to a saved server: host keys and imported key files (passwords: ServerDialogTests).</summary>
public class SavedServerTests
{
    private static readonly string[] Supported =
        ["ssh-ed25519-cert-v01@openssh.com", "ssh-ed25519", "ecdsa-sha2-nistp256", "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"];

    [Fact]
    public void TheSavedHostKeyTypeIsAskedForFirst()
    {
        Assert.Equal(["ecdsa-sha2-nistp256", "ssh-ed25519", "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"],
            KnownHostsFile.HostKeyOrder(Supported, ["ecdsa-sha2-nistp256"]));
        Assert.Equal(["rsa-sha2-512", "rsa-sha2-256", "ssh-rsa", "ssh-ed25519", "ecdsa-sha2-nistp256"],
            KnownHostsFile.HostKeyOrder(Supported, ["ssh-rsa"]));
        Assert.Equal(["ssh-ed25519", "ecdsa-sha2-nistp256", "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"],
            KnownHostsFile.HostKeyOrder(Supported, []));
    }

    [Fact]
    public void OnlyUnusedImportedKeysGoWithTheirServer()
    {
        string lone = new('a', 32), shared = new('b', 32);
        string folder = Path.Combine(Path.GetTempPath(), ".ssh");
        var removed = new[] { lone, shared, "../id_ed25519", "work" }.Select(name => new Identity("~/.ssh/mobile-keys/" + name))
            .Append(new Identity("~/.ssh/id_rsa"));
        var left = new ConfigDocument("Host other\n    IdentityFile ~/.ssh/mobile-keys/" + shared + "\n");
        Assert.Equal([Path.Combine(folder, "mobile-keys", lone)], KeyFiles.Orphaned(folder, "mobile-keys", removed, left));
    }
}

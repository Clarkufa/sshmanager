using System.Text;
using Xunit;

namespace SshManager.Tests;

/// <summary>The 2.0 stores find the passwords Remote Manager 1.x saved on each system.</summary>
public class CredentialStoreTests
{
    // Reference keys computed with linux/ssh_manager (auth.py Account.key, rdp.py and vnc.py `secret`).
    private const string LinuxSshKey = "EFD917A5258B62117193EFCACD6075DC442963859F7D871663E5F06966420806";
    private const string LinuxRdpKey = "A31E5080B386EF9FD0E0D82102824182715BBF51C96C1A203679CE25FD2F9DD5";
    private const string LinuxVncKey = "ED9A9516501A3463665D502C0DC893688C29C3DCFA46DEB88ACACF7ABFABC8A9";

    [Fact]
    public void LinuxNamesMatchVersionOne()
    {
        var target = PasswordTarget.From("web-prod", "10.0.4.21", "deploy", "22");
        Assert.Equal(LinuxSshKey, target.Id); // Windows and Linux 1.x share the SSH key
        Assert.Equal(LinuxSshKey, SecretServiceStore.Account("SSH Manager/" + target.Id));
        Assert.Equal(LinuxRdpKey, SecretServiceStore.Account(RdpPasswords.Name(new string('1', 32))));
        Assert.Equal(LinuxVncKey, SecretServiceStore.Account(VncPasswords.Name(new string('4', 32))));
    }

    [Fact]
    public void MacAccountsMatchVersionOne()
    {
        var target = PasswordTarget.From("Web-Prod", "10.0.4.21", "deploy", "");
        Assert.Equal("Web-Prod\n10.0.4.21\ndeploy\n22", MacKeychainStore.SshAccount(target));
        Assert.Equal("rdp\nabc", MacKeychainStore.Account(RdpPasswords.Name("abc")));
        Assert.Equal("vnc\nabc", MacKeychainStore.Account(VncPasswords.Name("abc")));
    }

    /// <summary>A real Keychain round trip under a test service (macOS only; elsewhere nothing to check).</summary>
    [Fact]
    public void MacKeychainRoundTrip()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var previous = MacKeychainStore.Service;
        MacKeychainStore.Service = "com.clarkufa.sshmanager.tests";
        var store = new MacKeychainStore();
        var name = "test\n" + Guid.NewGuid().ToString("N");
        try
        {
            store.Write(name, "tester", Encoding.UTF8.GetBytes("секрет-1"));
            Assert.Equal("секрет-1", Encoding.UTF8.GetString(store.Read(name)));
            store.Write(name, "tester", Encoding.UTF8.GetBytes("секрет-2"));
            Assert.Equal("секрет-2", Encoding.UTF8.GetString(store.Read(name)));
            store.Delete(name);
            Assert.Null(store.Read(name));
            store.Delete(name); // deleting again is not an error
        }
        finally
        {
            try { store.Delete(name); } catch (IOException) { }
            MacKeychainStore.Service = previous;
        }
    }
}

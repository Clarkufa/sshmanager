using System.Globalization;
using System.Text;
using Xunit;

namespace SshManager.Tests;

/// <summary>The shared 1.x logic behaves the same under .NET 10 on Windows, Linux and macOS.</summary>
public class SshConfigTests
{
    private const string Sample = "# comment\nHost web-prod\n    HostName 10.0.4.21\n    User deploy\n    Port 2222\n\nHost *.internal\n    User admin\n";

    [Fact]
    public void ReadsAliasesAndValues()
    {
        var connections = new ConfigDocument(Sample).Connections();
        var web = Assert.Single(connections);
        Assert.Equal("web-prod", web.Alias);
        Assert.Equal("10.0.4.21", web.Get("hostname"));
        Assert.Equal("deploy", web.Get("user"));
        Assert.Equal("2222", web.Get("port"));
    }

    [Fact]
    public void WritesTheFileBackUnchanged() => Assert.Equal(Sample, new ConfigDocument(Sample).ToString());

    [Theory]
    [InlineData("web-prod", true)]
    [InlineData("db.internal", true)]
    [InlineData("*.internal", false)]
    [InlineData("two words", false)]
    public void ChecksAliases(string alias, bool valid) => Assert.Equal(valid, ConfigDocument.IsAlias(alias));
}

public class GroupFileTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "rm-core-" + Guid.NewGuid().ToString("N"));

    public GroupFileTests() => Directory.CreateDirectory(folder);
    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void ReadsAndUpdatesTabsXml()
    {
        var path = Path.Combine(folder, "tabs.xml");
        File.WriteAllText(path, """
            <tabs theme="dark">
              <favorite key="ssh:web-prod"/>
              <tab id="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" name="Продакшн" color="blue"><host alias="web-prod"/></tab>
              <rdp id="11111111111111111111111111111111" name="Офисный ПК" host="10.1.2.3" port="3389" user="ivan" domain=""/>
              <vnc id="44444444444444444444444444444444" name="Сервер сборки" host="build.example.com" port="5901" user="" scale="fit" clipboard="1"/>
            </tabs>
            """);
        var file = new GroupFile(path);
        var groups = file.Load();
        Assert.True(groups.DarkTheme);
        var tab = Assert.Single(groups.Items);
        Assert.Equal("Продакшн", tab.Name);
        Assert.Contains("web-prod", tab.Aliases);
        Assert.Equal("Офисный ПК", Assert.Single(groups.Desktops).Name);
        Assert.Equal(5901, Assert.Single(groups.Vnc).Port);
        Assert.Contains("ssh:web-prod", groups.Favorites);

        file.Update(items => items.RecordRecent("ssh:web-prod"));
        Assert.Equal("ssh:web-prod", Assert.Single(new GroupFile(path).Load().Recent).Key);
    }
}

public class KnownHostsTests
{
    [Fact]
    public void NamesHostsLikeOpenSsh()
    {
        Assert.Equal("db.example.com", KnownHostsFile.HostName("db.example.com", 22));
        Assert.Equal("[db.example.com]:2222", KnownHostsFile.HostName("db.example.com", 2222));
    }

    [Fact]
    public void DescribesAnEntryWithItsFingerprint()
    {
        var entry = KnownHostsFile.Describe("web.example.com,192.168.10.21 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl");
        Assert.Equal("ssh-ed25519", entry.KeyType);
        Assert.Equal("web.example.com,192.168.10.21", entry.Hosts);
        Assert.StartsWith("SHA256:", entry.Fingerprint);
    }
}

public class BackupArchiveTests : IDisposable
{
    private readonly string file = Path.Combine(Path.GetTempPath(), "rm-core-" + Guid.NewGuid().ToString("N") + ".sshbackup");

    public void Dispose() { if (File.Exists(file)) File.Delete(file); }

    [Fact]
    public void ProtectedArchiveRoundTrips()
    {
        var files = new Dictionary<string, byte[]> { ["ssh/config"] = Encoding.UTF8.GetBytes("Host web\n"), ["app/tabs.xml"] = Encoding.UTF8.GetBytes("<tabs/>") };
        BackupArchive.Write(file, files, "пароль-архива");
        var read = BackupArchive.Read(file, "пароль-архива");
        Assert.Equal(files.Keys.OrderBy(key => key), read.Keys.OrderBy(key => key));
        Assert.Equal("Host web\n", Encoding.UTF8.GetString(read["ssh/config"]));
    }

    [Fact]
    public void WrongPasswordIsRejected()
    {
        BackupArchive.Write(file, new Dictionary<string, byte[]> { ["a"] = new byte[] { 1 } }, "first");
        Assert.ThrowsAny<Exception>(() => BackupArchive.Read(file, "second"));
    }
}

public class VncTests
{
    public VncTests() => CoreSetup.Initialize();

    [Fact]
    public void LegacyClipboardReadsUtf8AndTheRussianCodePage()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ru-RU");
            const string text = "Привет, мир";
            Assert.Equal(text, VncClipboard.DecodeLegacy(Encoding.UTF8.GetBytes(text)));
            Assert.Equal(text, VncClipboard.DecodeLegacy(Encoding.GetEncoding(1251).GetBytes(text)));
            Assert.Equal(text, Encoding.GetEncoding(1251).GetString(VncClipboard.EncodeLegacy(text)));
            Assert.Equal(new byte[] { 99, 97, 102, 233 }, VncClipboard.EncodeLegacy("caf\u00e9"));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void ChallengeResponseIsSixteenBytesAndDependsOnThePassword()
    {
        var challenge = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var first = VncClient.EncryptChallenge(challenge, "password");
        Assert.Equal(16, first.Length);
        Assert.Equal(first, VncClient.EncryptChallenge(challenge, "password"));
        Assert.NotEqual(first, VncClient.EncryptChallenge(challenge, "Password"));
    }
}

public class TerminalTests
{
    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\path\", "\"C:\\path\\\\\"")]
    public void QuotesArguments(string argument, string quoted) => Assert.Equal(quoted, Terminal.Quote(argument));
}

public class PasswordStoreTests
{
    private sealed class MemoryStore : ICredentialStore
    {
        public readonly Dictionary<string, (string User, byte[] Secret)> Items = new();
        public byte[] Read(string name) => Items.TryGetValue(name, out var item) ? (byte[])item.Secret.Clone() : null;
        public void Write(string name, string user, byte[] secret) => Items[name] = (user, (byte[])secret.Clone());
        public void Delete(string name) => Items.Remove(name);
    }

    [Fact]
    public void PasswordsGoThroughTheStoreWithTheirNames()
    {
        var previous = SshPasswords.Store;
        var previousName = SshPasswords.TargetName; // CoreSetup on macOS switches to Keychain accounts
        var store = new MemoryStore();
        try
        {
            SshPasswords.Store = store;
            SshPasswords.TargetName = target => "SSH Manager/" + target.Id;
            var target = PasswordTarget.From("web-prod", "10.0.4.21", "deploy", "22");
            SshPasswords.Set(target, SshPasswords.Encode("секрет"));
            Assert.Equal("SSH Manager/" + target.Id, Assert.Single(store.Items.Keys));
            Assert.Equal("deploy", store.Items.Single().Value.User);
            Assert.Equal("секрет", Encoding.UTF8.GetString(SshPasswords.Read(target)));
            Assert.True(SshPasswords.Exists(target));

            store.Items[store.Items.Keys.Single()] = ("deploy", new byte[] { 0x61, 0x0A, 0x62 }); // a newline: not a valid password
            Assert.Null(SshPasswords.Read(target));

            SshPasswords.Set(target, null);
            Assert.Empty(store.Items);
            Assert.Throws<ArgumentException>(() => SshPasswords.Encode("two\nlines"));
        }
        finally
        {
            SshPasswords.Store = previous;
            SshPasswords.TargetName = previousName;
        }
    }
}

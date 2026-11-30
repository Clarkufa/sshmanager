using Xunit;

namespace SshManager.Tests;

/// <summary>settings.json of Remote Manager 1.x for Linux becomes a tabs.xml that the shared GroupFile reads.</summary>
public class MigrationTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "rm-migrate-" + Guid.NewGuid().ToString("N"));

    public MigrationTests() => Directory.CreateDirectory(folder);
    public void Dispose() => Directory.Delete(folder, true);

    // Shaped like linux/ssh_manager/config.py writes it (test values only).
    private const string Settings = """
        {
          "groups": [{"id": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "name": "Продакшн", "color": "#2563EB"},
                     {"id": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "name": "Тестовые", "color": ""}],
          "members": {"web-prod": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "db-main": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "stage": ""},
          "default": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "dark": false,
          "sort": {"ssh:": "name", "rdp:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb": "address_desc", "vnc:": "original"},
          "favorites": ["ssh:web-prod", "rdp:11111111111111111111111111111111"],
          "recent": [{"key": "ssh:db-main", "at": 1764000000}],
          "snippets": [{"name": "Свободное место", "command": "df -h"}],
          "collapsed": ["recent", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"],
          "preferences": {"terminal_font": "JetBrains Mono", "terminal_size": 13, "scrollback": 5000, "default_user": "deploy",
                          "default_port": "2222", "auto_reconnect": true, "close_to_tray": false, "check_updates": true},
          "desktops": [{"id": "11111111111111111111111111111111", "name": "Офисный ПК", "host": "10.1.2.3", "port": 3389, "user": "ivan",
                        "domain": "CORP", "group": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "width": 1600, "height": 900, "clipboard": true,
                        "fullscreen": false, "drives": ["/home/ivan/Документы"], "printers": true, "multimon": false,
                        "gateway": "gw.example.com", "gateway_user": "ivan"}],
          "vnc": [{"id": "44444444444444444444444444444444", "name": "Сервер сборки", "host": "build.example.com", "port": 5901, "user": "",
                   "group": "", "scale": "native", "view_only": true, "clipboard": false, "fullscreen": false, "via": "web-prod", "files_via": ""}]
        }
        """;

    [Fact]
    public void ConvertsEverythingTheSharedReaderUnderstands()
    {
        string settings = Path.Combine(folder, "settings.json"), tabs = Path.Combine(folder, "tabs.xml");
        File.WriteAllText(settings, Settings);
        Assert.True(LinuxSettingsMigration.MigrateIfNeeded(settings, tabs));
        Assert.False(LinuxSettingsMigration.MigrateIfNeeded(settings, tabs)); // only once
        Assert.True(File.Exists(settings)); // 1.x keeps its file

        var groups = new GroupFile(tabs).Load();
        Assert.False(groups.DarkTheme);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", groups.StartupTabId);
        Assert.Equal(2, groups.Items.Count);
        var production = groups.Items[0];
        Assert.Equal("Продакшн", production.Name);
        Assert.Equal("blue", production.ColorId);
        Assert.Equal(new[] { "db-main", "web-prod" }, production.Aliases.OrderBy(alias => alias));
        Assert.Equal(ServerSort.Name, groups.SshSort);
        Assert.Equal(ServerSort.AddressDescending, groups.Items[1].RdpSort);
        Assert.Equal(ServerSort.Original, groups.VncSort);
        Assert.Equal(new[] { "ssh:web-prod", "rdp:11111111111111111111111111111111" }, groups.Favorites);
        Assert.Equal("ssh:db-main", Assert.Single(groups.Recent).Key);
        Assert.Equal("df -h", Assert.Single(groups.Snippets).Command);
        Assert.Contains("recent", groups.Collapsed);
        Assert.Equal("JetBrains Mono", groups.Preferences.TerminalFont);
        Assert.Equal(13, groups.Preferences.TerminalSize);
        Assert.True(groups.Preferences.AutoReconnect);
        Assert.False(groups.Preferences.CloseToTray);

        var rdp = Assert.Single(groups.Desktops);
        Assert.Equal(("Офисный ПК", "CORP", 1600, 900, true), (rdp.Name, rdp.Domain, rdp.Width, rdp.Height, rdp.Clipboard));
        Assert.Equal("gw.example.com", rdp.Options.Gateway);
        Assert.True(rdp.Options.Printers);
        if (Path.DirectorySeparatorChar == '/') Assert.Equal(new[] { "/home/ivan/Документы" }, rdp.Options.Drives); // Unix folders only on Unix

        var vnc = Assert.Single(groups.Vnc);
        Assert.Equal(("Сервер сборки", 5901, "native", true, false, "web-prod"), (vnc.Name, vnc.Port, vnc.Scale, vnc.ViewOnly, vnc.Clipboard, vnc.Via));
    }
}

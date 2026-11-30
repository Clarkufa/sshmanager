using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;

namespace SshManager
{
    /// <summary>Where Remote Manager 2.0 keeps its settings: the folders 1.x used on each system.</summary>
    internal static class AppPaths
    {
        public static string SettingsFolder
        {
            get
            {
                if (OperatingSystem.IsWindows())
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SSH Manager");
                if (OperatingSystem.IsMacOS())
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "SSH Manager");
                var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                if (string.IsNullOrEmpty(config)) config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
                return Path.Combine(config, "ssh-manager");
            }
        }

        public static string TabsFile => Path.Combine(SettingsFolder, "tabs.xml");
        /// <summary>Remote Manager 1.x for Linux (linux/ssh_manager/config.py).</summary>
        public static string LinuxSettingsFile => Path.Combine(SettingsFolder, "settings.json");
    }

    /// <summary>
    /// Remote Manager 1.x for Linux kept tabs, RDP and VNC profiles, favourites and settings in settings.json;
    /// 2.0 uses tabs.xml like Windows and macOS. Converted once, when tabs.xml does not exist yet; settings.json is
    /// left as it is, so 1.x keeps working. Passwords need no conversion (see SecretServiceStore).
    /// </summary>
    internal static class LinuxSettingsMigration
    {
        private static readonly Dictionary<string, string> Colors = new(StringComparer.OrdinalIgnoreCase)
        {
            ["#2563EB"] = "blue", ["#20804E"] = "green", ["#0E7B82"] = "teal", ["#B36306"] = "amber",
            ["#C52E49"] = "red", ["#7E4CC8"] = "purple", ["#64748B"] = "gray"
        };
        private static readonly Dictionary<string, string> Orders = new()
        {
            ["name"] = "Name", ["name_desc"] = "NameDescending", ["address"] = "Address", ["address_desc"] = "AddressDescending"
        };

        /// <summary>Writes tabs.xml from settings.json when there is no tabs.xml yet. True when it did.</summary>
        public static bool MigrateIfNeeded(string settingsJson, string tabsXml)
        {
            if (File.Exists(tabsXml) || !File.Exists(settingsJson)) return false;
            var document = ToTabsXml(File.ReadAllText(settingsJson));
            Directory.CreateDirectory(Path.GetDirectoryName(tabsXml));
            var temp = tabsXml + "." + Guid.NewGuid().ToString("N") + ".tmp";
            document.Save(temp);
            File.Move(temp, tabsXml);
            return true;
        }

        public static XDocument ToTabsXml(string json)
        {
            using var parsed = JsonDocument.Parse(json);
            var root = parsed.RootElement;
            var tabs = new XElement("tabs");
            var invariant = CultureInfo.InvariantCulture;

            string defaultTab = Text(root, "default");
            if (defaultTab.Length > 0) tabs.Add(new XAttribute("startupTab", defaultTab));
            if (Bool(root, "dark")) tabs.Add(new XAttribute("theme", "dark"));

            // Sorting: "ssh:<tab id>" → sshSort on that tab, "ssh:" → on the root.
            var sorts = new Dictionary<string, List<XAttribute>>();
            if (root.TryGetProperty("sort", out var sort) && sort.ValueKind == JsonValueKind.Object)
                foreach (var item in sort.EnumerateObject())
                {
                    int colon = item.Name.IndexOf(':');
                    if (colon < 0 || item.Value.ValueKind != JsonValueKind.String || !Orders.TryGetValue(item.Value.GetString(), out var order)) continue;
                    string protocol = item.Name.Substring(0, colon), tab = item.Name.Substring(colon + 1);
                    if (protocol != "ssh" && protocol != "rdp" && protocol != "vnc") continue;
                    if (!sorts.TryGetValue(tab, out var list)) sorts[tab] = list = new List<XAttribute>();
                    list.Add(new XAttribute(protocol + "Sort", order));
                }
            if (sorts.TryGetValue("", out var rootSorts)) tabs.Add(rootSorts);

            var collapsed = Strings(root, "collapsed").ToList();
            if (collapsed.Count > 0) tabs.Add(new XAttribute("collapsed", string.Join(" ", collapsed)));

            if (root.TryGetProperty("preferences", out var preferences) && preferences.ValueKind == JsonValueKind.Object)
            {
                string font = Text(preferences, "terminal_font");
                if (font.Length > 0) tabs.Add(new XAttribute("terminalFont", font));
                tabs.Add(new XAttribute("terminalSize", Number(preferences, "terminal_size", 11).ToString(invariant)));
                tabs.Add(new XAttribute("scrollback", Number(preferences, "scrollback", 3000).ToString(invariant)));
                string user = Text(preferences, "default_user"), port = Text(preferences, "default_port");
                if (user.Length > 0) tabs.Add(new XAttribute("defaultUser", user));
                if (port.Length > 0) tabs.Add(new XAttribute("defaultPort", port));
                tabs.Add(new XAttribute("autoReconnect", Bool(preferences, "auto_reconnect") ? "1" : "0"));
                tabs.Add(new XAttribute("closeToTray", Bool(preferences, "close_to_tray", true) ? "1" : "0"));
                tabs.Add(new XAttribute("checkUpdates", Bool(preferences, "check_updates", true) ? "1" : "0"));
            }

            foreach (var key in Strings(root, "favorites")) tabs.Add(new XElement("favorite", new XAttribute("key", key)));
            foreach (var entry in Array(root, "recent"))
                if (entry.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String &&
                    entry.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Number)
                    tabs.Add(new XElement("recent", new XAttribute("key", key.GetString()),
                        new XAttribute("at", ((long)at.GetDouble()).ToString(invariant))));
            foreach (var snippet in Array(root, "snippets"))
                tabs.Add(new XElement("snippet", new XAttribute("name", Text(snippet, "name")), new XAttribute("command", Text(snippet, "command"))));

            // Tabs and their SSH members (members: alias → tab id).
            var members = new Dictionary<string, List<string>>();
            if (root.TryGetProperty("members", out var memberMap) && memberMap.ValueKind == JsonValueKind.Object)
                foreach (var member in memberMap.EnumerateObject())
                    if (member.Value.ValueKind == JsonValueKind.String && member.Value.GetString().Length > 0)
                    {
                        if (!members.TryGetValue(member.Value.GetString(), out var aliases)) members[member.Value.GetString()] = aliases = new List<string>();
                        aliases.Add(member.Name);
                    }
            foreach (var group in Array(root, "groups"))
            {
                string id = Text(group, "id");
                var tab = new XElement("tab", new XAttribute("id", id), new XAttribute("name", Text(group, "name")));
                if (Colors.TryGetValue(Text(group, "color"), out var color)) tab.Add(new XAttribute("color", color));
                if (sorts.TryGetValue(id, out var tabSorts)) tab.Add(tabSorts);
                if (members.TryGetValue(id, out var aliases))
                    foreach (var alias in aliases.OrderBy(alias => alias, StringComparer.OrdinalIgnoreCase))
                        tab.Add(new XElement("host", new XAttribute("alias", alias)));
                tabs.Add(tab);
            }

            foreach (var desktop in Array(root, "desktops"))
            {
                var rdp = new XElement("rdp", new XAttribute("id", Text(desktop, "id")), new XAttribute("name", Text(desktop, "name")),
                    new XAttribute("host", Text(desktop, "host")), new XAttribute("port", Number(desktop, "port", 3389)),
                    new XAttribute("user", Text(desktop, "user")), new XAttribute("domain", Text(desktop, "domain")));
                Optional(rdp, "group", Text(desktop, "group"));
                if (Number(desktop, "width", 0) > 0) rdp.Add(new XAttribute("width", Number(desktop, "width", 0)));
                if (Number(desktop, "height", 0) > 0) rdp.Add(new XAttribute("height", Number(desktop, "height", 0)));
                if (Bool(desktop, "clipboard")) rdp.Add(new XAttribute("clipboard", 1));
                if (Bool(desktop, "fullscreen")) rdp.Add(new XAttribute("fullScreen", 1));
                var drives = Strings(desktop, "drives").ToList();
                if (drives.Count > 0) rdp.Add(new XAttribute("drives", string.Join(";", drives)));
                if (Bool(desktop, "printers")) rdp.Add(new XAttribute("printers", 1));
                if (Bool(desktop, "multimon")) rdp.Add(new XAttribute("multimon", 1));
                Optional(rdp, "gateway", Text(desktop, "gateway"));
                Optional(rdp, "gatewayUser", Text(desktop, "gateway_user"));
                tabs.Add(rdp);
            }

            foreach (var profile in Array(root, "vnc"))
            {
                var vnc = new XElement("vnc", new XAttribute("id", Text(profile, "id")), new XAttribute("name", Text(profile, "name")),
                    new XAttribute("host", Text(profile, "host")), new XAttribute("port", Number(profile, "port", 5900)),
                    new XAttribute("user", Text(profile, "user")));
                Optional(vnc, "group", Text(profile, "group"));
                vnc.Add(new XAttribute("scale", Text(profile, "scale") == "native" ? "native" : "fit"));
                if (Bool(profile, "view_only")) vnc.Add(new XAttribute("viewOnly", 1));
                vnc.Add(new XAttribute("clipboard", Bool(profile, "clipboard", true) ? 1 : 0));
                if (Bool(profile, "fullscreen")) vnc.Add(new XAttribute("fullScreen", 1));
                Optional(vnc, "via", Text(profile, "via"));
                Optional(vnc, "filesVia", Text(profile, "files_via"));
                tabs.Add(vnc);
            }
            return new XDocument(tabs);
        }

        private static void Optional(XElement element, string name, string value)
        {
            if (value.Length > 0) element.Add(new XAttribute(name, value));
        }

        private static string Text(JsonElement node, string name) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "";

        private static bool Bool(JsonElement node, string name, bool fallback = false) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) &&
            (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) ? value.GetBoolean() : fallback;

        private static int Number(JsonElement node, string name, int fallback) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int number) ? number : fallback;

        private static IEnumerable<JsonElement> Array(JsonElement node, string name) =>
            node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).ToList()
                : Enumerable.Empty<JsonElement>();

        private static IEnumerable<string> Strings(JsonElement node, string name) =>
            node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()).ToList()
                : Enumerable.Empty<string>();
    }
}

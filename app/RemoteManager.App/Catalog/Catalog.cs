using SshManager;

namespace RemoteManager.Catalog;

internal enum ServerKind { Ssh, Rdp, Vnc }

internal enum ServerState { Unknown, Online, Offline }

/// <summary>One server of the «Серверы» column and the start page, whatever its protocol.</summary>
internal sealed class ServerItem
{
    public string Key, Name, Host, User, TabId;
    public int Port;
    public ServerKind Kind;
    public bool Favorite;
    /// <summary>Unix seconds of the last connection (from «Недавние»), 0 if none.</summary>
    public long LastUsed;
    /// <summary>False when a TCP check says nothing (ProxyJump, a pattern host): shown «не проверен».</summary>
    public bool Probe = true;
    public ServerState State;
    public int LatencyMs;
    public Connection Ssh;
    public RdpProfile Rdp;
    public VncProfile Vnc;

    /// <summary>Raised on the UI thread when the status changed.</summary>
    public event Action Changed;
    public void RaiseChanged() => Changed?.Invoke();

    public string KindLabel => Kind switch { ServerKind.Rdp => "RDP", ServerKind.Vnc => "VNC", _ => "SSH" };

    public string Address
    {
        get
        {
            var host = Host.Contains(':') ? "[" + Host + "]" : Host;
            var prefix = string.IsNullOrEmpty(User) ? "" : User + "@";
            int standard = Kind switch { ServerKind.Rdp => 3389, ServerKind.Vnc => 5900, _ => 22 };
            return prefix + host + (Port == standard && Kind == ServerKind.Ssh ? "" : ":" + Port);
        }
    }

    public string StatusText => !Probe ? "не проверен" : State switch
    {
        ServerState.Online => LatencyMs > 0 ? $"в сети · {LatencyMs} мс" : "в сети",
        ServerState.Offline => "недоступен",
        _ => "не проверен"
    };

    public string LastText
    {
        get
        {
            if (State == ServerState.Offline && Probe) return "Нет ответа на порт " + Port;
            if (Ssh != null && !string.IsNullOrEmpty(Ssh.Get("proxyjump"))) return "Через сервер " + Ssh.Get("proxyjump");
            if (Vnc != null && Vnc.Via.Length > 0) return "Через SSH-сервер " + Vnc.Via;
            if (LastUsed == 0) return "Ещё не подключались";
            var when = DateTimeOffset.FromUnixTimeSeconds(LastUsed).ToLocalTime();
            var days = (DateTime.Today - when.Date).Days;
            return "Подключались " + (days == 0 ? "сегодня, " + when.ToString("HH:mm") : days == 1 ? "вчера, " + when.ToString("HH:mm")
                : days < 7 ? days + Days(days) + " назад" : when.ToString("dd.MM.yy"));
        }
    }

    private static string Days(int n) => n % 10 == 1 && n % 100 != 11 ? " день" : n % 10 is >= 2 and <= 4 && (n % 100 < 10 || n % 100 >= 20) ? " дня" : " дней";
}

/// <summary>A group of the «Серверы» column: «Недавние», «Избранное», a tab or «Без вкладки».</summary>
internal sealed record ServerSection(string Key, string Title, string ColorId, IReadOnlyList<ServerItem> Items);

/// <summary>Servers from ~/.ssh/config and tabs.xml through the shared core (docs/ui-spec.md §2.2).</summary>
internal sealed class ServerCatalog
{
    public readonly string SshDirectory, TabsFile;
    public List<ServerItem> Servers { get; private set; } = new();
    public Groups Groups { get; private set; } = new();
    /// <summary>Why the SSH config could not be read, or null.</summary>
    public string Problem { get; private set; }

    public ServerCatalog(string sshDirectory, string tabsFile)
    {
        SshDirectory = sshDirectory;
        TabsFile = tabsFile;
    }

    public string ConfigPath => Path.Combine(SshDirectory, "config");

    public void Load()
    {
        Problem = null;
        try { Groups = new GroupFile(TabsFile).Load(); }
        catch (Exception error) when (Theme.IsFileError(error) || error is System.Xml.XmlException) { Groups = new Groups(); Problem = error.Message; }
        var recent = Groups.Recent.GroupBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Max(entry => entry.At), StringComparer.OrdinalIgnoreCase);
        var servers = new List<ServerItem>();

        IList<Connection> connections = Array.Empty<Connection>();
        try { connections = new ConfigFile(ConfigPath).Load().Connections(); }
        catch (Exception error) when (Theme.IsFileError(error) || error is ArgumentException) { Problem = error.Message; }
        foreach (var connection in connections)
        {
            string host = connection.Get("hostname"), port = connection.Get("port");
            var item = new ServerItem
            {
                Kind = ServerKind.Ssh, Ssh = connection, Key = Groups.Key(connection.Alias), Name = connection.Alias,
                Host = host.Length > 0 ? host : connection.Alias, User = connection.Get("user"),
                Port = int.TryParse(port, out int number) ? number : 22,
                TabId = Groups.Items.FirstOrDefault(group => group.Aliases.Contains(connection.Alias))?.Id
            };
            item.Probe = connection.Get("proxyjump").Length == 0 && item.Host.IndexOfAny(new[] { '%', '*', '?' }) < 0;
            servers.Add(item);
        }
        foreach (var rdp in Groups.Desktops)
            servers.Add(new ServerItem { Kind = ServerKind.Rdp, Rdp = rdp, Key = Groups.Key(rdp), Name = rdp.Name, Host = rdp.Host, Port = rdp.Port, User = rdp.User, TabId = rdp.GroupId });
        foreach (var vnc in Groups.Vnc)
            servers.Add(new ServerItem { Kind = ServerKind.Vnc, Vnc = vnc, Key = Groups.Key(vnc), Name = vnc.Name, Host = vnc.Host, Port = vnc.Port, User = vnc.User, TabId = vnc.GroupId, Probe = vnc.Via.Length == 0 });
        foreach (var item in servers)
        {
            item.Favorite = Groups.IsFavorite(item.Key);
            if (recent.TryGetValue(item.Key, out long at)) item.LastUsed = at;
        }
        Servers = servers;
    }

    /// <summary>The column's groups for a protocol (null: all) and a search; a search gives one flat list.</summary>
    public IReadOnlyList<ServerSection> Sections(ServerKind? kind, string search)
    {
        var visible = Servers.Where(item => kind == null || item.Kind == kind).ToList();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var words = search.Trim();
            var found = visible.Where(item => item.Name.Contains(words, StringComparison.OrdinalIgnoreCase) || item.Address.Contains(words, StringComparison.OrdinalIgnoreCase) ||
                (Groups.Find(item.TabId)?.Name ?? "").Contains(words, StringComparison.OrdinalIgnoreCase)).ToList();
            return new[] { new ServerSection("search", "Найдено: " + found.Count, null, found) };
        }
        var sections = new List<ServerSection>();
        var recent = visible.Where(item => item.LastUsed > 0).OrderByDescending(item => item.LastUsed).Take(5).ToList();
        if (recent.Count > 0) sections.Add(new ServerSection(Groups.RecentSection, "Недавние", null, recent));
        var favorites = visible.Where(item => item.Favorite).ToList();
        if (favorites.Count > 0) sections.Add(new ServerSection(Groups.FavoritesSection, "Избранное", "favorite", favorites));
        foreach (var group in Groups.Items)
        {
            var members = visible.Where(item => item.TabId == group.Id).ToList();
            if (members.Count > 0) sections.Add(new ServerSection(group.Id, group.Name, group.ColorId, members));
        }
        var rest = visible.Where(item => item.TabId == null || Groups.Find(item.TabId) == null).ToList();
        if (rest.Count > 0) sections.Add(new ServerSection(Groups.UngroupedSection, Groups.Items.Count == 0 ? "Все серверы" : "Без вкладки", null, rest));
        return sections;
    }

    public void SetFolded(string key, bool folded)
    {
        try
        {
            Groups = new GroupFile(TabsFile).Update(groups =>
            {
                if (folded) groups.Collapsed.Add(key); else groups.Collapsed.Remove(key);
            });
        }
        catch (Exception error) when (Theme.IsFileError(error)) { Problem = error.Message; }
    }

    public void RecordRecent(ServerItem item)
    {
        try { Groups = new GroupFile(TabsFile).Update(groups => groups.RecordRecent(item.Key)); }
        catch (Exception error) when (Theme.IsFileError(error)) { return; }
        item.LastUsed = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }
}

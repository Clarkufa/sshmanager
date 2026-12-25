using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using RemoteManager.Catalog;
using SshManager;

namespace RemoteManager.Ui;

/// <summary>
/// «Новый сервер» and the server profile (mockup «Окно профиля», docs/ui-spec.md §2.0): one window for SSH, RDP and
/// VNC. SSH servers are written to ~/.ssh/config through the 1.x ConfigDocument (comments and order untouched),
/// RDP and VNC profiles to tabs.xml, passwords to the system store under the 1.x names.
/// </summary>
internal sealed class ServerDialog : Dialog
{
    private readonly ServerCatalog catalog;
    private readonly ServerItem editing;
    private readonly List<Button> kinds = new();
    private readonly List<string> tabIds = new() { null };
    private readonly List<string> sshAliases;
    private ServerKind kind;

    private readonly TextBox name = Input(), host = Input(), port = Input(), user = Input(), domain = Input();
    // Drop-down lists as in 1.x: the keys found in ~/.ssh (or a file), the other SSH servers to jump through.
    private readonly PickerBox key = new(), jump = new();
    private readonly ForwardList forwards = new();
    private readonly TextBox password = Input().With(box => box.PasswordChar = '•');
    private readonly SelectBox tab, via;

    public ServerDialog(Window owner, ServerCatalog catalog, ServerItem editing = null, ServerKind kind = ServerKind.Ssh) : base(owner, 560)
    {
        this.catalog = catalog;
        this.editing = editing;
        this.kind = editing?.Kind ?? kind;
        var groups = catalog.Groups;
        tabIds.AddRange(groups.Items.Select(group => group.Id));
        tab = Choice(new[] { "Без вкладки" }.Concat(groups.Items.Select(group => group.Name)), tabIds.IndexOf(editing?.TabId));
        sshAliases = catalog.Servers.Where(item => item.Kind == ServerKind.Ssh).Select(item => item.Name).ToList();
        via = Choice(new[] { "Напрямую" }.Concat(sshAliases), editing?.Vnc is { Via.Length: > 0 } vnc ? sshAliases.IndexOf(vnc.Via) + 1 : 0);
        key.Choice("Без ключа (пароль или ssh-agent)", "");
        try { foreach (var found in KeyFiles.Find(catalog.SshDirectory)) key.Choice(found, found); }
        catch (Exception error) when (SshManager.Theme.IsFileError(error)) { }
        key.Action("Выбрать файл…", ChooseKeyFile);
        key.Value = "";
        jump.Choice("Напрямую", "");
        foreach (var alias in sshAliases.Where(alias => alias != editing?.Name)) jump.Choice(alias, alias);
        jump.Action("Другой адрес…", () => AskDialog.Input(this, "Переход через сервер", "Псевдоним или user@host:port; несколько — через запятую.", jump.Value, "Выбрать"));
        jump.Value = "";
        Fill();

        var buttons = new List<Button>();
        if (editing != null)
        {
            var delete = new Button { Content = "Удалить", Classes = { "outline" }, Height = 34, Padding = new Thickness(14, 0) };
            delete.Click += (_, _) =>
            {
                // Two clicks: the first asks, the second deletes (no extra window over the dialog).
                if (delete.Tag == null) { delete.Tag = true; delete.Content = "Удалить без возврата?"; delete.Foreground = UiKit.Offline; return; }
                try { Delete(); Saved = true; Close(); }
                catch (Exception problem) when (problem is InvalidOperationException or IOException or UnauthorizedAccessException) { ShowError(problem.Message); }
            };
            buttons.Add(delete);
        }
        SetButtons(editing == null ? "Добавить" : "Сохранить", buttons.ToArray());
        Build();
        Opened += (_, _) => name.Focus();
    }

    private void Fill()
    {
        if (editing == null)
        {
            user.Text = catalog.Groups.Preferences.DefaultUser;
            return;
        }
        name.Text = editing.Name;
        host.Text = editing.Host;
        user.Text = editing.User;
        switch (editing.Kind)
        {
            case ServerKind.Ssh:
                var ssh = editing.Ssh;
                port.Text = ssh.Get("port");
                key.Value = ssh.Keys.FirstOrDefault()?.Value ?? "";
                jump.Value = ssh.Get("proxyjump");
                forwards.Show(ssh.Forwards);
                break;
            case ServerKind.Rdp:
                port.Text = editing.Rdp.Port.ToString();
                domain.Text = editing.Rdp.Domain;
                break;
            case ServerKind.Vnc:
                port.Text = editing.Vnc.Port.ToString();
                break;
        }
    }

    private void Build()
    {
        string label = kind switch { ServerKind.Rdp => "RDP", ServerKind.Vnc => "VNC", _ => "SSH" };
        SetHeading(editing == null ? "Новый сервер" : editing.Name,
            editing == null ? "Сервер появится в колонке «Серверы» и на стартовой странице."
            : kind == ServerKind.Ssh ? "SSH-сервер из " + catalog.ConfigPath : label + "-подключение");

        var form = new StackPanel { Spacing = 14 };
        if (editing == null) form.Children.Add(KindSwitch());
        form.Children.Add(Field(kind == ServerKind.Ssh ? "Псевдоним" : "Название", name,
            kind == ServerKind.Ssh ? "Имя для команды ssh и строки Host в ~/.ssh/config." : null));
        name.Watermark = kind == ServerKind.Ssh ? "web-prod" : "Офисный компьютер";
        host.Watermark = kind == ServerKind.Ssh ? "10.0.4.21 или server.example.com" : "Адрес компьютера";
        port.Watermark = kind switch { ServerKind.Rdp => "3389", ServerKind.Vnc => "5900", _ => "22" };
        form.Children.Add(Row("*,110", Field("Адрес", host), Field("Порт", port)));
        if (kind == ServerKind.Rdp) form.Children.Add(Row("*,*", Field("Пользователь", user), Field("Домен", domain)));
        else form.Children.Add(Field("Пользователь", user));
        bool stored = editing != null && HasPassword();
        password.Watermark = stored ? "Сохранён — оставьте пустым, чтобы не менять" : "Не сохранять";
        form.Children.Add(Field("Пароль", password, kind == ServerKind.Ssh ? "Хранится в системном хранилище паролей, не в config." : null));
        if (kind == ServerKind.Ssh)
        {
            form.Children.Add(Field("Ключ", key));
            form.Children.Add(Field("Переход через (ProxyJump)", jump));
            form.Children.Add(Field("Пробросы портов", forwards, "Локальный: 8080 localhost:80 · обратный: 9000 localhost:9000 · SOCKS: 1080."));
        }
        if (kind == ServerKind.Vnc) form.Children.Add(Field("Через SSH-сервер", via, "Подключение пойдёт через SSH-туннель к выбранному серверу."));
        form.Children.Add(Field("Вкладка", tab));
        SetBody(form);
    }

    private Control KindSwitch()
    {
        kinds.Clear();
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 2 };
        int column = 0;
        foreach (var (label, value) in new[] { ("SSH", ServerKind.Ssh), ("RDP", ServerKind.Rdp), ("VNC", ServerKind.Vnc) })
        {
            var button = new Button { Content = label, Classes = { "segment" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Classes.Set("selected", value == kind);
            button.Click += (_, _) => { kind = value; ShowError(null); Build(); };
            Grid.SetColumn(button, column++);
            grid.Children.Add(button);
            kinds.Add(button);
        }
        return new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(3), Child = grid }.Res(Border.BackgroundProperty, "Chip");
    }

    private bool HasPassword()
    {
        try
        {
            return editing.Kind switch
            {
                ServerKind.Rdp => RdpPasswords.Exists(editing.Rdp),
                ServerKind.Vnc => VncPasswords.Exists(editing.Vnc),
                _ => SshPasswords.Exists(PasswordTarget.From(editing.Ssh)),
            };
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>`--save-test`: fill the form as a user would and press the main button; returns the error line or null.</summary>
    internal string SubmitForTest(string alias, string address, string portText, string account, int tabIndex, int viaIndex = 0, string forwardLines = null)
    {
        if (forwardLines != null) forwards.Show(Forwards(forwardLines));
        name.Text = alias;
        host.Text = address;
        port.Text = portText;
        user.Text = account;
        tab.SelectedIndex = tabIndex;
        via.SelectedIndex = viaIndex;
        Submit();
        return Saved ? null : ErrorText ?? "not saved";
    }

    internal string PasswordForTest { set => password.Text = value; }

    internal void DeleteForTest() { Delete(); Saved = true; }

    /// <summary>"LocalForward 8080 localhost:80" → "L 8080 localhost:80" (how the field shows it).</summary>
    private static string Short(string forward)
    {
        int space = forward.IndexOf(' ');
        return space < 0 ? forward : forward[0] + forward[space..];
    }

    /// <summary>The field's lines as config lines; ConfigDocument.Validate checks ports and addresses.</summary>
    private static List<string> Forwards(string text)
    {
        var list = new List<string>();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var parts = raw.Split(new[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            string kind = parts[0].ToUpperInvariant() switch
            {
                "L" or "LOCAL" or "LOCALFORWARD" => "LocalForward",
                "R" or "REMOTE" or "REMOTEFORWARD" => "RemoteForward",
                "D" or "DYNAMIC" or "DYNAMICFORWARD" => "DynamicForward",
                _ => throw new ArgumentException("Проброс «" + raw.Trim() + "»: начните строку с L, R или D. Пример: L 8080 localhost:80."),
            };
            list.Add(kind + " " + string.Join(" ", parts.Skip(1)));
        }
        return list;
    }

    private async Task<string> ChooseKeyFile()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions { Title = "Ключ SSH" });
        string path = files.FirstOrDefault()?.TryGetLocalPath();
        return path == null ? null : KeyFiles.ConfigPath(catalog.SshDirectory, path);
    }

    private string TabId => tabIds[Math.Max(0, tab.SelectedIndex)];
    private static string NewId() => Guid.NewGuid().ToString("N");

    protected override void Save()
    {
        switch (kind)
        {
            case ServerKind.Ssh: SaveSsh(); break;
            case ServerKind.Rdp: SaveRdp(); break;
            default: SaveVnc(); break;
        }
    }

    private void SaveSsh()
    {
        var file = new ConfigFile(catalog.ConfigPath);
        var document = file.Load();
        var connection = editing == null ? null
            : document.Connections().FirstOrDefault(item => item.Alias.Equals(editing.Name, StringComparison.OrdinalIgnoreCase))
              ?? throw new InvalidOperationException("Сервер уже удалён из config. Обновите список.");
        var previous = PasswordTarget.From(connection);
        var keys = connection?.Keys ?? new List<Identity>();
        string wanted = key.Value.Trim(), first = keys.FirstOrDefault()?.Value ?? "";
        if (wanted != first)
        {
            if (wanted.Length == 0) keys.RemoveAt(0);
            else if (keys.Count > 0) keys[0] = new Identity(wanted, keys[0].LineIndex);
            else keys.Add(new Identity(wanted));
        }
        var values = new ConnectionValues
        {
            Alias = name.Text.Trim(), HostName = host.Text.Trim(), User = user.Text.Trim(), Port = port.Text.Trim(),
            Keys = keys, ProxyJump = jump.Value.Trim(), Forwards = forwards.Lines(),
        };
        document.Update(connection, values);
        using (var passwords = new PasswordUpdates())
        {
            passwords.AddEdit(previous, PasswordTarget.From(values.Alias, values.HostName, values.User, values.Port), password.Text, document);
            file.Save(document, passwords);
        }
        new GroupFile(catalog.TabsFile).Update(groups =>
        {
            if (editing != null)
            {
                groups.Move(editing.Name, null);
                groups.RenameKey(editing.Key, Groups.Key(values.Alias));
            }
            groups.Move(values.Alias, TabId);
        });
    }

    private void SaveRdp()
    {
        var old = editing?.Rdp;
        var profile = new RdpProfile(old?.Id ?? NewId(), name.Text, host.Text, Port(port.Text, 3389), user.Text, domain.Text, TabId,
            old?.Width ?? 0, old?.Height ?? 0, old?.Clipboard ?? true, old?.FullScreen ?? false, old?.Options);
        new GroupFile(catalog.TabsFile).Update(groups => groups.SaveDesktop(profile, old != null));
        if (password.Text.Length > 0) RdpPasswords.Set(profile, password.Text);
    }

    private void SaveVnc()
    {
        var old = editing?.Vnc;
        string through = via.SelectedIndex > 0 ? sshAliases[via.SelectedIndex - 1] : "";
        var profile = new VncProfile(old?.Id ?? NewId(), name.Text, host.Text, Port(port.Text, 5900), user.Text, TabId,
            old?.Scale ?? VncProfile.FitScale, old?.ViewOnly ?? false, old?.Clipboard ?? true, old?.FullScreen ?? false, through, old?.FilesVia ?? "");
        new GroupFile(catalog.TabsFile).Update(groups => groups.SaveVnc(profile, old != null));
        if (password.Text.Length > 0) VncPasswords.Set(profile, password.Text);
    }

    private void Delete()
    {
        switch (editing.Kind)
        {
            case ServerKind.Ssh:
                var file = new ConfigFile(catalog.ConfigPath);
                var document = file.Load();
                var connection = document.Connections().FirstOrDefault(item => item.Alias.Equals(editing.Name, StringComparison.OrdinalIgnoreCase));
                if (connection != null)
                {
                    var target = PasswordTarget.From(connection);
                    document.Delete(connection);
                    using var passwords = new PasswordUpdates();
                    passwords.AddRemoval(target, document);
                    file.Save(document, passwords);
                }
                if (document.Connections().Any(item => item.Alias.Equals(editing.Name, StringComparison.OrdinalIgnoreCase))) break;
                new GroupFile(catalog.TabsFile).Update(groups => { groups.Move(editing.Name, null); groups.RenameKey(editing.Key, null); });
                break;
            // The password first: when the store refuses, the profile stays and can be deleted again.
            case ServerKind.Rdp:
                RdpPasswords.Set(editing.Rdp, null);
                new GroupFile(catalog.TabsFile).Update(groups => { groups.Desktops.RemoveAll(item => item.Id == editing.Rdp.Id); groups.RenameKey(editing.Key, null); });
                break;
            case ServerKind.Vnc:
                VncPasswords.Set(editing.Vnc, null);
                new GroupFile(catalog.TabsFile).Update(groups => { groups.Vnc.RemoveAll(item => item.Id == editing.Vnc.Id); groups.RenameKey(editing.Key, null); });
                break;
        }
    }
}

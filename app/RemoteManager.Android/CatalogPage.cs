using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;
using RemoteManager.Catalog;
using SshManager;
using Path = System.IO.Path;

namespace RemoteManager.Mobile;

public sealed partial class MainActivity
{
    private void ShowServers()
    {
        Begin(Page.Servers, "Серверы");
        body.SetPadding(Dp(Gutter), 0, Dp(Gutter), 0);
        var query = Input("Имя, адрес или вкладка", search);
        query.SetCompoundDrawablesRelative(IconDrawable(Symbol.Search, Muted, 20), null, null, null);
        query.CompoundDrawablePadding = Dp(10);
        body.AddView(query, Match());
        Space(body, 8);
        var filters = Row();
        filters.SetPadding(Dp(4), Dp(4), Dp(4), Dp(4));
        filters.Background = Shape(Panel, 16);
        body.AddView(filters, Match());
        Space(body, 8);

        var list = Column();
        body.AddView(Scroller(list), Match(1));
        Space(body, 8);
        body.AddView(ActionButton("Добавить сервер", () => ShowEditor(), primary: true, icon: Symbol.Add), Match());
        Space(body, 8);

        void Refresh()
        {
            list.RemoveAllViews();
            if (catalog.Problem is { Length: > 0 } problem) list.AddView(Label(problem, muted: true));
            var sections = catalog.Sections(filter, search);
            if (!sections.Any(section => section.Items.Count > 0))
            {
                Space(list, 16);
                var state = Column();
                state.SetPadding(Dp(20), Dp(20), Dp(20), Dp(20));
                state.Background = Shape(Surface, 18, true);
                var symbol = SymbolView(catalog.Servers.Count == 0 ? Symbol.Servers : Symbol.Search, SelectedInk);
                symbol.Background = Shape(Selected, 14);
                state.AddView(symbol, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
                Space(state, 14);
                if (catalog.Servers.Count == 0)
                {
                    state.AddView(Label("Добавьте первый сервер", 20, bold: true));
                    Space(state, 8);
                    state.AddView(Label("Или перенесите подключения из резервной копии Remote Manager.", muted: true));
                    Space(state, 16);
                    state.AddView(ActionButton("Импорт резервной копии", () => _ = ImportBackup(),
                        icon: Symbol.Download, alignStart: true), Match());
                }
                else state.AddView(Label("Серверы не найдены", 17, bold: true));
                list.AddView(state, Match());
            }
            foreach (var section in sections.Where(section => section.Items.Count != 0))
            {
                Space(list, 14);
                list.AddView(Label(section.Title, 14, muted: true, bold: true));
                Space(list, 6);
                foreach (var item in section.Items)
                {
                    list.AddView(ServerRow(item), Match());
                    Space(list, 6);
                }
            }
        }

        void RefreshFilters()
        {
            filters.RemoveAllViews();
            (string Name, ServerKind? Kind)[] all = [("Все", null), ("SSH", ServerKind.Ssh), ("RDP", ServerKind.Rdp), ("VNC", ServerKind.Vnc)];
            foreach (var (name, kind) in all)
            {
                if (filters.ChildCount > 0) Space(filters, 4);
                filters.AddView(ActionButton(name, () => { filter = kind; RefreshFilters(); Refresh(); }, selected: kind == filter, quiet: true), Share());
            }
        }

        query.TextChanged += (_, _) => { search = query.Text ?? ""; Refresh(); };
        RefreshFilters();
        Refresh();
    }

    private View ServerRow(ServerItem item)
    {
        var row = Row();
        row.SetPadding(Dp(10), Dp(8), Dp(4), Dp(8));
        row.Background = ActionSurface(Surface, 16, true);
        row.AddView(ProtocolTile(item.Kind, item.KindLabel), new LinearLayout.LayoutParams(Dp(52), Dp(56)));
        Space(row, 12);
        var name = Column();
        name.SetMinimumHeight(Dp(48));
        name.SetGravity(GravityFlags.CenterVertical);
        var title = Label(item.Name, 16, bold: true);
        title.SetMaxLines(2);
        title.Ellipsize = TextUtils.TruncateAt.End;
        name.AddView(title);
        var address = Label(item.Address, 13, muted: true);
        address.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        address.SetMaxLines(1);
        address.Ellipsize = TextUtils.TruncateAt.End;
        name.AddView(address);
        row.Focusable = true;
        row.Click += (_, _) => Open(item);
        row.AddView(name, Share());

        var options = MenuButton("Действия для " + item.Name, () =>
        {
            var actions = new List<(int, string, Action)>
            {
                (Symbol.Play, "Подключиться", () => Open(item, newSession: true)),
                (Symbol.Edit, "Изменить", () => ShowEditor(item)),
                (Symbol.Star, item.Favorite ? "Убрать из избранного" : "В избранное", () => ChangeCatalog(groups => groups.ToggleFavorite(item.Key))),
                (Symbol.Trash, "Удалить", () => _ = DeleteProfile(item))
            };
            if (item.Kind == ServerKind.Ssh || item.Vnc?.FilesVia is { Length: > 0 })
                actions.Insert(1, (Symbol.Folder, "Файлы", () => ShowFiles(item)));
            return actions.ToArray();
        });
        row.AddView(options, new LinearLayout.LayoutParams(Dp(48), -2));
        return row;
    }

    private void ChangeCatalog(Action<Groups> change)
    {
        if (UpdatePreferences(change)) ShowServers();
    }

    private void ShowEditor(ServerItem item = null, ServerKind? selected = null)
    {
        if (archiveBusy) return;
        ServerKind kind = item?.Kind ?? selected ?? filter ?? ServerKind.Ssh;
        int defaultPort = kind == ServerKind.Ssh ? 22 : kind == ServerKind.Vnc ? 5900 : 3389;
        Begin(Page.Editor, item == null ? "Новый сервер" : "Изменить сервер", kind.ToString().ToUpperInvariant(), false, ShowServers);
        var form = Column();
        form.SetPadding(Dp(Gutter), 0, Dp(Gutter), Dp(20));
        body.AddView(Scroller(form), Match(1));

        if (item == null)
        {
            var kinds = Row();
            foreach (ServerKind available in Enum.GetValues<ServerKind>())
            {
                if (kinds.ChildCount > 0) Space(kinds, 8);
                kinds.AddView(ActionButton(available.ToString().ToUpperInvariant(), () => ShowEditor(selected: available), selected: kind == available, icon: ProtocolSymbol(available)), Share());
            }
            form.AddView(kinds, Match());
            Space(form, 12);
        }

        EditText Field(string title, string initial = "", InputTypes type = InputTypes.ClassText,
            bool multiline = false, LinearLayout container = null)
        {
            container ??= form;
            var caption = Label(title, 14, bold: true);
            int fieldId = View.GenerateViewId();
            caption.LabelFor = fieldId;
            container.AddView(caption);
            Space(container, 4);
            var field = Input(title, initial, type, multiline);
            field.Id = fieldId;
            container.AddView(field, Match());
            Space(container, 12);
            return field;
        }

        const InputTypes noSuggest = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions;
        var name = Field(kind == ServerKind.Ssh ? "Псевдоним" : "Название", item?.Name ?? "", noSuggest);
        var endpoint = Row();
        endpoint.SetGravity(GravityFlags.Top);
        var addressFields = Column();
        var portFields = Column();
        var host = Field("Адрес", item?.Host ?? "", noSuggest, container: addressFields);
        var port = Field("Порт", (item?.Port ?? defaultPort).ToString(), InputTypes.ClassNumber, container: portFields);
        endpoint.AddView(addressFields, Share());
        Space(endpoint, 8);
        endpoint.AddView(portFields, new LinearLayout.LayoutParams(Dp(96), -2));
        form.AddView(endpoint, Match());
        var user = kind == ServerKind.Vnc ? null : Field("Пользователь", item?.User ?? "", noSuggest);
        var domain = kind == ServerKind.Rdp ? Field("Домен", item?.Rdp?.Domain ?? "", noSuggest) : null;
        string proxyJump = item?.Ssh?.Get("proxyjump") ?? "";
        if (kind == ServerKind.Ssh)
        {
            const string proxyLabel = "Переход через (ProxyJump)";
            form.AddView(Label(proxyLabel, 14, bold: true));
            Space(form, 4);
            Button proxyPicker = null;
            proxyPicker = ActionButton(ProxyDisplay(proxyJump), () => ShowProxyJumpPicker(item, proxyJump, next =>
            {
                proxyJump = next;
                UpdateProxyPicker();
            }), icon: Symbol.Jump, alignStart: true);
            void UpdateProxyPicker()
            {
                proxyPicker.Text = ProxyDisplay(proxyJump);
                proxyPicker.ContentDescription = proxyLabel + ", " + proxyPicker.Text;
            }
            UpdateProxyPicker();
            proxyPicker.SetCompoundDrawablesRelative(IconDrawable(Symbol.Jump, Ink, 20), null,
                IconDrawable(Symbol.Chevron, Muted, 16), null);
            form.AddView(proxyPicker, Match());
            Space(form, 12);
        }
        var password = Field("Пароль", type: InputTypes.ClassText | InputTypes.TextVariationPassword);
        EditText vncJump = null, forwards = null, filesVia = null;
        byte[] pendingKey = null;
        bool removeKey = false;
        if (kind == ServerKind.Ssh)
        {
            var keyState = Label(item?.Ssh?.Keys.FirstOrDefault()?.Value ?? "Без ключа", 14, muted: true);
            form.AddView(keyState, Match());
            var keys = Row();
            keys.AddView(ActionButton("Ключ", () => _ = ChooseKey(), icon: Symbol.Key), Share());
            Space(keys, 8);
            keys.AddView(ActionButton("Убрать ключ", () =>
            {
                if (pendingKey != null) Array.Clear(pendingKey);
                pendingKey = null;
                removeKey = true;
                keyState.Text = "Без ключа";
            }, icon: Symbol.Close), Share());
            form.AddView(keys, Match());
            Space(form, 12);
            forwards = Field("Пробросы портов", string.Join('\n', item?.Ssh?.Forwards ?? []), noSuggest | InputTypes.TextFlagMultiLine, true);

            async Task ChooseKey()
            {
                try
                {
                    var uri = await PickDocument(false, mime: "*/*");
                    if (uri == null) return;
                    using var input = ContentResolver!.OpenInputStream(uri) ?? throw new IOException("Файл ключа недоступен.");
                    using var memory = new MemoryStream();
                    byte[] buffer = new byte[4096];
                    try
                    {
                        for (int count; (count = await input.ReadAsync(buffer)) > 0;)
                        {
                            if (memory.Length + count > BackupArchive.FileLimit) throw BackupArchive.TooLarge();
                            memory.Write(buffer, 0, count);
                        }
                        if (memory.Length == 0) throw new InvalidDataException("Пустой файл ключа.");
                        if (pendingKey != null) Array.Clear(pendingKey);
                        pendingKey = memory.ToArray();
                    }
                    finally { Array.Clear(buffer); Array.Clear(memory.GetBuffer()); }
                    removeKey = false;
                    keyState.Text = "Файл ключа выбран";
                }
                catch (Exception error) { Message("Ключ", error.Message); }
            }
        }
        if (kind == ServerKind.Vnc)
        {
            vncJump = Field("Через SSH-сервер", item?.Vnc?.Via ?? "", noSuggest);
            filesVia = Field("SSH-профиль для файлов", item?.Vnc?.FilesVia ?? "", noSuggest);
        }

        form.AddView(Label("Вкладка", 14, bold: true));
        var groups = catalog.Groups.Items.ToArray();
        var groupNames = new[] { "Без вкладки" }.Concat(groups.Select(group => group.Name)).ToArray();
        int groupIndex = Array.FindIndex(groups, group => group.Id == item?.TabId) + 1;
        Button groupButton = null;
        groupButton = ActionButton(groupNames[groupIndex], () => ShowPicker("Вкладка", groupNames, groupIndex, index =>
        {
            groupIndex = index;
            UpdateGroup();
        }));
        void UpdateGroup() => groupButton.Text = groupNames[groupIndex];
        groupButton.SetCompoundDrawablesRelative(IconDrawable(Symbol.Layers, Ink, 20), null,
            IconDrawable(Symbol.Chevron, Muted, 16), null);
        groupButton.CompoundDrawablePadding = Dp(8);
        groupButton.Gravity = GravityFlags.Start | GravityFlags.CenterVertical;
        form.AddView(groupButton, Match());
        var footer = Column();
        footer.SetBackgroundColor(Panel);
        footer.SetPadding(Dp(Gutter), Dp(8), Dp(Gutter), Dp(8));
        body.AddView(footer, Match());
        footer.AddView(ActionButton("Сохранить", () =>
        {
            string keyPath = null;
            bool profileSaved = false;
            try
            {
                string address = (host.Text ?? "").Trim().Trim('[', ']');
                if (address.Length == 0) throw new ArgumentException("Введите адрес сервера.");
                if (!int.TryParse(port.Text, out int number) || number is < 1 or > 65535)
                    throw new ArgumentException("Порт должен быть числом от 1 до 65535.");
                string alias = (name.Text ?? "").Trim();
                string account = (user?.Text ?? "").Trim();
                string tab = groupIndex == 0 ? null : groups[groupIndex - 1].Id;
                string secret = password.Text ?? "";
                string via = (vncJump?.Text ?? "").Trim();
                var tabs = new GroupFile(catalog.TabsFile);
                var id = Guid.NewGuid().ToString("N");
                switch (kind)
                {
                    case ServerKind.Ssh:
                        var config = new ConfigFile(catalog.ConfigPath);
                        var document = config.Load();
                        var old = item == null ? null : document.Connections().FirstOrDefault(connection =>
                            connection.Alias.Equals(item.Name, StringComparison.OrdinalIgnoreCase))
                            ?? throw new InvalidOperationException("Сервер уже удалён.");
                        var previous = PasswordTarget.From(old);
                        var values = new ConnectionValues
                        {
                            Alias = alias,
                            HostName = address,
                            Port = number.ToString(),
                            User = account,
                            ProxyJump = proxyJump,
                            Forwards = (forwards.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                            Keys = removeKey ? [] : old?.Keys.ToList() ?? []
                        };
                        if (pendingKey != null)
                        {
                            string relative = ImportedKeys + "/" + id;
                            keyPath = Path.Combine(catalog.SshDirectory, relative);
                            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
                            using (var file = new FileStream(keyPath, new FileStreamOptions
                            {
                                Access = FileAccess.Write, Mode = FileMode.CreateNew,
                                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                            })) file.Write(pendingKey);
                            if (!KeyFiles.IsPrivateKey(keyPath)) throw new InvalidDataException("Выберите файл закрытого SSH-ключа.");
                            values.Keys.Insert(0, new Identity("~/.ssh/" + relative));
                        }
                        document.Update(old, values);
                        using (var passwords = new PasswordUpdates())
                        {
                            var target = PasswordTarget.From(alias, address, account, number.ToString());
                            if (target == null) throw new ArgumentException("Укажите пользователя SSH и допустимый адрес.");
                            passwords.AddEdit(previous, target, secret, document);
                            config.Save(document, passwords);
                        }
                        profileSaved = true;
                        tabs.Update(entries =>
                        {
                            if (item != null)
                            {
                                entries.Move(item.Name, null);
                                entries.RenameKey(item.Key, Groups.Key(alias));
                            }
                            entries.Move(alias, tab);
                        });
                        break;
                    case ServerKind.Rdp:
                        var rdp = item?.Rdp;
                        var rdpProfile = new RdpProfile(rdp?.Id ?? id, alias, address, number, account, domain?.Text, tab,
                            rdp?.Width ?? 0, rdp?.Height ?? 0, rdp?.Clipboard ?? true, rdp?.FullScreen ?? false, rdp?.Options);
                        tabs.Update(entries => entries.SaveDesktop(rdpProfile, rdp != null));
                        if (secret.Length != 0) RdpPasswords.Set(rdpProfile, secret);
                        break;
                    case ServerKind.Vnc:
                        var vnc = item?.Vnc;
                        var vncProfile = new VncProfile(vnc?.Id ?? id, alias, address, number, vnc?.User ?? "", tab,
                            vnc?.Scale ?? VncProfile.FitScale, vnc?.ViewOnly ?? false, vnc?.Clipboard ?? true,
                            vnc?.FullScreen ?? false, via, filesVia?.Text ?? "");
                        tabs.Update(entries => entries.SaveVnc(vncProfile, vnc != null));
                        if (secret.Length != 0) VncPasswords.Set(vncProfile, secret);
                        break;
                }
                if (pendingKey != null) Array.Clear(pendingKey);
                pendingKey = null;
                catalog.Load();
                ShowServers();
            }
            catch (Exception error)
            {
                if (!profileSaved && keyPath != null) File.Delete(keyPath);
                Message("Не удалось сохранить", error.Message);
            }
        }, primary: true, icon: Symbol.Check), Match());
        form.ViewDetachedFromWindow += (_, _) =>
        {
            if (pendingKey != null) Array.Clear(pendingKey);
            pendingKey = null;
        };
    }

    /// <summary>The folder of .ssh with the key files chosen in the editor.</summary>
    private const string ImportedKeys = "mobile-keys";

    private async Task DeleteProfile(ServerItem item)
    {
        string warning = item.Ssh != null ? "Сохранённый пароль и импортированный ключ тоже будут удалены." : "Сохранённый пароль тоже будет удалён.";
        if (archiveBusy || !await Confirm("Удалить подключение?", item.Name + "\n\n" + warning, "Удалить")) return;
        try
        {
            // The password first: when the store refuses, the profile stays and can be deleted again.
            if (item.Rdp != null) RdpPasswords.Set(item.Rdp, null);
            if (item.Vnc != null) VncPasswords.Set(item.Vnc, null);
            if (item.Ssh != null)
            {
                var file = new ConfigFile(catalog.ConfigPath);
                var config = file.Load();
                var connection = config.Connections().FirstOrDefault(entry => entry.Alias.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
                if (connection != null)
                {
                    var target = PasswordTarget.From(connection);
                    var keys = connection.Keys.ToArray();
                    config.Delete(connection);
                    using (var passwords = new PasswordUpdates())
                    {
                        passwords.AddRemoval(target, config);
                        file.Save(config, passwords);
                    }
                    foreach (string key in KeyFiles.Orphaned(catalog.SshDirectory, ImportedKeys, keys, config)) File.Delete(key);
                }
            }
            ChangeCatalog(groups =>
            {
                if (item.Ssh != null) groups.Move(item.Name, null);
                if (item.Rdp != null) groups.Desktops.RemoveAll(entry => entry.Id == item.Rdp.Id);
                if (item.Vnc != null) groups.Vnc.RemoveAll(entry => entry.Id == item.Vnc.Id);
                groups.RenameKey(item.Key, null);
            });
        }
        catch (Exception error) { Message("Не удалось удалить", error.Message); }
    }

    /// <summary>A list to choose one entry from, with a search field on top. The pinned entry stays whatever is typed.</summary>
    private void ShowPicker(string title, string[] labels, int selected, Action<int> choose, int pinned = -1)
    {
        var form = Column();
        form.SetPadding(Dp(16), Dp(12), Dp(16), 0);
        var query = Input("Поиск");
        query.SetCompoundDrawablesRelative(IconDrawable(Symbol.Search, Muted, 20), null, null, null);
        query.CompoundDrawablePadding = Dp(10);
        form.AddView(query, Match());
        Space(form, 8);
        var list = Column();
        var scroll = Scroller(list);
        form.AddView(scroll, Match());
        var dialog = DialogBuilder().SetTitle(title)!.SetView(form)!.SetNegativeButton("Отмена", (_, _) => { })!.Create()!;

        void Refresh()
        {
            list.RemoveAllViews();
            string words = (query.Text ?? "").Trim();
            bool Matches(int index) => labels[index].Contains(words, StringComparison.CurrentCultureIgnoreCase);
            if (!Enumerable.Range(0, labels.Length).Any(Matches))
            {
                var empty = Label("Ничего не найдено", muted: true);
                empty.SetPadding(Dp(12), Dp(14), Dp(12), Dp(14));
                list.AddView(empty, Match());
            }
            for (int i = 0; i < labels.Length; i++)
            {
                int index = i;
                if (!Matches(index) && index != pinned) continue;
                list.AddView(ActionButton(labels[index], () => { dialog.Dismiss(); choose(index); },
                    selected: index == selected, icon: index == selected ? Symbol.Check : 0, quiet: true, alignStart: true), Match());
                Space(list, 4);
            }
        }

        query.TextChanged += (_, _) => Refresh();
        Refresh();
        dialog.Show();
        // Every row and the gap below it are two views, so the chosen row is number selected * 2.
        scroll.Post(() => scroll.ScrollTo(0, Math.Max(0, (list.GetChildAt(selected * 2)?.Top ?? 0) - Dp(52))));
    }

    private static string ProxyDisplay(string value) =>
        string.IsNullOrEmpty(value) || value.Equals("none", StringComparison.OrdinalIgnoreCase) ? "Напрямую" : value;

    private void ShowProxyJumpPicker(ServerItem editing, string current, Action<string> select)
    {
        var aliases = catalog.Servers.Where(server => server.Kind == ServerKind.Ssh &&
            !server.Name.Equals(editing?.Name, StringComparison.OrdinalIgnoreCase))
            .Select(server => server.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase).ToArray();
        string[] labels = ["Напрямую", .. aliases, "Другой адрес…"];
        int active = ProxyDisplay(current) == "Напрямую" ? 0 :
            Array.FindIndex(aliases, alias => alias.Equals(current, StringComparison.OrdinalIgnoreCase)) + 1;
        if (active == 0 && ProxyDisplay(current) != "Напрямую") active = labels.Length - 1;
        ShowPicker("Переход через (ProxyJump)", labels, active, index =>
        {
            if (index == labels.Length - 1) _ = EnterAddress();
            else select(index == 0 ? "" : aliases[index - 1]);
        }, pinned: labels.Length - 1);

        async Task EnterAddress()
        {
            var address = await Prompt("Другой адрес", "Псевдоним или user@host:port", secret: false,
                initial: ProxyDisplay(current) == "Напрямую" ? "" : current);
            if (address != null) select(address.Trim());
        }
    }

    private void ShowSettings()
    {
        Begin(Page.Settings, "Настройки");
        var settings = Column();
        settings.SetPadding(Dp(Gutter), 0, Dp(Gutter), Dp(12));
        body.AddView(Scroller(settings), Match(1));
        AddSettingsGroup(settings, "Резервные копии",
            (Symbol.Download, "Импорт резервной копии", () => _ = ImportBackup()),
            (Symbol.Upload, "Экспорт резервной копии", () => _ = ExportBackup()));
        AddSettingsGroup(settings, "Каталог",
            (Symbol.Layers, "Вкладки", ShowGroups),
            (Symbol.Terminal, "Команды", () => ShowSnippets()),
            (Symbol.Lock, "Известные хосты", ShowHostKeys));
        AddSettingsGroup(settings, "Приложение",
            (Symbol.Refresh, "Обновления", ShowUpdates),
            (Symbol.Theme, dark ? "Светлая тема" : "Тёмная тема", () =>
            {
                dark = !dark;
                GetPreferences(FileCreationMode.Private)!.Edit()!.PutBoolean("dark", dark)!.Apply();
                ShowSettings();
            }));
        settings.AddView(Label("Размер текста терминала · " + terminalSize, 14, muted: true, bold: true), Match());
        Space(settings, 8);
        var controls = Row();
        controls.AddView(ActionButton("Уменьшить", () => ResizeTerminal(-1), icon: Symbol.Minus), Share());
        Space(controls, 8);
        controls.AddView(ActionButton("Увеличить", () => ResizeTerminal(1), icon: Symbol.Add), Share());
        settings.AddView(controls, Match());
    }

    private void ResizeTerminal(int step)
    {
        terminalSize = Math.Clamp(terminalSize + step, 9, 24);
        GetPreferences(FileCreationMode.Private)!.Edit()!.PutInt("terminal-font", terminalSize)!.Apply();
        foreach (var terminal in terminals) terminal.SetFontSize(terminalSize);
        ShowSettings();
    }
}

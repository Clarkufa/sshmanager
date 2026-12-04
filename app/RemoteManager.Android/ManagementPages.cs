using Android.App;
using Android.Content;
using Android.Text;
using SshManager;

namespace RemoteManager.Mobile;

public sealed partial class MainActivity
{
    private void ShowGroups()
    {
        if (archiveBusy) return;
        var groups = catalog.Groups.Items.ToArray();
        var actions = groups.Select(group => group.Name).Append("Добавить вкладку").ToArray();
        DialogBuilder().SetTitle("Вкладки")!.SetItems(actions, (_, e) =>
        {
            if (e.Which == groups.Length) _ = NameGroup(null);
            else
            {
                var group = groups[e.Which];
                DialogBuilder().SetTitle(group.Name)!
                    .SetItems(new[] { "Переименовать", "Удалить" }, (_, choice) =>
                    {
                        if (choice.Which == 0) _ = NameGroup(group);
                        else _ = RemoveGroup(group);
                    })!.Show();
            }
        })!.Show();

        async Task NameGroup(ServerGroup group)
        {
            string title = group == null ? "Добавить вкладку" : "Переименовать вкладку";
            string value = await Prompt(title, "Название", secret: false, initial: group?.Name ?? "");
            if (value != null)
                UpdatePreferences(state => state.NameGroup(group?.Id ?? Guid.NewGuid().ToString("N"), value.Trim()));
        }

        async Task RemoveGroup(ServerGroup group)
        {
            if (await Confirm("Удалить вкладку?", group.Name + "\nПодключения останутся в каталоге.", "Удалить"))
                UpdatePreferences(state => state.RemoveTab(group.Id));
        }
    }

    private void ShowSnippets(TerminalSurface terminal = null)
    {
        if (archiveBusy) return;
        var snippets = catalog.Groups.Snippets.ToArray();
        var items = snippets.Select(snippet => snippet.Name).Append("Добавить команду").ToArray();
        var dialog = DialogBuilder().SetTitle("Команды")!;
        dialog.SetItems(items, (_, e) =>
        {
            if (e.Which == snippets.Length) EditSnippet(null);
            else if (terminal != null) terminal.Type(snippets[e.Which].Command + "\r");
            else
            {
                var snippet = snippets[e.Which];
                DialogBuilder().SetTitle(snippet.Name)!
                    .SetItems(new[] { "Изменить", "Удалить" }, (_, choice) =>
                    {
                        if (choice.Which == 0) EditSnippet(snippet);
                        else _ = RemoveSnippet(snippet);
                    })!.Show();
            }
        });
        if (terminal != null && snippets.Length > 0) dialog.SetNeutralButton("Управление", (_, _) => ShowSnippets());
        dialog.Show();

        async Task RemoveSnippet(Snippet snippet)
        {
            if (await Confirm("Удалить команду?", snippet.Name, "Удалить"))
                UpdatePreferences(state => state.Snippets.RemoveAll(item => item.Name == snippet.Name && item.Command == snippet.Command));
        }
    }

    private void EditSnippet(Snippet initial)
    {
        var form = Column();
        form.SetPadding(Dp(20), Dp(10), Dp(20), Dp(10));
        var name = Input("Название", initial?.Name ?? "");
        form.AddView(name, Match());
        Space(form, 10);
        var command = Input("Команда", initial?.Command ?? "",
            InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagNoSuggestions, multiline: true);
        command.SetMinLines(3);
        form.AddView(command, Match());
        var dialog = DialogBuilder().SetTitle(initial == null ? "Добавить команду" : "Изменить команду")!
            .SetView(Scroller(form))!.SetPositiveButton("Сохранить", (_, _) => { })!
            .SetNegativeButton("Отмена", (_, _) => { })!.Create()!;
        dialog.Show();
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
        {
            Snippet snippet;
            try { snippet = new Snippet(name.Text, command.Text); }
            catch (ArgumentException error) { command.Error = error.Message; return; }
            if (!UpdatePreferences(state =>
            {
                int position = initial == null ? -1 : state.Snippets.FindIndex(item => item.Name == initial.Name && item.Command == initial.Command);
                if (state.Snippets.Where((_, i) => i != position).Any(item => item.Name.Equals(snippet.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("Команда с таким названием уже есть.");
                if (position < 0) state.Snippets.Add(snippet);
                else state.Snippets[position] = snippet;
            })) return;
            dialog.Dismiss();
        };
    }

    private bool UpdatePreferences(Action<Groups> change)
    {
        if (archiveBusy) return false;
        try
        {
            new GroupFile(catalog.TabsFile).Update(change);
            catalog.Load();
            return true;
        }
        catch (Exception error) { Message("Не удалось сохранить", error.Message); return false; }
    }

    private void ShowHostKeys()
    {
        string path = Path.Combine(catalog.SshDirectory, "known_hosts");
        try
        {
            var keys = KnownHostsFile.Load(path).Entries;
            if (keys.Count == 0) { Message("Известные хосты", "Сохранённых ключей серверов пока нет."); return; }
            string[] labels = keys.Select(key => key.Display + "\n" + key.Fingerprint).ToArray();
            DialogBuilder().SetTitle("Известные хосты")!.SetItems(labels, (_, e) => _ = RemoveKey(keys[e.Which]))!.Show();
        }
        catch (Exception error) { Message("Известные хосты", error.Message); }

        async Task RemoveKey(KnownHostEntry key)
        {
            if (!await Confirm("Удалить ключ сервера?", key.Display + "\n" + key.Fingerprint, "Удалить")) return;
            try { SshRoute.ForgetHost(path, key); }
            catch (Exception error) { Message("Известные хосты", error.Message); }
        }
    }
}

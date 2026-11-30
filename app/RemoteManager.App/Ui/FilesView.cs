using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteManager.Catalog;
using RemoteManager.Files;
using SshManager;

namespace RemoteManager.Ui;

/// <summary>
/// «Файлы» of an SSH server in a workspace panel (docs/ui-spec.md §10 and 2.0): «Компьютер» and «Сервер» side by
/// side, copying both ways with a question on name clashes, «Открыть» and «Открыть с помощью…» in local programs
/// with saved changes going back to the server, rename, delete, new folder. SFTP over the user's ssh (askpass for
/// saved passwords; other questions in a small window). One operation at a time; network work runs off the UI thread.
/// </summary>
internal sealed class FilesView : Grid, ISessionView
{
    private const long LargeFile = 200L * 1024 * 1024;
    private readonly ServerItem server;
    private readonly Func<IRemoteFiles> open;
    /// <summary>The badge in «Сеансы»: SFTP, or TVNC for TightVNC file transfer.</summary>
    public string Badge { get; }
    private readonly FilePane local = new("Компьютер"), remote = new("Сервер");
    private readonly TextBlock status = UiKit.Text("", 12, color: "Muted").With(text => text.TextTrimming = TextTrimming.CharacterEllipsis);
    private readonly ProgressBar progress = new() { Height = 4, MinHeight = 4, IsVisible = false, Minimum = 0, Maximum = 100 };
    private readonly Button cancel = new() { Content = "Отменить", Classes = { "outline" }, Height = 28, FontSize = 12, IsVisible = false };
    private readonly List<Button> actions = new();
    private RemoteEdits edits;
    private IRemoteFiles client;
    private CancellationTokenSource operation;
    private bool connecting, stopped;
    private int? exitCode;

    public event Action Exited;
    /// <summary>Connected (the panel hides its «завершён» bar).</summary>
    public event Action Connected;
    public DateTime StartedAt { get; private set; }
    public bool IsRunning => !stopped && (connecting || client?.Connected == true);
    public int? ExitCode => IsRunning ? null : exitCode ?? 0;
    /// <summary>The last status line (tests).</summary>
    public string StatusText => status.Text;
    public string RemoteDirectory => remote.Directory;
    public IReadOnlyList<string> RemoteNames => remote.Names;

    /// <param name="open">Opens the connection (SFTP over ssh, or TightVNC files); called again to reconnect.</param>
    public FilesView(ServerItem server, Func<IRemoteFiles> open, string badge)
    {
        this.server = server;
        this.open = open;
        Badge = badge;
        RowDefinitions = new RowDefinitions("Auto,*,Auto");
        this.Res(BackgroundProperty, "Surface");

        var toServer = Action("На сервер →", "primary", () => _ = Upload());
        var toComputer = Action("← На компьютер", "soft", () => _ = Download());
        var folder = Action("Новая папка", "outline", () => _ = NewFolder());
        var refresh = Action("Обновить", "outline", () => _ = Refresh());
        cancel.Click += (_, _) => operation?.Cancel();
        var bar = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { toServer, toComputer, folder, refresh, cancel } };
        var top = new Border { Padding = new Thickness(12, 10), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar }.Res(Border.BorderBrushProperty, "Line");
        Children.Add(top);

        var panes = new Grid { ColumnDefinitions = new ColumnDefinitions("*,1,*") };
        panes.Children.Add(local);
        var line = new Border().Res(Border.BackgroundProperty, "Line");
        Grid.SetColumn(line, 1);
        panes.Children.Add(line);
        Grid.SetColumn(remote, 2);
        panes.Children.Add(remote);
        Grid.SetRow(panes, 1);
        Children.Add(panes);

        var bottom = new StackPanel { Spacing = 6, Margin = new Thickness(12, 8), Children = { progress, status } };
        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = bottom }.Res(Border.BorderBrushProperty, "Line");
        Grid.SetRow(footer, 2);
        Children.Add(footer);

        local.Open += item => { if (item.Directory) LoadLocal(item.Path); else Launch(item.Path, false); };
        local.Navigate += LoadLocal;
        local.Menu = item => new[]
        {
            ("Открыть", (Action)(() => { if (item.Directory) LoadLocal(item.Path); else Launch(item.Path, false); })),
            ("На сервер", () => _ = Upload()),
        };
        remote.Open += item => { if (item.Directory) _ = LoadRemote(item.Path); else _ = OpenRemote(item, false); };
        remote.Navigate += path => _ = LoadRemote(path);
        remote.Menu = item =>
        {
            var list = new List<(string, Action)>();
            if (!item.Directory)
            {
                list.Add(("Открыть", () => _ = OpenRemote(item, false)));
                if (SystemFiles.CanChoose) list.Add(("Открыть с помощью…", () => _ = OpenRemote(item, true)));
            }
            list.Add(("Скачать", () => _ = Download()));
            list.Add(("Переименовать", () => _ = Rename(item)));
            list.Add(("Удалить", () => _ = Delete()));
            return list.ToArray();
        };
        LoadLocal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        RemoteEdits.CleanupOld();
    }

    private Button Action(string text, string style, Action run)
    {
        var button = new Button { Content = text, Classes = { style }, Height = 30, FontSize = 13, Padding = new Thickness(12, 0) };
        button.Click += (_, _) => run();
        actions.Add(button);
        return button;
    }

    private Window Owner => TopLevel.GetTopLevel(this) as Window;

    // --- connection -------------------------------------------------------------------------------------------

    public async void Connect()
    {
        stopped = false;
        exitCode = null;
        connecting = true;
        StartedAt = DateTime.UtcNow;
        edits?.Dispose();
        edits = new RemoteEdits { Upload = StartSave };
        client?.Dispose();
        client = null;
        status.Text = "Подключение к " + server.Name + "…";
        try
        {
            var (connected, home, items) = await Task.Run(() =>
            {
                var files = open();
                try
                {
                    files.Initialize();
                    string path = files.CanonicalPath(".");
                    return (files, path, files.List(path, CancellationToken.None));
                }
                catch { files.Dispose(); throw; }
            });
            client = connected;
            connecting = false;
            remote.Load(home, items);
            status.Text = "Подключено к " + server.Name + " · " + connected.Protocol;
            Connected?.Invoke();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception or RfbException)
        {
            connecting = false;
            exitCode = 1;
            status.Text = "Не удалось подключиться: " + error.Message;
            Exited?.Invoke();
        }
    }

    public void Stop()
    {
        stopped = true;
        operation?.Cancel();
        edits?.Dispose();
        client?.Dispose();
    }

    /// <summary>After a failed operation: a dropped connection ends the session (the panel offers to reconnect).</summary>
    private void CheckConnection()
    {
        if (stopped || connecting || client?.Connected == true) return;
        exitCode = 255;
        status.Text = "Подключение закрыто.";
        Exited?.Invoke();
    }

    // --- one operation at a time ------------------------------------------------------------------------------

    private bool Busy => operation != null;

    private async Task<T> Run<T>(string caption, Func<IRemoteFiles, CancellationToken, T> work, bool transfer = false)
    {
        if (Busy || client == null) return default;
        operation = new CancellationTokenSource();
        var token = operation.Token;
        var connection = client;
        foreach (var button in actions) button.IsEnabled = false;
        cancel.IsVisible = transfer;
        progress.IsVisible = transfer;
        progress.IsIndeterminate = true;
        status.Text = caption;
        try { return await Task.Run(() => work(connection, token), token); }
        catch (OperationCanceledException) { status.Text = "Операция отменена."; return default; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            status.Text = error.Message;
            CheckConnection();
            return default;
        }
        finally
        {
            operation = null;
            foreach (var button in actions) button.IsEnabled = true;
            cancel.IsVisible = false;
            progress.IsVisible = false;
        }
    }

    private void Report(string name, long done, long total) => Dispatcher.UIThread.Post(() =>
    {
        if (!Busy) return;
        progress.IsIndeterminate = total <= 0;
        if (total > 0) progress.Value = Math.Min(100, done * 100.0 / total);
        status.Text = name + " · " + Size(done) + (total >= 0 ? " / " + Size(total) : "");
    });

    // --- browsing ---------------------------------------------------------------------------------------------

    internal void LoadLocal(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            var items = info.EnumerateFileSystemInfos().Where(entry => (entry.Attributes & FileAttributes.Hidden) == 0 || entry.Name.StartsWith('.'))
                .Select(entry => new FileEntry(entry.Name, entry.FullName, entry is DirectoryInfo, entry is FileInfo file ? file.Length : -1, entry.LastWriteTime));
            local.Show(info.FullName, info.Parent?.FullName, items);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            status.Text = error.Message;
        }
    }

    internal async Task LoadRemote(string path)
    {
        var items = await Run("Открытие " + path + "…", (connection, token) => (path: connection.CanonicalPath(path), list: connection.List(connection.CanonicalPath(path), token)));
        if (items.list == null) return;
        remote.Load(items.path, items.list);
        status.Text = "Подключено к " + server.Name + " · " + client?.Protocol;
    }

    public Task Refresh()
    {
        LoadLocal(local.Directory);
        return LoadRemote(remote.Directory);
    }

    // --- transfers --------------------------------------------------------------------------------------------

    private SftpTransfers Engine(IRemoteFiles connection, CancellationToken token) =>
        new(connection, token, AskConflict, Report);

    /// <summary>Asked from the transfer thread; the window answers on the UI thread.</summary>
    private FileConflict AskConflict(string destination, bool canReplace)
    {
        var buttons = canReplace ? new[] { "Оставить оба", "Заменить", "Пропустить", "Отмена" } : new[] { "Оставить оба", "Пропустить", "Отмена" };
        int choice = Dispatcher.UIThread.InvokeAsync(() => AskDialog.Show(Owner, "Файл уже существует", "Элемент с таким именем уже есть:\n" + destination, buttons)).Result;
        return choice < 0 ? FileConflict.Cancel : buttons[choice] switch
        {
            "Оставить оба" => FileConflict.KeepBoth,
            "Заменить" => FileConflict.Replace,
            "Пропустить" => FileConflict.Skip,
            _ => FileConflict.Cancel,
        };
    }

    public async Task Upload(IEnumerable<string> paths = null)
    {
        var selection = (paths ?? local.Selected.Select(item => item.Path)).ToList();
        if (selection.Count == 0) { status.Text = "Выберите файлы слева."; return; }
        string directory = remote.Directory;
        SftpTransfers engine = null;
        var items = await Run("Загрузка на сервер…", (connection, token) =>
        {
            engine = Engine(connection, token);
            engine.Upload(selection, directory);
            return connection.List(directory, token);
        }, transfer: true);
        if (items == null) return;
        remote.Load(directory, items);
        status.Text = "Передано файлов: " + engine.Completed + (engine.Skipped == 0 ? "" : " · пропущено: " + engine.Skipped);
    }

    public async Task Download()
    {
        var selection = remote.Selected.Select(item => item.Remote).ToList();
        if (selection.Count == 0) { status.Text = "Выберите файлы справа."; return; }
        string source = remote.Directory, destination = local.Directory;
        SftpTransfers engine = null;
        bool done = await Run("Скачивание на компьютер…", (connection, token) =>
        {
            engine = Engine(connection, token);
            engine.Download(source, selection, destination);
            return true;
        }, transfer: true);
        if (!done) return;
        LoadLocal(destination);
        status.Text = "Передано файлов: " + engine.Completed + (engine.Skipped == 0 ? "" : " · пропущено: " + engine.Skipped);
    }

    public async Task NewFolder(string name = null)
    {
        name ??= await AskDialog.Input(Owner, "Новая папка", "Папка появится в " + remote.Directory + ".", "Новая папка", "Создать");
        if (name == null) return;
        string directory = remote.Directory;
        var items = await Run("Создание папки…", (connection, token) =>
        {
            connection.CreateDirectory(SftpClient.Join(directory, name));
            return connection.List(directory, token);
        });
        if (items != null) remote.Load(directory, items);
    }

    public async Task Rename(FileEntry item, string name = null)
    {
        name ??= await AskDialog.Input(Owner, "Переименовать", "Новое имя для «" + item.Name + "».", item.Name, "Переименовать");
        if (name == null || name == item.Name) return;
        string directory = remote.Directory;
        var items = await Run("Переименование…", (connection, token) =>
        {
            connection.Move(item.Path, SftpClient.Join(directory, name));
            return connection.List(directory, token);
        });
        if (items != null) remote.Load(directory, items);
    }

    public async Task Delete(bool confirmed = false)
    {
        var selection = remote.Selected.ToList();
        if (selection.Count == 0) return;
        string what = selection.Count == 1 ? "«" + selection[0].Name + "»" : "выбранные элементы (" + selection.Count + ")";
        if (!confirmed && await AskDialog.Show(Owner, "Удалить с сервера?", "Будут удалены " + what + ". Вернуть их будет нельзя.", "Удалить", "Отмена") != 0) return;
        string directory = remote.Directory;
        var items = await Run("Удаление…", (connection, token) =>
        {
            foreach (var item in selection) DeleteTree(connection, item.Path, item.Directory, token);
            return connection.List(directory, token);
        });
        if (items != null) remote.Load(directory, items);
    }

    private static void DeleteTree(IRemoteFiles connection, string path, bool directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (directory)
            foreach (var child in connection.List(path, token))
                DeleteTree(connection, SftpClient.Join(path, child.Name), child.Metadata.Directory && !child.Metadata.Link, token);
        connection.Delete(path, directory);
    }

    // --- opening in local programs, saving back (RemoteEdits, as in 1.18) -------------------------------------

    internal FileEntry FindRemote(string name) => remote.Find(name);
    internal void SelectRemote(params string[] names) => remote.SelectNames(names);
    internal void SelectLocal(params string[] names) => local.SelectNames(names);
    /// <summary>Tests: the copy a server file was opened into (null if not open).</summary>
    internal string EditCopy(string remotePath) => edits.Find(remotePath)?.LocalPath;

    internal async Task OpenRemote(FileEntry item, bool choose, bool launch = true)
    {
        if (item.Remote == null || item.Directory || item.Remote.Metadata.Special) return;
        var known = edits.Find(item.Path);
        if (known != null) { if (launch) Launch(known.LocalPath, choose, known.Name); return; }
        if (item.Size > LargeFile && await AskDialog.Show(Owner, "Большой файл", "«" + item.Name + "» занимает " + Size(item.Size) + ". Скачать и открыть?", "Открыть", "Отмена") != 0) return;
        RemoteEdit edit;
        try { edit = RemoteEdits.Prepare(item.Path, item.Name); }
        catch (Exception error) when (SshManager.Theme.IsFileError(error)) { status.Text = error.Message; return; }
        var info = await Run("Открытие «" + item.Name + "»…", (connection, token) =>
        {
            var metadata = connection.Info(item.Path) ?? throw new IOException("Файл на сервере исчез: " + item.Path);
            using (var stream = new FileStream(edit.LocalPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                connection.Download(item.Path, stream, (done, total) => Report(item.Name, done, total), token);
            return metadata;
        }, transfer: true);
        if (info == null) return;
        edits.Start(edit, info);
        if (launch) Launch(edit.LocalPath, choose, edit.Name);
    }

    private void Launch(string path, bool choose, string name = null)
    {
        try
        {
            if (choose) SystemFiles.OpenWith(path); else SystemFiles.Open(path);
            if (name != null) status.Text = "«" + name + "» открыт. Сохранённые изменения загружаются на сервер.";
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { status.Text = error.Message; }
    }

    /// <summary>RemoteEdits found a saved copy; false while another operation runs (asked again in a second).</summary>
    private bool StartSave(RemoteEdit edit)
    {
        if (Busy || client == null) return false;
        _ = Save(edit);
        return true;
    }

    private async Task Save(RemoteEdit edit)
    {
        string directory = remote.Directory;
        bool saved = false, skipped = false;
        string failure = null;
        FileMetadata current = null;
        var items = await Run("Сохранение «" + edit.Name + "» на сервере…", (connection, token) =>
        {
            try
            {
                current = connection.Info(edit.RemotePath);
                if (current != null && edit.ChangedOnServer(current) &&
                    Dispatcher.UIThread.InvokeAsync(() => AskDialog.Show(Owner, "Файл на сервере изменился",
                        "«" + edit.Name + "» изменился на сервере после открытия. Заменить его вашей версией?", "Заменить", "Не сохранять")).Result != 0)
                    skipped = true;
                else
                {
                    new SftpTransfers(connection, token, (_, _) => FileConflict.Cancel, (_, _, _) => { })
                        .Put(edit.LocalPath, edit.RemotePath, current != null, current?.Permissions ?? edit.Permissions);
                    current = connection.Info(edit.RemotePath);
                    saved = true;
                }
            }
            catch (Exception error) when (SshManager.Theme.IsFileError(error) && error is not SftpProtocolException) { failure = error.Message; }
            return connection.List(directory, token);
        });
        if (items != null && directory == remote.Directory) remote.Load(directory, items);
        status.Text = failure != null ? "Не удалось сохранить «" + edit.Name + "» на сервере: " + failure
            : saved ? "Сохранено на сервере: " + edit.Name + " · " + DateTime.Now.ToString("HH:mm")
            : "«" + edit.Name + "» на сервере не изменён.";
        edits.Complete(edit, saved, skipped, current);
    }

    internal static string Size(long bytes) => bytes < 0 ? "" : bytes < 1024 ? bytes + " Б"
        : bytes < 1024 * 1024 ? (bytes / 1024.0).ToString("0.#") + " КБ"
        : bytes < 1024L * 1024 * 1024 ? (bytes / 1024.0 / 1024).ToString("0.#") + " МБ"
        : (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " ГБ";
}

/// <summary>One row of a file pane: a local entry or a server one (<see cref="Remote"/>).</summary>
internal sealed record FileEntry(string Name, string Path, bool Directory, long Size, DateTime? Modified, RemoteFile Remote = null);

/// <summary>A side of «Файлы»: title, the folder path (editable), «↑», and the list with name, size and date.</summary>
internal sealed class FilePane : DockPanel
{
    private readonly TextBox path = new() { FontSize = 13 };
    private readonly ListBox list = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent };
    private List<FileEntry> entries = new();
    private string parent;
    private readonly ContentControl header = new();
    /// <summary>0: name, size and date; 1: name and size; 2: name only (narrow panes).</summary>
    private int compact = -1;

    public event Action<FileEntry> Open;
    public event Action<string> Navigate;
    public Func<FileEntry, (string Text, Action Run)[]> Menu;
    public string Directory { get; private set; } = "";
    public IReadOnlyList<string> Names => entries.Select(entry => entry.Name).ToList();
    public IEnumerable<FileEntry> Selected => list.SelectedItems?.Cast<ListBoxItem>().Select(item => (FileEntry)item.Tag) ?? Enumerable.Empty<FileEntry>();

    public FilePane(string title)
    {
        var up = new Button { Content = "↑", Classes = { "outline" }, Width = 34, Height = 34, Padding = new Thickness(0) };
        ToolTip.SetTip(up, "На уровень выше");
        up.Click += (_, _) => { if (parent != null) Navigate?.Invoke(parent); };
        path.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Navigate?.Invoke(path.Text?.Trim() ?? ""); e.Handled = true; } };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        row.Children.Add(up);
        Grid.SetColumn(path, 1);
        row.Children.Add(path);
        var head = new StackPanel { Spacing = 8, Margin = new Thickness(12, 10, 12, 4), Children = { new TextBlock { Text = title.ToUpperInvariant(), Classes = { "caps" } }, row, header } };
        SizeChanged += (_, e) =>
        {
            int level = e.NewSize.Width < 300 ? 2 : e.NewSize.Width < 440 ? 1 : 0;
            if (level == compact) return;
            compact = level;
            header.Content = Header();
            Render();
        };
        SetDock(head, Dock.Top);
        Children.Add(head);
        Children.Add(list);
        list.DoubleTapped += (_, e) => { if (list.SelectedItem is ListBoxItem item) Open?.Invoke((FileEntry)item.Tag); };
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter && list.SelectedItem is ListBoxItem item) { Open?.Invoke((FileEntry)item.Tag); e.Handled = true; } };
        list.ContextRequested += (_, e) =>
        {
            if (Menu == null || list.SelectedItem is not ListBoxItem item) return;
            var menu = new ContextMenu();
            foreach (var (text, run) in Menu((FileEntry)item.Tag))
            {
                var entry = new MenuItem { Header = text };
                entry.Click += (_, _) => run();
                menu.Items.Add(entry);
            }
            menu.Open(list);
            e.Handled = true;
        };
    }

    private Grid Header()
    {
        var grid = Columns();
        grid.Margin = new Thickness(10, 4, 10, 0);
        foreach (var (text, column) in new[] { ("Имя", 0), ("Размер", 1), ("Изменён", 2) })
        {
            var label = UiKit.Text(text, 12, FontWeight.SemiBold, "Muted");
            if (column > 0) label.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(label, column);
            grid.Children.Add(label);
        }
        return grid;
    }

    private Grid Columns() => new()
    {
        ColumnDefinitions = new ColumnDefinitions(compact switch { 2 => "*,0,0", 1 => "*,76,0", _ => "*,76,118" }),
        ColumnSpacing = compact == 0 ? 8 : 4,
    };

    public void Show(string directory, string up, IEnumerable<FileEntry> items)
    {
        Directory = directory;
        parent = up;
        path.Text = directory;
        path.CaretIndex = directory.Length; // the end of a long path is the interesting part
        entries = items.OrderByDescending(item => item.Directory).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Render();
    }

    private void Render()
    {
        list.Items.Clear();
        foreach (var entry in entries)
        {
            var grid = Columns();
            var name = UiKit.Text((entry.Directory ? "▸ " : "") + entry.Name, 13, entry.Directory ? FontWeight.Medium : FontWeight.Normal).With(text => text.TextTrimming = TextTrimming.CharacterEllipsis);
            grid.Children.Add(name);
            var size = UiKit.Text(entry.Directory ? "" : FilesView.Size(entry.Size), 12, color: "Muted").With(text => text.HorizontalAlignment = HorizontalAlignment.Right);
            Grid.SetColumn(size, 1);
            grid.Children.Add(size);
            var date = UiKit.Text(entry.Modified?.ToString("dd.MM.yyyy HH:mm") ?? "", 12, color: "Muted").With(text => text.HorizontalAlignment = HorizontalAlignment.Right);
            Grid.SetColumn(date, 2);
            grid.Children.Add(date);
            list.Items.Add(new ListBoxItem { Content = grid, Tag = entry, Padding = new Thickness(10, 5), MinHeight = 30 });
        }
    }

    /// <summary>A server folder from SFTP (path in /-form; «..» is the parent).</summary>
    public void Load(string directory, IEnumerable<RemoteFile> items)
    {
        string up = directory == "/" ? null : directory.TrimEnd('/') is var trimmed && trimmed.LastIndexOf('/') is int slash && slash > 0 ? trimmed[..slash] : "/";
        Show(directory, up, items.Where(item => item.Name != "." && item.Name != "..")
            .Select(item => new FileEntry(item.Name, SftpClient.Join(directory, item.Name), item.Metadata.Directory, item.Metadata.Size, item.Metadata.Modified?.ToLocalTime(), item)));
    }

    public FileEntry Find(string name) => entries.FirstOrDefault(entry => entry.Name == name);

    /// <summary>Selects rows by name (tests and after creating a folder).</summary>
    public void SelectNames(params string[] names)
    {
        list.SelectedItems?.Clear();
        foreach (ListBoxItem item in list.Items) if (names.Contains(((FileEntry)item.Tag).Name)) list.SelectedItems?.Add(item);
    }
}

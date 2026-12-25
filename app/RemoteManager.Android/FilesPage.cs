using Android.App;
using Android.Database;
using Android.Provider;
using Android.Widget;
using Renci.SshNet.Sftp;
using RemoteManager.Catalog;
using SftpClient = Renci.SshNet.SftpClient;

namespace RemoteManager.Mobile;

public sealed partial class MainActivity
{
    private async void ShowFiles(ServerItem item)
    {
        if (archiveBusy) return;
        var ssh = item.Kind == ServerKind.Ssh ? item : catalog.Servers.FirstOrDefault(entry => entry.Kind == ServerKind.Ssh &&
            entry.Name.Equals(item.Vnc?.FilesVia, StringComparison.OrdinalIgnoreCase));
        if (ssh == null) { Message("Файлы", "SSH-профиль для файлов не найден."); return; }
        if (!await MayStopTransfer()) return;
        activeFiles?.Dispose();
        activeFiles = new FilesPage(ssh, Route());
        ShowFilesPage(activeFiles);
        _ = activeFiles.Open();
    }

    private void ShowFilesPage(FilesPage files)
    {
        Begin(Page.Files, "Файлы", files.Server.Address, false, CloseFiles);
        files.Attach(this);
    }

    private async void CloseFiles()
    {
        if (!await MayStopTransfer()) return;
        var files = activeFiles;
        activeFiles = null;
        files?.Dispose();
        ShowSessions();
    }

    /// <summary>Closing the page aborts a running upload or download, so ask first.</summary>
    private async Task<bool> MayStopTransfer()
    {
        var files = activeFiles;
        if (files?.IsTransferring != true) return true;
        return await Confirm("Прервать передачу файла?", "Файл передан не полностью.", "Прервать") && activeFiles == files;
    }

    private sealed class FilesPage : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        private readonly SshRoute route;
        private TextView location, status;
        private LinearLayout rows;
        private SftpClient client;
        private string directory, statusMessage = "Подключение…";
        private IReadOnlyList<ISftpFile> entries;
        private bool opening, busy, closed, released;

        internal ServerItem Server { get; }
        internal bool IsTransferring { get; private set; }
        internal bool IsLive => !closed && (opening || client?.IsConnected == true);

        internal FilesPage(ServerItem server, SshRoute route)
        {
            Server = server;
            this.route = route;
        }

        internal void Attach(MainActivity activity)
        {
            var content = activity.body;
            content.SetPadding(activity.Dp(activity.Gutter), 0, activity.Dp(activity.Gutter), activity.Dp(12));
            location = activity.Label("", 14, muted: true);
            content.AddView(location, activity.Match());
            status = activity.Label(statusMessage, 14, muted: true);
            content.AddView(status, activity.Match());
            var actions = activity.Row();
            actions.AddView(activity.ActionButton("Вверх", () => OpenDirectory(Parent(directory)), icon: Symbol.Up), activity.Share());
            activity.Space(actions, 6);
            actions.AddView(activity.ActionButton("На сервер", () => _ = Upload(), icon: Symbol.Upload), activity.Share());
            activity.Space(actions, 6);
            var menu = activity.MenuButton("Действия с файлами", () =>
            [
                (Symbol.Refresh, "Обновить", () => OpenDirectory(directory)),
                (Symbol.Folder, "Новая папка", () => _ = CreateDirectory())
            ]);
            actions.AddView(menu, new LinearLayout.LayoutParams(activity.Dp(48), -2));
            content.AddView(actions, activity.Match());
            activity.Space(content, 8);
            rows = activity.Column();
            content.AddView(activity.Scroller(rows), activity.Match(1));
            RenderDirectory();
        }

        internal void Detach()
        {
            location = status = null;
            rows = null;
        }

        internal async Task Open()
        {
            opening = true;
            SessionService.Update();
            try
            {
                await Run(async token =>
                {
                    client = await Task.Run(() => route.ConnectFiles(Server, token), token);
                    client.ErrorOccurred += (_, _) => sessionHandler.Post(() =>
                    {
                        if (!closed && client?.IsConnected == false)
                        {
                            SetStatus("Сеанс завершён");
                            if (!busy) ReleaseRoute();
                            SessionService.Update();
                        }
                    });
                    await Load(client.WorkingDirectory, token);
                });
            }
            finally
            {
                opening = false;
                if (client?.IsConnected != true) ReleaseRoute();
                SessionService.Update();
            }
        }

        private void OpenDirectory(string path)
        {
            if (client == null || path == null) return;
            _ = Run(token => Load(path, token));
        }

        private async Task Load(string path, CancellationToken token)
        {
            var files = await Task.Run(async () =>
            {
                var result = new List<ISftpFile>();
                await foreach (var item in client.ListDirectoryAsync(path, token))
                    if (item.Name is not "." and not "..") result.Add(item);
                return result;
            }, token);
            token.ThrowIfCancellationRequested();
            directory = path;
            entries = files;
            RenderDirectory();
        }

        private void RenderDirectory()
        {
            if (rows == null || entries == null || sessionActivity is not { } activity) return;
            location.Text = directory;
            rows.RemoveAllViews();
            foreach (var item in entries.OrderBy(item => !item.IsDirectory).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var row = activity.Row();
                var name = activity.ActionButton(item.Name,
                    () => { if (item.IsDirectory) OpenDirectory(item.FullName); else _ = Download(item); },
                    icon: item.IsDirectory ? Symbol.Folder : Symbol.File, alignStart: true);
                row.AddView(name, activity.Share());
                activity.Space(row, 6);
                var menu = activity.MenuButton("Действия для " + item.Name, () =>
                {
                    var actions = new List<(int, string, Action)>();
                    if (!item.IsDirectory) actions.Add((Symbol.Download, "На телефон", () => _ = Download(item)));
                    actions.Add((Symbol.Edit, "Переименовать", () => _ = Rename(item)));
                    actions.Add((Symbol.Trash, "Удалить", () => _ = Delete(item)));
                    return actions.ToArray();
                });
                row.AddView(menu, new LinearLayout.LayoutParams(activity.Dp(48), -2));
                rows.AddView(row, activity.Match());
                activity.Space(rows, 5);
            }
            if (entries.Count == 0) rows.AddView(activity.Label("Папка пуста", muted: true));
        }

        private Task Download(ISftpFile item) => Run(async token =>
        {
            var uri = await AskSessionUi(token, activity => activity.PickDocument(true, item.Name));
            if (uri == null) return;
            IsTransferring = true;
            await Task.Run(async () =>
            {
                using var output = Application.Context.ContentResolver!.OpenOutputStream(uri, "wt") ?? throw new IOException("Файл недоступен.");
                await client.DownloadFileAsync(item.FullName, output, token);
            }, token);
        });

        private Task Upload() => Run(async token =>
        {
            var uri = await AskSessionUi(token, activity => activity.PickDocument(false, mime: "*/*"));
            if (uri == null) return;
            string name;
            using (ICursor cursor = Application.Context.ContentResolver!.Query(uri, [IOpenableColumns.DisplayName], null, null, null))
                name = cursor?.MoveToFirst() == true ? cursor.GetString(0) : null;
            string target = Child(name);
            bool exists = await client.ExistsAsync(target, token);
            if (exists && !await AskSessionUi(token, activity => activity.Confirm("Заменить файл?", name, "Заменить"))) return;
            IsTransferring = true;
            string temp = Child(".remote-manager-" + Guid.NewGuid().ToString("N"));
            await Task.Run(async () =>
            {
                try
                {
                    using var input = Application.Context.ContentResolver!.OpenInputStream(uri) ?? throw new IOException("Файл недоступен.");
                    await client.UploadFileAsync(input, temp, canOverride: false, uploadProgress: null, cancellationToken: token);
                    if (exists) client.RenameFile(temp, target, isPosix: true);
                    else await client.RenameFileAsync(temp, target, token);
                }
                finally
                {
                    try { await client.DeleteFileAsync(temp, CancellationToken.None); }
                    catch (Renci.SshNet.Common.SshException) { }
                }
            }, token);
            await Load(directory, token);
        });

        private Task CreateDirectory() => Run(async token =>
        {
            string name = await AskSessionUi(token, activity => activity.Prompt("Новая папка", "Название", secret: false));
            if (name == null) return;
            await client.CreateDirectoryAsync(Child(name), token);
            await Load(directory, token);
        });

        private Task Rename(ISftpFile item) => Run(async token =>
        {
            string name = await AskSessionUi(token, activity => activity.Prompt("Переименовать", "Новое название", secret: false));
            if (name == null) return;
            string path = Child(name);
            if (await client.ExistsAsync(path, token)) throw new IOException("Файл или папка с таким именем уже существует.");
            await client.RenameFileAsync(item.FullName, path, token);
            await Load(directory, token);
        });

        private Task Delete(ISftpFile item) => Run(async token =>
        {
            if (!await AskSessionUi(token, activity => activity.Confirm("Удалить с сервера?", item.FullName, "Удалить"))) return;
            if (item.IsDirectory && !item.IsSymbolicLink) await client.DeleteDirectoryAsync(item.FullName, token);
            else await client.DeleteFileAsync(item.FullName, token);
            await Load(directory, token);
        });

        private static string Parent(string path)
        {
            if (path == null) return null;
            int slash = path.TrimEnd('/').LastIndexOf('/');
            return slash <= 0 ? "/" : path[..slash];
        }

        private string Child(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Any(char.IsControl))
                throw new ArgumentException("Введите имя без разделителей пути.");
            return directory.TrimEnd('/') + "/" + name;
        }

        private async Task Run(Func<CancellationToken, Task> work)
        {
            if (busy || closed || (!opening && client?.IsConnected != true)) return;
            busy = true;
            SetStatus("Выполняется…");
            try { await work(cancellation.Token); }
            catch (Exception error) when (closed || error is OperationCanceledException) { }
            catch (Exception error) { sessionActivity?.Message("Файлы", error.Message); }
            finally
            {
                busy = IsTransferring = false;
                if (closed) Release();
                else if (client?.IsConnected == true) SetStatus("");
                else
                {
                    SetStatus("Сеанс завершён");
                    ReleaseRoute();
                }
                SessionService.Update();
            }
        }

        private void SetStatus(string message)
        {
            statusMessage = message;
            if (status != null) status.Text = message;
        }

        private void ReleaseRoute()
        {
            if (released) return;
            released = true;
            client = null;
            _ = Task.Run(route.Dispose);
        }

        private void Release()
        {
            ReleaseRoute();
            cancellation.Dispose();
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            cancellation.Cancel();
            Detach();
            if (!busy) Release();
            SessionService.Update();
        }
    }
}

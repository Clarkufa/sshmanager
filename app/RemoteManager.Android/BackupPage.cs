using Android.Widget;
using SshManager;

namespace RemoteManager.Mobile;

public sealed partial class MainActivity
{
    private async Task ImportBackup()
    {
        if (archiveBusy) return;
        archiveBusy = true;
        Dictionary<string, byte[]> entries = null;
        try
        {
            var uri = await PickDocument(false, mime: "*/*");
            if (uri == null) return;
            bool secured = await Task.Run(() =>
            {
                using var input = ContentResolver!.OpenInputStream(uri) ?? throw new IOException("Резервная копия недоступна.");
                return BackupArchive.IsProtected(input);
            });
            string password = secured ? await Prompt("Пароль резервной копии", "Пароль") : null;
            if (secured && password == null) return;
            using var plan = await Task.Run(() =>
            {
                using var input = ContentResolver!.OpenInputStream(uri) ?? throw new IOException("Резервная копия недоступна.");
                entries = BackupArchive.Read(input, password);
                return new BackupRestore(entries, catalog.SshDirectory, catalog.TabsFile);
            });
            if (plan.ChangeCount == 0 && plan.PasswordCount == 0)
            {
                Message("Импорт резервной копии", "Данные из резервной копии уже восстановлены.");
                return;
            }
            var incoming = ReadCatalogKeys(entries);
            int outside = catalog.Servers.Count(item => !incoming.Contains(item.Key));
            string summary = $"Подключений в архиве: {incoming.Count}\nСохранённых паролей: {plan.PasswordCount}\nЗаменяемых файлов: {plan.ReplaceCount}";
            if (outside != 0)
                summary += $"\nПодключений в текущем каталоге, отсутствующих в архиве: {outside}";
            if (plan.ReplaceCount > 0)
                summary += "\n\nБудет восстановлен каталог из архива. Предыдущие версии файлов будут сохранены на телефоне.";
            if (!await Confirm("Импортировать резервную копию?", summary, "Импортировать")) return;
            await Task.Run(plan.Apply);
            catalog.Load();
            ShowServers();
            Toast.MakeText(this, "Резервная копия восстановлена.", ToastLength.Short)!.Show();
        }
        catch (Exception error) { Message("Импорт резервной копии", error.Message); }
        finally
        {
            if (entries != null)
                foreach (var bytes in entries.Values) Array.Clear(bytes);
            archiveBusy = false;
        }
    }

    private static HashSet<string> ReadCatalogKeys(Dictionary<string, byte[]> entries)
    {
        var config = new ConfigDocument(ConfigFile.Decode(entries[BackupSnapshot.ConfigEntry]));
        using var settings = new MemoryStream(entries[BackupSnapshot.TabsEntry], writable: false);
        var groups = GroupFile.Parse(settings);
        return config.Connections().Select(item => Groups.Key(item.Alias))
            .Concat(groups.Desktops.Select(Groups.Key))
            .Concat(groups.Vnc.Select(Groups.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task ExportBackup()
    {
        if (archiveBusy) return;
        archiveBusy = true;
        try
        {
            string password = await Prompt("Защита резервной копии", "Пароль резервной копии", newPassword: true);
            if (password == null) return;
            // Prepare the full archive before creating a document, so input errors do not leave partial backups.
            using var prepared = await Task.Run(() =>
            {
                var snapshot = new BackupSnapshot(catalog.SshDirectory, catalog.TabsFile);
                var output = new MemoryStream();
                try
                {
                    snapshot.AddPasswords();
                    snapshot.AddDesktopPasswords(out _);
                    BackupArchive.Write(output, snapshot.Files, password);
                    output.Position = 0;
                    return output;
                }
                catch { output.Dispose(); throw; }
                finally
                {
                    foreach (var bytes in snapshot.Files.Values) Array.Clear(bytes);
                    snapshot.Files.Clear();
                }
            });
            var uri = await PickDocument(true, $"remote-manager-{DateTime.Now:yyyyMMdd-HHmmss}.sshbackup");
            if (uri == null) return;
            await Task.Run(async () =>
            {
                using var output = ContentResolver!.OpenOutputStream(uri, "wt") ?? throw new IOException("Не удалось открыть выбранный файл.");
                await prepared.CopyToAsync(output);
            });
            Toast.MakeText(this, "Резервная копия сохранена.", ToastLength.Short)!.Show();
        }
        catch (Exception error) { Message("Экспорт резервной копии", error.Message); }
        finally { archiveBusy = false; }
    }
}

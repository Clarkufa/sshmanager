using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using RemoteManager.Catalog;
using SshManager;

namespace RemoteManager.Ui;

/// <summary>
/// «Экспорт резервной копии» and «Импорт резервной копии» (1.x BackupCommands): a protected .sshbackup with the saved
/// SSH, RDP and VNC passwords, or a .zip without them. The archive format and restore rules are the shared 1.x ones,
/// so copies made in 1.x and in 2.0 open in both.
/// </summary>
internal static class Backups
{
    private static readonly CatalogKind[] Protocols = { CatalogKind.Ssh, CatalogKind.Rdp, CatalogKind.Vnc };

    private static readonly FilePickerFileType[] Types =
    {
        new("Защищённая копия") { Patterns = new[] { "*.sshbackup" } },
        new("Архив ZIP") { Patterns = new[] { "*.zip" } },
    };

    public static bool IsBackupError(Exception error) =>
        SshManager.Theme.IsFileError(error) || error is InvalidDataException or CryptographicException or ArgumentException or NotSupportedException or System.Xml.XmlException;

    public static async Task Export(Window owner, ServerCatalog catalog, string path = null, string password = null, bool quiet = false)
    {
        if (path == null)
        {
            var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Экспорт резервной копии", FileTypeChoices = Types, DefaultExtension = "sshbackup",
                SuggestedFileName = "remote-manager-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".sshbackup", ShowOverwritePrompt = true,
            });
            path = file?.TryGetLocalPath();
            if (path == null) return;
        }
        string extension = Path.GetExtension(path);
        bool protect = extension.Equals(".sshbackup", StringComparison.OrdinalIgnoreCase);
        if (!protect && !extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Укажите расширение .sshbackup или .zip.");
        if (protect && password == null)
        {
            password = await PasswordDialog.Ask(owner, creating: true);
            if (password == null) return;
        }
        int ssh = 0, desktops = 0, vnc = 0;
        var snapshot = await Task.Run(() =>
        {
            var copy = new BackupSnapshot(catalog.SshDirectory, catalog.TabsFile);
            try
            {
                if (protect)
                {
                    ssh = copy.AddPasswords();
                    desktops = copy.AddDesktopPasswords(out vnc);
                }
                BackupArchive.Write(path, copy.Files, password);
                return copy;
            }
            finally { BackupSnapshot.ClearPasswords(copy.Files); }
        });
        string result = path + "\n\nФайлов ключей и сертификатов: " + snapshot.KeyCount;
        if (snapshot.OmittedCount > 0) result += "\nСсылок на файлы, которые не удалось включить: " + snapshot.OmittedCount;
        result += protect ? "\nСохранённых паролей SSH: " + ssh + ", RDP: " + desktops + ", VNC: " + vnc : "\nZIP сохраняет подключения без паролей SSH, RDP и VNC.";
        if (!quiet) await AskDialog.Show(owner, "Резервная копия сохранена", result, "Готово");
    }

    /// <summary>Returns true when files or passwords were restored (the window then reloads).</summary>
    public static async Task<bool> Import(Window owner, ServerCatalog catalog, string path = null, string password = null, bool confirmed = false)
    {
        if (path == null)
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Импорт резервной копии", FileTypeFilter = Types });
            path = files.FirstOrDefault()?.TryGetLocalPath();
            if (path == null) return false;
        }
        if (password == null && await Task.Run(() => BackupArchive.IsProtected(path)))
        {
            password = await PasswordDialog.Ask(owner, creating: false);
            if (password == null) return false;
        }
        using var plan = await Task.Run(() =>
        {
            var entries = BackupArchive.Read(path, password);
            try { return new BackupRestore(entries, catalog.SshDirectory, catalog.TabsFile); }
            finally { BackupSnapshot.ClearPasswords(entries); }
        });
        if (plan.ChangeCount == 0 && plan.PasswordCount == 0)
        {
            if (!confirmed) await AskDialog.Show(owner, "Импорт резервной копии", "Данные из резервной копии уже восстановлены.", "Готово");
            return false;
        }
        string summary = "Новых файлов: " + (plan.ChangeCount - plan.ReplaceCount) + "\nЗаменяемых файлов: " + plan.ReplaceCount;
        foreach (var kind in Protocols)
        {
            int count = plan.CountPasswords(kind);
            if (count == 0) continue;
            int replaced = plan.CountReplacedPasswords(kind);
            string protocol = kind.ToString().ToUpperInvariant();
            summary += "\nНовых " + protocol + "-паролей: " + (count - replaced) + ", заменяемых: " + replaced;
        }
        if (plan.ReplaceCount > 0)
        {
            summary += "\n\nПредыдущие версии этих файлов будут сохранены:\n" + string.Join("\n", plan.Replacements.Take(7));
            if (plan.ReplaceCount > 7) summary += "\nИ ещё " + (plan.ReplaceCount - 7);
        }
        if (!confirmed && await AskDialog.Show(owner, "Импортировать резервную копию?", summary, "Импортировать", "Отмена") != 0) return false;
        var previous = await Task.Run(() => plan.Apply());
        string result = "Резервная копия восстановлена.";
        if (plan.PasswordCount > 0)
            result += "\nВосстановлено паролей " + string.Join(", ", Protocols.Select(kind => kind.ToString().ToUpperInvariant() + ": " + plan.CountPasswords(kind)));
        if (previous.Count > 0) result += "\n\nПредыдущие файлы сохранены здесь:\n" + string.Join("\n", previous);
        if (!confirmed) await AskDialog.Show(owner, "Импорт резервной копии", result, "Готово");
        return true;
    }

    /// <summary>The archive password: twice when creating a protected copy.</summary>
    private sealed class PasswordDialog : Dialog
    {
        private readonly TextBox password = Input().With(box => box.PasswordChar = '•');
        private readonly TextBox again = Input().With(box => box.PasswordChar = '•');
        private readonly bool creating;
        private string result;

        private PasswordDialog(Window owner, bool creating) : base(owner, 460)
        {
            this.creating = creating;
            SetHeading(creating ? "Защита резервной копии" : "Пароль резервной копии",
                creating ? "Защищённая копия включает сохранённые пароли SSH, RDP и VNC." : null);
            var body = new StackPanel { Spacing = 14, Children = { Field("Пароль", password) } };
            if (creating) body.Children.Add(Field("Повторите пароль", again));
            SetBody(body);
            SetButtons(creating ? "Сохранить" : "Продолжить");
            Opened += (_, _) => password.Focus();
        }

        protected override void Save()
        {
            if (string.IsNullOrEmpty(password.Text)) throw new ArgumentException("Введите пароль.");
            if (creating && password.Text != again.Text) throw new ArgumentException("Пароли не совпадают.");
            result = password.Text;
        }

        public static async Task<string> Ask(Window owner, bool creating)
        {
            var dialog = new PasswordDialog(owner, creating);
            await dialog.ShowDialog(owner);
            return dialog.result;
        }
    }
}

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using RemoteManager.Catalog;
using SshManager;

namespace RemoteManager.Ui;

/// <summary>
/// «Импорт из других программ» (1.x ImportDialog, src/Extras.cs Importers): PuTTY sessions (Windows), a mRemoteNG
/// confCons.xml or a MobaXterm .mxtsessions/.ini. SSH entries go to ~/.ssh/config, RDP and VNC to tabs.xml, into
/// the chosen tab. Passwords are never imported: the other programs keep them encrypted.
/// </summary>
internal sealed class ImportDialog : Dialog
{
    private readonly ServerCatalog catalog;
    private readonly StackPanel rows = new() { Spacing = 2 };
    private readonly TextBlock status = UiKit.Text("Выберите источник. Пароли из других программ не переносятся.", 12, color: "Muted").With(text => text.TextWrapping = TextWrapping.Wrap);
    private readonly List<(CheckBox Box, FoundConnection Item)> found = new();
    private readonly SelectBox tab;
    private readonly List<string> tabIds = new() { null };

    /// <summary>What happened, for the window to show after saving.</summary>
    public string Report { get; private set; }

    public ImportDialog(Window owner, ServerCatalog catalog) : base(owner, 720)
    {
        this.catalog = catalog;
        tabIds.AddRange(catalog.Groups.Items.Select(group => group.Id));
        tab = Choice(new[] { "Без вкладки" }.Concat(catalog.Groups.Items.Select(group => group.Name)), 0);
        var sources = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        if (OperatingSystem.IsWindows())
        {
            var putty = new Button { Content = "PuTTY", Classes = { "outline" }, Height = 34, Padding = new Thickness(14, 0) };
            putty.Click += (_, _) => ShowFound(Read(Importers.PuTTY));
            sources.Children.Add(putty);
        }
        var file = new Button { Content = "Файл mRemoteNG или MobaXterm…", Classes = { "outline" }, Height = 34, Padding = new Thickness(14, 0) };
        file.Click += async (_, _) => await ChooseFile();
        sources.Children.Add(file);
        var frame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Height = 280,
            Child = new ScrollViewer { Content = rows, Padding = new Thickness(6) } }.Res(Border.BorderBrushProperty, "Line");
        SetHeading("Импорт из других программ", "SSH-серверы добавляются в ~/.ssh/config, RDP и VNC — в настройки приложения.");
        SetBody(new StackPanel { Spacing = 12, Children = { sources, frame, status, Field("Вкладка для новых серверов", tab) } });
        SetButtons("Импортировать");
    }

    private List<FoundConnection> Read(Func<List<FoundConnection>> source)
    {
        try { return source(); }
        catch (Exception error) when (SshManager.Theme.IsFileError(error) || error is System.Xml.XmlException || error is System.Security.SecurityException || error is ArgumentException)
        {
            status.Text = "Не удалось прочитать подключения. " + error.Message;
            return null;
        }
    }

    private async Task ChooseFile()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Файл подключений",
            FileTypeFilter = new[]
            {
                new FilePickerFileType("mRemoteNG и MobaXterm") { Patterns = new[] { "*.xml", "*.mxtsessions", "*.ini" } },
                new FilePickerFileType("Все файлы") { Patterns = new[] { "*" } },
            },
        });
        string local = files.FirstOrDefault()?.TryGetLocalPath();
        if (local != null) ShowFound(Read(() => Importers.Read(local)));
    }

    internal void ShowFound(List<FoundConnection> items)
    {
        if (items == null) return;
        rows.Children.Clear();
        found.Clear();
        foreach (var item in items)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("48,*,2*,90"), ColumnSpacing = 10 };
            grid.Children.Add(UiKit.Chip(item.Protocol));
            var name = UiKit.Text(item.Name, 13, FontWeight.Medium).With(text => text.TextTrimming = TextTrimming.CharacterEllipsis);
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);
            var address = UiKit.Text(item.Address, 12, color: "Muted").With(text => text.TextTrimming = TextTrimming.CharacterEllipsis);
            Grid.SetColumn(address, 2);
            grid.Children.Add(address);
            var source = UiKit.Text(item.Source, 12, color: "Muted");
            Grid.SetColumn(source, 3);
            grid.Children.Add(source);
            var box = new CheckBox { Content = grid, IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            rows.Children.Add(box);
            found.Add((box, item));
        }
        status.Text = items.Count == 0 ? "Подключений не найдено." : "Найдено подключений: " + items.Count + ". Снимите отметку с тех, что не нужны.";
    }

    protected override void Save()
    {
        var chosen = found.Where(entry => entry.Box.IsChecked == true).Select(entry => entry.Item).ToList();
        if (chosen.Count == 0) throw new ArgumentException("Отметьте подключения для импорта.");
        Report = Apply(catalog, chosen, tabIds[Math.Max(0, tab.SelectedIndex)]);
    }

    /// <summary>The 1.x import (ConnectionsWindow.ImportOther): free aliases for SSH, new profiles for RDP and VNC.</summary>
    internal static string Apply(ServerCatalog catalog, List<FoundConnection> chosen, string tabId)
    {
        int added = 0;
        var problems = new List<string>();
        var ssh = chosen.Where(item => !item.Rdp && !item.Vnc).ToList();
        if (ssh.Count > 0)
        {
            var file = new ConfigFile(catalog.ConfigPath);
            var document = file.Load();
            var aliases = new List<string>();
            foreach (var item in ssh)
            {
                string alias = QuickTarget.Alias(item.Name, document.Connections().Select(connection => connection.Alias));
                try
                {
                    document.Update(null, new ConnectionValues
                    {
                        Alias = alias, HostName = item.Host, User = item.User,
                        Port = item.Port == 22 ? "" : item.Port.ToString(CultureInfo.InvariantCulture), Keys = new List<Identity>(), Forwards = new List<string>(),
                    });
                    aliases.Add(alias);
                }
                catch (ArgumentException error) { problems.Add(item.Name + ": " + error.Message); }
            }
            file.Save(document);
            added += aliases.Count;
            if (tabId != null && aliases.Count > 0) new GroupFile(catalog.TabsFile).Update(groups => { foreach (var alias in aliases) groups.Move(alias, tabId); });
        }
        var desktops = new List<RdpProfile>();
        var vnc = new List<VncProfile>();
        foreach (var item in chosen.Where(item => item.Rdp || item.Vnc))
        {
            string name = item.Name.Length > 80 ? item.Name[..80] : item.Name;
            try
            {
                if (item.Rdp) desktops.Add(new RdpProfile(Guid.NewGuid().ToString("N"), name, item.Host, item.Port, item.User, item.Domain, tabId));
                else vnc.Add(new VncProfile(Guid.NewGuid().ToString("N"), name, item.Host, item.Port, item.User, tabId));
            }
            catch (ArgumentException error) { problems.Add(item.Name + ": " + error.Message); }
        }
        if (desktops.Count + vnc.Count > 0)
        {
            new GroupFile(catalog.TabsFile).Update(groups =>
            {
                foreach (var profile in desktops) groups.SaveDesktop(profile, false);
                foreach (var profile in vnc) groups.SaveVnc(profile, false);
            });
            added += desktops.Count + vnc.Count;
        }
        string report = "Импортировано подключений: " + added + ".";
        if (problems.Count > 0) report += "\n\nНе импортированы:\n" + string.Join("\n", problems.Take(10));
        return report;
    }
}

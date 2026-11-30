using Avalonia.Controls;
using RemoteManager.Catalog;
using SshManager;

namespace RemoteManager.Ui;

/// <summary>«Новая команда»: a saved command for the «Команды» menu and the palette (tabs.xml, shared with 1.x).</summary>
internal sealed class SnippetDialog : Dialog
{
    private readonly ServerCatalog catalog;
    private readonly TextBox name = Input("", "Перезапуск nginx");
    private readonly TextBox command = Input("", "sudo systemctl restart nginx");

    public SnippetDialog(Window owner, ServerCatalog catalog, string text = "") : base(owner, 520)
    {
        this.catalog = catalog;
        command.Text = text;
        command.AcceptsReturn = true;
        command.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        command.Height = 110;
        command.VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Top;
        command.FontFamily = new Avalonia.Media.FontFamily("JetBrains Mono, Cascadia Mono, Consolas, Menlo, monospace");
        SetHeading("Новая команда", "Команда отправляется в терминал и выполняется, как если бы её набрали вручную.");
        SetBody(new StackPanel { Spacing = 14, Children = { Field("Название", name), Field("Команда", command, "Несколько строк — несколько команд подряд.") } });
        SetButtons("Сохранить");
        Opened += (_, _) => name.Focus();
    }

    internal string SubmitForTest(string title, string text)
    {
        name.Text = title;
        command.Text = text;
        Submit();
        return Saved ? null : ErrorText ?? "not saved";
    }

    protected override void Save()
    {
        var snippet = new Snippet(name.Text, command.Text);
        new GroupFile(catalog.TabsFile).Update(groups => groups.Snippets.Add(snippet));
    }
}

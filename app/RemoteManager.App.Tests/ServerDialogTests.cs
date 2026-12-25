using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RemoteManager.Catalog;
using RemoteManager.Terminal;
using RemoteManager.Ui;
using SshManager;
using Xunit;

namespace RemoteManager.Tests;

/// <summary>The server dialog with a catalog in a temporary folder and passwords in memory.</summary>
public class ServerDialogTests : IDisposable
{
    private sealed class MemoryStore : ICredentialStore
    {
        public readonly Dictionary<string, byte[]> Items = new();
        public byte[] Read(string name) => Items.TryGetValue(name, out var secret) ? (byte[])secret.Clone() : null;
        public void Write(string name, string user, byte[] secret) => Items[name] = (byte[])secret.Clone();
        public void Delete(string name) => Items.Remove(name);
    }

    private readonly string folder = Directory.CreateTempSubdirectory("rm-dialog-").FullName;
    private readonly ICredentialStore previousStore = SshPasswords.Store;
    private readonly MemoryStore store = new();
    private readonly ServerCatalog catalog;

    public ServerDialogTests()
    {
        SshPasswords.Store = store;
        catalog = new ServerCatalog(folder, Path.Combine(folder, "tabs.xml"));
        catalog.Load();
    }

    public void Dispose()
    {
        SshPasswords.Store = previousStore;
        Directory.Delete(folder, true);
    }

    private ServerItem Server(string name) => catalog.Servers.Single(item => item.Name == name);

    private string Save(string name, string host = "10.0.0.1", string user = "root", string password = "", ServerItem editing = null, ServerKind kind = ServerKind.Ssh)
    {
        var dialog = new ServerDialog(null, catalog, editing, kind);
        dialog.PasswordForTest = password;
        string problem = dialog.SubmitForTest(name, host, "", user, 0);
        catalog.Load();
        return problem;
    }

    private void Delete(string name)
    {
        new ServerDialog(null, catalog, Server(name)).DeleteForTest();
        catalog.Load();
    }

    private string Password(string name)
    {
        var secret = SshPasswords.Read(PasswordTarget.From(Server(name).Ssh));
        return secret == null ? null : Encoding.UTF8.GetString(secret);
    }

    [AvaloniaFact]
    public void RenamingKeepsThePasswordAndTheFavorite()
    {
        Assert.Null(Save("alpha", password: "secret"));
        new GroupFile(catalog.TabsFile).Update(groups => groups.ToggleFavorite(Server("alpha").Key));
        catalog.Load();
        Assert.Null(Save("beta", editing: Server("alpha")));
        Assert.Equal("secret", Password("beta"));
        Assert.Single(store.Items);
        Assert.True(Server("beta").Favorite);
    }

    [AvaloniaFact]
    public void AnotherAddressDoesNotGetTheOldPassword()
    {
        Assert.Null(Save("alpha", password: "secret"));
        Assert.Null(Save("alpha", host: "10.0.0.2", editing: Server("alpha")));
        Assert.Null(Password("alpha"));
        Assert.Empty(store.Items);
    }

    [AvaloniaFact]
    public void EditingWithoutAPasswordKeepsIt()
    {
        Assert.Null(Save("alpha", password: "secret"));
        Assert.Null(Save("alpha", editing: Server("alpha")));
        Assert.Equal("secret", Password("alpha"));
    }

    [AvaloniaTheory]
    [InlineData(nameof(ServerKind.Ssh))]
    [InlineData(nameof(ServerKind.Rdp))]
    [InlineData(nameof(ServerKind.Vnc))]
    public void DeletingForgetsThePasswordAndTheFavorite(string kind)
    {
        Assert.Null(Save("alpha", password: "secret", kind: Enum.Parse<ServerKind>(kind)));
        Assert.Single(store.Items);
        new GroupFile(catalog.TabsFile).Update(groups => groups.ToggleFavorite(Server("alpha").Key));
        Delete("alpha");
        Assert.Empty(catalog.Servers);
        Assert.Empty(store.Items);
        Assert.Empty(catalog.Groups.Favorites);
    }

    [AvaloniaFact]
    public void APasswordWithoutAUserIsRefusedBeforeSaving()
    {
        Assert.Contains("пользователя", Save("alpha", user: "", password: "secret"));
        Assert.Empty(catalog.Servers);
        Assert.Null(Save("alpha", user: ""));
    }

    private static void Settle()
    {
        for (int i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Typing in an open list filters it; Enter and Esc there do not save or close the dialog.</summary>
    [AvaloniaFact]
    public void DropDownListsHaveASearchBox()
    {
        foreach (string name in new[] { "gamma", "beta", "alpha" }) Assert.Null(Save(name));
        var dialog = new ServerDialog(null, catalog);
        bool closed = false;
        dialog.Closed += (_, _) => closed = true;
        dialog.Show();
        Settle();
        Assert.Empty(dialog.GetVisualDescendants().OfType<ComboBox>());
        var jump = dialog.GetVisualDescendants().OfType<PickerBox>().Single(box => box.Labels.Contains("Другой адрес…"));

        void Press(Key key)
        {
            jump.QueryForTest.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = jump.QueryForTest });
            Settle();
        }

        jump.Open();
        Settle();
        Assert.True(jump.QueryForTest.IsFocused);
        Assert.Equal(["Напрямую", "alpha", "beta", "gamma", "Другой адрес…"], jump.ShownForTest);
        jump.QueryForTest.Text = "BET";
        Settle();
        Assert.Equal(["beta", "Другой адрес…"], jump.ShownForTest);
        Press(Key.Enter);
        Assert.Equal("beta", jump.Value);
        Assert.False(jump.IsOpenForTest);

        jump.Open();
        jump.QueryForTest.Text = "нет такого";
        Settle();
        Assert.Contains(jump.QueryForTest.GetVisualAncestors().OfType<SelectBox.SelectList>().Single().GetVisualDescendants().OfType<TextBlock>(),
            text => text.Text == "Ничего не найдено");
        Press(Key.Escape);
        Assert.False(jump.IsOpenForTest);
        Assert.Equal("beta", jump.Value);
        Assert.False(closed);
        dialog.Close();
    }

    [Fact]
    public void PastedTextCannotPressKeys()
    {
        Assert.Equal("ls\rpwd\t1", TerminalScreen.PreparePaste("ls\r\npwd\t1"));
        Assert.Equal("arm -rf x\r", TerminalScreen.PreparePaste("a\x1b[201~rm -rf x\n\x03\u009b201~\x1b"));
        Assert.Equal("", TerminalScreen.PreparePaste(null));
    }
}

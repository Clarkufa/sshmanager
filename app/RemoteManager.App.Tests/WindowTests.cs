using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RemoteManager.Ui;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(RemoteManager.Tests.TestApp))]

namespace RemoteManager.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).WithInterFont();
}

/// <summary>
/// The 2.0 window with the demo servers, driven by mouse input the way a user does it (Avalonia.Headless: real
/// events, no screen). These are the things 2.0.0 shipped broken: the start page did not scroll, a double click on a
/// server opened nothing, right clicks had no menus, «×» left the session running.
/// </summary>
public class WindowTests : IDisposable
{
    private static readonly string Root = FindRoot();
    private readonly string settings = Path.Combine(Path.GetTempPath(), "rm-ui-" + Guid.NewGuid().ToString("N"));
    private readonly MainWindow window;

    public WindowTests()
    {
        MainWindow.NoPromptsForTests = true;
        CopyFolder(Path.Combine(Root, "app", "demo", "settings"), settings);
        window = new MainWindow(new[] { "--ssh-dir", Path.Combine(Root, "app", "demo", "ssh"), "--settings-dir", settings, "--no-status" }) { Width = 1280, Height = 720 };
        window.Show();
        Settle();
    }

    public void Dispose()
    {
        window.Close();
        try { Directory.Delete(settings, true); } catch (IOException) { }
    }

    private static string FindRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "app", "demo", "ssh", "config"))) folder = folder.Parent;
        return folder?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    }

    private static void Settle()
    {
        for (int i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private T Find<T>() where T : Visual => window.GetVisualDescendants().OfType<T>().First();

    private Point Center(Visual control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window) ?? throw new InvalidOperationException();

    private Button ServerRow(string name) => Find<ServerColumn>().GetVisualDescendants().OfType<Button>()
        .First(button => button.Classes.Contains("row") && button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.EndsWith(name) == true));

    private void Click(Point point, MouseButton button = MouseButton.Left)
    {
        window.MouseDown(point, button);
        window.MouseUp(point, button);
        Settle();
    }

    [AvaloniaFact]
    public void SessionsColumnHidesAndStaysHidden()
    {
        var sessions = Find<SessionsColumn>();
        var hide = sessions.GetVisualDescendants().OfType<Button>().First(button => Equals(button.Content, "‹"));
        Click(Center(hide));
        Assert.False(sessions.IsVisible);
        Assert.Contains("sessions-hidden", File.ReadAllLines(Path.Combine(settings, "ui-2.flags")));
    }

    [AvaloniaFact]
    public void ServerDialogSwitchesBetweenTypes()
    {
        var dialog = new ServerDialog(window, Find<ServerColumn>().Catalog);
        dialog.Show(window);
        Settle();
        foreach (var kind in new[] { "RDP", "VNC", "SSH", "RDP" })
        {
            var segment = dialog.GetVisualDescendants().OfType<Button>().First(button => Equals(button.Content, kind));
            dialog.MouseDown(segment.TranslatePoint(new Point(segment.Bounds.Width / 2, segment.Bounds.Height / 2), dialog)!.Value, MouseButton.Left);
            dialog.MouseUp(segment.TranslatePoint(new Point(segment.Bounds.Width / 2, segment.Bounds.Height / 2), dialog)!.Value, MouseButton.Left);
            Settle();
        }
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Домен"); // the RDP form
        dialog.Close();
    }

    [AvaloniaFact]
    public void ServerDialogOffersServersKeysAndForwards()
    {
        var dialog = new ServerDialog(window, Find<ServerColumn>().Catalog);
        dialog.Show(window);
        Settle();
        var pickers = dialog.GetVisualDescendants().OfType<PickerBox>().ToList();
        Assert.Equal(2, pickers.Count); // «Ключ» and «Переход через»
        var jumpChoices = pickers[1].Items.OfType<ComboBoxItem>().Select(item => item.Content as string).ToList();
        Assert.Contains("Напрямую", jumpChoices);
        Assert.Contains("bastion", jumpChoices);
        Assert.Contains("Другой адрес…", jumpChoices);
        pickers[1].Value = "bastion";
        Assert.Equal("bastion", pickers[1].Value);
        var list = dialog.GetVisualDescendants().OfType<ForwardList>().First();
        var add = list.GetVisualDescendants().OfType<Button>().First(button => Equals(button.Content, "+ Добавить проброс"));
        dialog.MouseDown(add.TranslatePoint(new Point(5, 5), dialog)!.Value, MouseButton.Left);
        dialog.MouseUp(add.TranslatePoint(new Point(5, 5), dialog)!.Value, MouseButton.Left);
        Settle();
        Assert.Contains(list.GetVisualDescendants().OfType<TextBox>(), box => box.Watermark == "8080 localhost:80");
        dialog.Close();
    }

    [AvaloniaFact]
    public void StartPageScrollsWithTheWheel()
    {
        var start = Find<StartPage>();
        Assert.True(start.Extent.Height > start.Viewport.Height, $"extent {start.Extent}, viewport {start.Viewport}");
        window.MouseWheel(Center(start), new Vector(0, -3));
        Settle();
        Assert.True(start.Offset.Y > 0, "the cards did not scroll");
    }

    [AvaloniaFact]
    public void DoubleClickOnAServerOpensIt()
    {
        var column = Find<ServerColumn>();
        int opened = 0;
        column.Open += _ => opened++;
        var point = Center(ServerRow("db-main"));
        Click(point);
        Click(point);
        Assert.Equal(1, opened);
    }

    [AvaloniaFact]
    public void RightClickOnAServerAsksForItsMenu()
    {
        var column = Find<ServerColumn>();
        string asked = null;
        column.ServerMenuRequested += (item, _) => asked = item.Name;
        Click(Center(ServerRow("office-pc")), MouseButton.Right);
        Assert.Equal("office-pc", asked);
    }

    [AvaloniaFact]
    public void SessionsHaveAMenuAndCloseWithThePanel()
    {
        // An RDP server: its session appears on every system without the pty helper the test folder lacks
        // (it ends at once there, which is fine for the menu and «×»).
        Click(Center(ServerRow("office-pc")));
        Click(Center(ServerRow("office-pc")));
        var sessions = Find<SessionsColumn>();
        var row = sessions.GetVisualDescendants().OfType<Button>().First(button => button.Classes.Contains("row"));
        bool asked = false;
        sessions.MenuRequested += (_, _) => asked = true;
        Click(Center(row), MouseButton.Right);
        Assert.True(asked, "no menu on a session");
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); // close the menu, as a user would
        Settle();

        var panel = Find<WorkspacePanel>();
        var close = panel.GetVisualDescendants().OfType<Button>().First(button => Equals(button.Content, "×"));
        var at = Center(close);
        int clicks = 0;
        close.Click += (_, _) => clicks++;
        Click(at);
        Assert.True(clicks == 1, "the close button got " + clicks + " clicks from the mouse");
        Assert.True(window.GetVisualDescendants().OfType<WorkspacePanel>().Count() == 0, $"close at {at}, bounds {close.Bounds}, visible {close.IsEffectivelyVisible}, hit {window.InputHitTest(at)?.GetType().Name} / {(window.InputHitTest(at) as Visual)?.GetVisualAncestors().OfType<Button>().FirstOrDefault()?.Content}");
        Assert.Empty(window.GetVisualDescendants().OfType<WorkspacePanel>());
        Assert.DoesNotContain(sessions.GetVisualDescendants().OfType<Button>(), button => button.Classes.Contains("row"));
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace RemoteManager.Ui;

/// <summary>
/// A short question in the 2.0 style: text, optionally a answerBox (rename, new folder), and buttons. The first button
/// is the main one; the result is its index, or −1 when closed.
/// </summary>
internal sealed class AskDialog : Dialog
{
    private readonly TextBox answerBox;
    private int choice = -1;

    public int Choice => choice;
    public string Answer => answerBox?.Text?.Trim() ?? "";

    private AskDialog(Window owner, string title, string text, string[] buttons, string fieldValue) : base(owner, 460)
    {
        SetHeading(title, text);
        if (fieldValue != null)
        {
            answerBox = Input(fieldValue);
            SetBody(answerBox);
            Opened += (_, _) => { answerBox.Focus(); answerBox.SelectAll(); };
        }
        else SetBody(new Panel());
        // Buttons on the right in reverse order, so the main (first) one is the rightmost.
        var extra = new List<Button>();
        for (int i = buttons.Length - 1; i >= 1; i--)
        {
            int index = i;
            var button = new Button { Content = buttons[i], Classes = { "outline" }, Height = 34, Padding = new Thickness(14, 0) };
            button.Click += (_, _) => { choice = index; Close(); };
            extra.Add(button);
        }
        SetButtons(buttons[0], extra.ToArray(), right: true);
    }

    protected override void Save() => choice = 0;

    public static async Task<int> Show(Window owner, string title, string text, params string[] buttons)
    {
        var dialog = new AskDialog(owner, title, text, buttons, null);
        await dialog.ShowDialog(owner);
        return dialog.choice;
    }

    /// <summary>A name or path; null when cancelled.</summary>
    public static async Task<string> Input(Window owner, string title, string text, string value, string button, bool secret = false)
    {
        var dialog = new AskDialog(owner, title, text, new[] { button, "Отмена" }, value ?? "");
        if (secret) dialog.answerBox.PasswordChar = '•';
        await dialog.ShowDialog(owner);
        return dialog.choice == 0 && dialog.Answer.Length > 0 ? dialog.Answer : null;
    }
}

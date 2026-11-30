using Avalonia.Controls;

namespace RemoteManager.Ui;

/// <summary>Sign-in asked by an RDP server or gateway (the 1.x RdpLogonDialog): user, domain, password.</summary>
internal sealed class RdpLogonDialog : Dialog
{
    private readonly TextBox user, domain, password = Input().With(box => box.PasswordChar = '•');
    public (string User, string Domain, string Password)? Result { get; private set; }

    private RdpLogonDialog(Window owner, string name, string address, string userName, string domainName) : base(owner, 460)
    {
        user = Input(userName);
        domain = Input(domainName);
        SetHeading("Вход на «" + name + "»", address);
        SetBody(new StackPanel { Spacing = 14, Children = { Row("*,*", Field("Пользователь", user), Field("Домен", domain)), Field("Пароль", password) } });
        SetButtons("Войти");
        Opened += (_, _) => (string.IsNullOrEmpty(userName) ? user : password).Focus();
    }

    protected override void Save() => Result = (user.Text?.Trim() ?? "", domain.Text?.Trim() ?? "", password.Text ?? "");

    public static async Task<(string User, string Domain, string Password)?> Ask(Window owner, string name, string address, string user, string domain)
    {
        var dialog = new RdpLogonDialog(owner, name, address, user, domain);
        await dialog.ShowDialog(owner);
        return dialog.Result;
    }
}

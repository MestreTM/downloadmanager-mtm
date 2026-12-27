using System.Windows;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class LoginPromptWindow : Window
{
    private readonly DownloadItem _item;

    public LoginPromptWindow(DownloadItem item)
    {
        _item = item;
        InitializeComponent();
        var tried = !string.IsNullOrEmpty(item.Username) || App.Manager.Accounts.CredentialFor(new Uri(item.Url).Host) is not null;
        Info.Text = (tried ? T("O usuário ou a senha não foram aceitos.") + " " : "") + F("O site {0} exige login para baixar \"{1}\".", new Uri(item.Url).Host, item.FileName);
        UserBox.Text = item.Username ?? "";
        Loaded += (_, _) => UserBox.Focus();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (UserBox.Text.Trim().Length == 0) { UserBox.Focus(); return; }
        _item.Username = UserBox.Text.Trim();
        _item.Password = PassBox.Password;
        if (SaveBox.IsChecked == true)
        {
            var site = Account.NormalizeSite(_item.Url);
            var account = App.Manager.Accounts.All.FirstOrDefault(a => a.Type == AccountType.Password && a.Site == site) ?? new Account { Site = site };
            account.Username = _item.Username;
            account.Password = PassBox.Password;
            App.Manager.Accounts.Save(account);
        }
        Close();
        App.Current.StartWithWindow(_item);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}

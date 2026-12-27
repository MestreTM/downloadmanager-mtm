using System.Windows;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class AccountWindow : Window
{
    private readonly Account _account;

    public AccountWindow(Account account)
    {
        _account = account;
        InitializeComponent();
        SiteBox.Text = account.Site;
        UserBox.Text = account.Username ?? "";
        PassBox.Password = account.Password ?? "";
        Loaded += (_, _) => SiteBox.Focus();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var site = Account.NormalizeSite(SiteBox.Text);
        if (Uri.CheckHostName(site) == UriHostNameType.Unknown) { Dialogs.Error(T("Informe um site válido, como arquivos.empresa.com.")); SiteBox.Focus(); return; }
        if (UserBox.Text.Trim().Length == 0) { Dialogs.Error(T("Informe o usuário.")); UserBox.Focus(); return; }
        _account.Site = site;
        _account.Username = UserBox.Text.Trim();
        _account.Password = PassBox.Password;
        App.Manager.Accounts.Save(_account);
        Close();
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class AccountsWindow : Window
{
    private sealed record Row(Account Account)
    {
        public string Site => Account.Site;
        public string Kind => Account.Type == AccountType.Password ? T("Usuário e senha") : T("Sessão do site");
        public string User => Account.Username ?? "";
        public string State => !Account.Enabled ? T("Desativada") : Account.Type == AccountType.BrowserSession ? F("Desde {0:d}", Account.UpdatedAt) : T("Ativa");
    }

    private static AccountStore Store => App.Manager.Accounts;
    private Account? Current => (AccountList.SelectedItem as Row)?.Account;

    public AccountsWindow()
    {
        InitializeComponent();
        Reload(null);
    }

    private void Reload(Guid? select)
    {
        var rows = Store.All.OrderBy(a => a.Site).Select(a => new Row(a)).ToList();
        AccountList.ItemsSource = rows;
        AccountList.SelectedItem = rows.Find(r => r.Account.Id == select);
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        EditButton.IsEnabled = ToggleButton.IsEnabled = RemoveButton.IsEnabled = Current is not null;
        EditButton.Content = Current?.Type == AccountType.BrowserSession ? T("Entrar de novo...") : T("Editar...");
        ToggleButton.Content = Current is { Enabled: false } ? T("Ativar") : T("Desativar");
    }

    private void OnSelect(object sender, SelectionChangedEventArgs e) => UpdateButtons();
    private void OnDouble(object sender, MouseButtonEventArgs e) { if (Current is not null) OnEdit(sender, e); }

    private void Open(Account account)
    {
        Window w = account.Type == AccountType.Password ? new AccountWindow(account) : new BrowserLoginWindow(account);
        w.Owner = this;
        w.ShowDialog();
        Reload(account.Id);
    }

    private void OnBrowser(object sender, RoutedEventArgs e) => Open(new Account { Type = AccountType.BrowserSession });
    private void OnPassword(object sender, RoutedEventArgs e) => Open(new Account { Type = AccountType.Password });
    private void OnEdit(object sender, RoutedEventArgs e) => Open(Current!);

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        var a = Current!;
        a.Enabled ^= true;
        Store.Save(a);
        Reload(a.Id);
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        var a = Current!;
        if (!Dialogs.Confirm(F("Excluir a conta de {0}?", a.Site))) return;
        Store.Remove(a);
        try { if (Directory.Exists(a.ProfileDir)) Directory.Delete(a.ProfileDir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write("Perfil da conta: " + ex.Message); }
        Reload(null);
    }
}

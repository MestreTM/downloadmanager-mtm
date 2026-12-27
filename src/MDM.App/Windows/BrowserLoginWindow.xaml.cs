using System.Windows;
using Mdm.Core;
using Microsoft.Web.WebView2.Core;

namespace Mdm.App.Windows;

/// <summary>
/// Navegador embutido, com perfil separado para cada conta. O usuário entra no site normalmente e o MDM guarda
/// os cookies da sessão; a senha digitada nunca passa pelo programa.
/// </summary>
public partial class BrowserLoginWindow : Window
{
    private readonly Account _account;
    private bool _ready;

    public BrowserLoginWindow(Account account)
    {
        _account = account;
        InitializeComponent();
        AddressBox.Text = account.LoginUrl ?? account.Site;
        Loaded += async (_, _) =>
        {
            AddressBox.Focus();
            if (AddressBox.Text.Length > 0) await NavigateAsync();
        };
        Closed += (_, _) => Web.Dispose();
    }

    private async Task<bool> EnsureWebAsync()
    {
        if (_ready) return true;
        try
        {
            Status.Text = T("Abrindo...");
            var env = await CoreWebView2Environment.CreateAsync(null, _account.ProfileDir);
            await Web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            Log.Write("WebView2: " + ex.Message);
            Status.Text = "";
            Dialogs.Error(F("Não foi possível abrir o navegador embutido (WebView2 do Microsoft Edge).\n\n{0}", ex.Message));
            return false;
        }
        Web.CoreWebView2.Settings.AreDevToolsEnabled = false;
        Web.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
        Web.CoreWebView2.SourceChanged += (_, _) => { AddressBox.Text = Web.CoreWebView2.Source; BackButton.IsEnabled = Web.CanGoBack; };
        Web.CoreWebView2.NavigationStarting += (_, _) => Status.Text = T("Carregando...");
        Web.CoreWebView2.NavigationCompleted += (_, e) =>
        {
            Status.Text = e.IsSuccess || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled ? T("Entre na sua conta e depois salve o login") : T("Não foi possível abrir a página");
            SaveButton.IsEnabled = e.IsSuccess;
        };
        return _ready = true;
    }

    private async Task NavigateAsync()
    {
        var text = AddressBox.Text.Trim();
        if (text.Length == 0) return;
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) { Dialogs.Error(T("Informe um endereço válido, como site.com.")); return; }
        if (!await EnsureWebAsync()) return;
        Intro.Visibility = Visibility.Collapsed;
        Web.Visibility = Visibility.Visible;
        Web.CoreWebView2.Navigate(uri.AbsoluteUri);
    }

    private async void OnGo(object sender, RoutedEventArgs e) => await NavigateAsync();
    private void OnBack(object sender, RoutedEventArgs e) { if (_ready && Web.CanGoBack) Web.GoBack(); }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var uri = new Uri(Web.CoreWebView2.Source);
        // Perfil exclusivo desta conta: todos os cookies dele pertencem a este login (inclusive os de subdomínios).
        var cookies = await Web.CoreWebView2.CookieManager.GetCookiesAsync("");
        if (cookies.Count == 0) { Dialogs.Error(T("O site ainda não criou nenhuma sessão. Faça login e tente de novo.")); return; }
        _account.Site = Account.NormalizeSite(uri.AbsoluteUri);
        _account.LoginUrl = uri.GetLeftPart(UriPartial.Path);
        _account.UserAgent = Web.CoreWebView2.Settings.UserAgent;
        _account.Cookies = [.. cookies.Select(c => new CookieRecord
        {
            Name = c.Name, Value = c.Value, Domain = c.Domain, HostOnly = !c.Domain.StartsWith('.'), Path = c.Path, Secure = c.IsSecure,
            Expires = c.IsSession ? null : new DateTimeOffset(c.Expires).ToUnixTimeSeconds(),
        })];
        App.Manager.Accounts.Save(_account);
        Close();
    }
}

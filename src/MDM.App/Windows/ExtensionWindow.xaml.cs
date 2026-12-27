using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Mdm.App.Windows;

public partial class ExtensionWindow : Window
{
    private static readonly (string Name, string Exe, string Page)[] Known =
    [
        ("Microsoft Edge", "msedge.exe", "edge://extensions/"), ("Google Chrome", "chrome.exe", "chrome://extensions/"), ("Brave", "brave.exe", "brave://extensions/"),
        ("Opera", "opera.exe", "opera://extensions/"), ("Vivaldi", "vivaldi.exe", "vivaldi://extensions/"),
    ];

    public ExtensionWindow()
    {
        InitializeComponent();
        PathBox.Text = Path.Combine(AppContext.BaseDirectory, "extension");
        foreach (var (name, exe, page) in Known)
        {
            if (FindBrowser(exe) is not { } path) continue;
            var b = new Button { Content = name, Margin = new Thickness(0, 0, 8, 0) };
            b.Click += (_, _) =>
            {
                Shell.Open(path, page);
                Shell.Copy(page);
                BrowserHint.Text = F("Se a página não abrir sozinha, cole {0} na barra de endereço (já está copiado).", page);
            };
            Browsers.Children.Add(b);
        }
        if (Browsers.Children.Count == 0) BrowserHint.Text = T("Nenhum navegador compatível encontrado. Funciona com Edge, Chrome, Brave, Opera e Vivaldi.");
        App.ExtensionSeen += UpdateState;
        Closed += (_, _) => App.ExtensionSeen -= UpdateState;
        UpdateState();
    }

    private static string? FindBrowser(string exe)
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
            if (key?.GetValue(null) is string p && File.Exists(p = p.Trim('"'))) return p;
        }
        return null;
    }

    private void UpdateState()
    {
        var on = App.ExtensionSeenAt is not null;
        StateBox.SetResourceReference(Border.BackgroundProperty, on ? "GoodBg" : "Strip");
        StateText.SetResourceReference(TextBlock.ForegroundProperty, on ? "Good" : "Muted");
        StateText.Text = on ? T("Extensão conectada. Os downloads do navegador já vêm para o MDM.") : T("Aguardando a extensão se conectar...");
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        Shell.Copy(PathBox.Text);
        CopyButton.Content = T("Copiado");
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

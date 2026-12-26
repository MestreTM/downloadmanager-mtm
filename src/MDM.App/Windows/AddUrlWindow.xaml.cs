using System.Windows;
using System.Windows.Controls;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class AddUrlWindow : Window
{
    /// <summary>Preenchido só quando o usuário confirma.</summary>
    public string? Url { get; private set; }

    public AddUrlWindow()
    {
        InitializeComponent();
        var clip = Shell.ClipboardText()?.Trim();
        if (clip?.Length < 4000 && DownloadManager.IsSupportedUrl(Normalize(clip))) Box.Text = clip;
        OnText(this, null);
        Loaded += (_, _) => { Activate(); Box.Focus(); Box.SelectAll(); };
    }

    private static string Normalize(string text)
    {
        text = text.Trim().Trim('"', '<', '>');
        // "site.com/arquivo.zip" sem http://
        return !text.Contains("://") && text.Contains('.') && !text.Contains(' ') ? "https://" + text : text;
    }

    private void OnText(object sender, TextChangedEventArgs? e) => Ok.IsEnabled = DownloadManager.IsSupportedUrl(Normalize(Box.Text));

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Url = Normalize(Box.Text);
        Close();
    }
}

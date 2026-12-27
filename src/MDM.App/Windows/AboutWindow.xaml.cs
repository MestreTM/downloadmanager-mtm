using System.Windows;

namespace Mdm.App.Windows;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = F("Versão {0}", App.Version);
    }

    private void OnUpdate(object sender, RoutedEventArgs e) { Close(); App.ShowUpdate(); }
}

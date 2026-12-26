using System.Windows;

namespace Mdm.App.Windows;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = "Versão " + App.Version;
    }

    private void OnUpdate(object sender, RoutedEventArgs e) { Close(); App.ShowUpdate(); }
}

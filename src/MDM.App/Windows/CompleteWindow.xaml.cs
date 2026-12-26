using System.Windows;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class CompleteWindow : Window
{
    private readonly DownloadItem _item;

    public CompleteWindow(DownloadItem item)
    {
        _item = item;
        InitializeComponent();
        FileIcon.Source = FileIcons.Get(item.FileName, true);
        NameText.Text = item.FileName;
        InfoText.Text = Format.Size(item.TotalBytes) + (Uri.TryCreate(item.Url, UriKind.Absolute, out var u) ? $"  •  {u.Host}" : "");
        PathBox.Text = item.FullPath;
        Closed += (_, _) =>
        {
            if (DontShow.IsChecked != true) return;
            App.Manager.Settings.ShowCompleteDialog = false;
            App.Manager.SaveSettings();
        };
    }

    private void OnOpen(object sender, RoutedEventArgs e) { Close(); Shell.OpenFile(_item); }
    private void OnOpenWith(object sender, RoutedEventArgs e) { Close(); Shell.OpenWith(_item); }
    private void OnFolder(object sender, RoutedEventArgs e) { Close(); Shell.OpenFolder(_item); }
    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

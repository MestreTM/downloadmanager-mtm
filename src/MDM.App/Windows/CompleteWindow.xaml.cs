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
        InfoText.Text = Format.Size(item.TotalBytes) + (Uri.TryCreate(item.Url, UriKind.Absolute, out var u) ? $"  •  {u.Host}" : "");
        ShowPath();
        FileDrag.Attach(DragHandle, item);
        App.Manager.Changed += OnChanged;
        Closed += (_, _) =>
        {
            App.Manager.Changed -= OnChanged;
            if (DontShow.IsChecked != true) return;
            App.Manager.Settings.ShowCompleteDialog = false;
            App.Manager.SaveSettings();
        };
    }

    private void ShowPath() { NameText.Text = _item.FileName; PathBox.Text = _item.FullPath; }
    private void OnChanged(DownloadItem item) { if (item == _item) Dispatcher.BeginInvoke(ShowPath); }

    private void OnOpen(object sender, RoutedEventArgs e) { Close(); Shell.OpenFile(_item); }
    private void OnOpenWith(object sender, RoutedEventArgs e) { Close(); Shell.OpenWith(_item); }
    private void OnFolder(object sender, RoutedEventArgs e) { Close(); Shell.OpenFolder(_item); }
    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

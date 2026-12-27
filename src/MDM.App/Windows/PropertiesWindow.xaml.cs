using System.Windows;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class PropertiesWindow : Window
{
    private readonly DownloadItem _item;

    public PropertiesWindow(DownloadItem item)
    {
        _item = item;
        InitializeComponent();
        NameText.Text = item.FileName;
        StatusText.Text = Labels.Status(item) + (item.TotalBytes >= 0 ? $"  •  {Format.Size(item.TotalBytes)}" : "");
        FolderText.Text = item.Folder;
        FolderText.ToolTip = item.Folder;
        UrlBox.Text = item.Url;
        RefBox.Text = item.Referrer ?? "";
        DescBox.Text = item.Description ?? "";
        UserBox.Text = item.Username ?? "";
        PassBox.Password = item.Password ?? "";
        ConnBox.ItemsSource = OptionsWindow.ConnectionChoices;
        ConnBox.SelectedItem = OptionsWindow.ConnectionChoices.MinBy(c => Math.Abs(c - (item.Connections > 0 ? item.Connections : App.Manager.Settings.Connections)));
        // Trocar o endereço no meio da transferência não teria efeito; pede para pausar antes.
        UrlBox.IsReadOnly = item.IsActive;
        if (item.IsActive) UrlBox.ToolTip = T("Pause o download para trocar o endereço");
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        if (!DownloadManager.IsSupportedUrl(url)) { Dialogs.Error(T("O endereço não é válido.")); return; }
        if (!_item.IsActive && url != _item.Url)
        {
            _item.Url = url;
            _item.OriginalUrl = null;
            _item.VariantUrl = null;
            _item.AudioUrl = null;
            _item.WantedVariant = null;
            _item.ETag = null;
        }
        _item.Referrer = RefBox.Text.Trim() is { Length: > 0 } r ? r : null;
        _item.Description = DescBox.Text.Trim() is { Length: > 0 } d ? d : null;
        _item.Username = UserBox.Text.Trim() is { Length: > 0 } u ? u : null;
        _item.Password = _item.Username is null ? null : PassBox.Password;
        _item.Connections = (int)ConnBox.SelectedItem;
        App.Manager.MarkDirty();
        App.MainView.RefreshItem(_item);
        Close();
    }
}

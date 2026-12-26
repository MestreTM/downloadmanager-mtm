using System.Windows;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class DeleteWindow : Window
{
    public bool Confirmed { get; private set; }
    public bool DeleteFiles => FilesBox.IsChecked == true;

    public DeleteWindow(List<DownloadItem> items)
    {
        InitializeComponent();
        var done = items.Count(i => i.Status == DownloadStatus.Completed);
        Info.Text = (items.Count == 1 ? $"Excluir \"{items[0].FileName}\" da lista?" : $"Excluir {items.Count} downloads da lista?")
            + (done < items.Count ? "\nO que já foi baixado dos não concluídos será descartado." : "");
        FilesBox.Visibility = done > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (done > 1) FilesBox.Content = $"Apagar também do disco os {done} arquivos concluídos";
    }

    private void OnOk(object sender, RoutedEventArgs e) { Confirmed = true; Close(); }
}

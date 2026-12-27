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
        Info.Text = (items.Count == 1 ? F("Excluir \"{0}\" da lista?", items[0].FileName) : F("Excluir {0} downloads da lista?", items.Count))
            + (done < items.Count ? "\n" + T("O que já foi baixado dos não concluídos será descartado.") : "");
        FilesBox.Visibility = done > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (done > 1) FilesBox.Content = F("Apagar também do disco os {0} arquivos concluídos", done);
    }

    private void OnOk(object sender, RoutedEventArgs e) { Confirmed = true; Close(); }
}

using System.Windows;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class UpdateWindow : Window
{
    private bool _closed;

    public UpdateWindow()
    {
        InitializeComponent();
        UpdateService.Changed += Refresh;
        Closed += (_, _) => { _closed = true; UpdateService.Changed -= Refresh; };
        Refresh();
        // Abrir a janela já é o pedido de procurar; uma versão encontrada antes continua valendo.
        if (UpdateService.Phase is UpdatePhase.Idle or UpdatePhase.Error) _ = UpdateService.CheckAsync();
    }

    private void Refresh()
    {
        var (phase, info) = (UpdateService.Phase, UpdateService.Info);
        var active = App.Manager.ActiveCount;
        (TitleText.Text, DetailText.Text) = phase switch
        {
            UpdatePhase.Checking => ("Procurando atualizações...", ""),
            UpdatePhase.Available when UpdateService.CanInstall => ($"Versão {info!.Version} disponível", $"Você usa a {App.Version}. Download de {Format.Size(info.Size)}."),
            UpdatePhase.Available => ($"Versão {info!.Version} disponível", $"Você usa a {App.Version}. Esta cópia não foi instalada pelo instalador: baixe a nova versão na página do GitHub."),
            UpdatePhase.Downloading => ($"Baixando a versão {info!.Version}...", $"{UpdateService.Percent:0}% de {Format.Size(info.Size)}"),
            UpdatePhase.Ready => ($"Versão {info!.Version} pronta para instalar", "O MDM fecha e abre de novo em alguns segundos." + (active > 0 ? " Os downloads em andamento param e continuam em seguida." : "")),
            UpdatePhase.Installing => ($"Instalando a versão {info!.Version}...", "O MDM vai fechar e abrir de novo."),
            UpdatePhase.Error => ("Não foi possível atualizar", UpdateService.Error!),
            _ => ("Você já tem a versão mais recente", $"Versão {App.Version}"),
        };
        Bar.Visibility = phase == UpdatePhase.Downloading ? Visibility.Visible : Visibility.Collapsed;
        Bar.Value = UpdateService.Percent;
        DetailText.Visibility = DetailText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var notes = phase is UpdatePhase.Checking or UpdatePhase.Idle ? "" : info?.Notes ?? "";
        if (NotesBox.Text != notes) NotesBox.Text = notes;
        NotesBox.Visibility = notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        GoButton.Content = phase switch { UpdatePhase.Error => "Tentar de novo", UpdatePhase.Ready => "Reiniciar e instalar", _ => "Atualizar agora" };
        GoButton.Visibility = phase is UpdatePhase.Ready or UpdatePhase.Error || (phase == UpdatePhase.Available && UpdateService.CanInstall) ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.Content = phase is UpdatePhase.Available or UpdatePhase.Ready ? "Depois" : "Fechar";
    }

    private async void OnGo(object sender, RoutedEventArgs e)
    {
        if (UpdateService.Phase == UpdatePhase.Error) { await UpdateService.CheckAsync(); return; }
        if (UpdateService.Phase == UpdatePhase.Available)
        {
            // "Atualizar agora" vai até o fim, a menos que a janela seja fechada no meio do download.
            await UpdateService.DownloadAsync();
            if (_closed) return;
        }
        if (UpdateService.Phase == UpdatePhase.Ready) await UpdateService.InstallAsync(App.MainView.IsVisible);
    }

    private void OnPage(object sender, RoutedEventArgs e) => Shell.Open(UpdateService.Info?.Page ?? Updater.ProjectPage);
    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

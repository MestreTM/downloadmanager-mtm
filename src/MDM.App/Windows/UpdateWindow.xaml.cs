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
            UpdatePhase.Checking => (T("Procurando atualizações..."), ""),
            UpdatePhase.Available when UpdateService.CanInstall => (F("Versão {0} disponível", info!.Version), F("Você usa a {0}. Download de {1}.", App.Version, Format.Size(info.Size))),
            UpdatePhase.Available => (F("Versão {0} disponível", info!.Version), F("Você usa a {0}. Esta cópia não foi instalada pelo instalador: baixe a nova versão na página do GitHub.", App.Version)),
            UpdatePhase.Downloading => (F("Baixando a versão {0}...", info!.Version), F("{0:0}% de {1}", UpdateService.Percent, Format.Size(info.Size))),
            UpdatePhase.Ready => (F("Versão {0} pronta para instalar", info!.Version), T("O MDM fecha e abre de novo em alguns segundos.") + (active > 0 ? " " + T("Os downloads em andamento param e continuam em seguida.") : "")),
            UpdatePhase.Installing => (F("Instalando a versão {0}...", info!.Version), T("O MDM vai fechar e abrir de novo.")),
            UpdatePhase.Error => (T("Não foi possível atualizar"), UpdateService.Error!),
            _ => (T("Você já tem a versão mais recente"), F("Versão {0}", App.Version)),
        };
        Bar.Visibility = phase == UpdatePhase.Downloading ? Visibility.Visible : Visibility.Collapsed;
        Bar.Value = UpdateService.Percent;
        DetailText.Visibility = DetailText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var notes = phase is UpdatePhase.Checking or UpdatePhase.Idle ? "" : info?.Notes ?? "";
        if (NotesBox.Text != notes) NotesBox.Text = notes;
        NotesBox.Visibility = notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        GoButton.Content = phase switch { UpdatePhase.Error => T("Tentar de novo"), UpdatePhase.Ready => T("Reiniciar e instalar"), _ => T("Atualizar agora") };
        GoButton.Visibility = phase is UpdatePhase.Ready or UpdatePhase.Error || (phase == UpdatePhase.Available && UpdateService.CanInstall) ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.Content = phase is UpdatePhase.Available or UpdatePhase.Ready ? T("Depois") : T("Fechar");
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

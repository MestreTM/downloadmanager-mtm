using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class ProgressWindow : Window
{
    private sealed class PartRow : Observable
    {
        private string _done = "", _info = "";
        public int Number { get; init; }
        public string Done { get => _done; set => Set(ref _done, value); }
        public string Info { get => _info; set => Set(ref _info, value); }
    }

    private readonly DownloadItem _item;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly ObservableCollection<PartRow> _rows = [];
    private readonly bool _ready;

    public bool OpenWhenDone => OpenBox.IsChecked == true;
    public QueueEndAction EndAction => PowerBox.IsChecked != true ? QueueEndAction.None
        : PowerAction.SelectedIndex switch { 0 => QueueEndAction.Shutdown, 1 => QueueEndAction.Sleep, 2 => QueueEndAction.Hibernate, _ => QueueEndAction.ExitApp };

    public ProgressWindow(DownloadItem item)
    {
        _item = item;
        InitializeComponent();
        LimitOn.IsChecked = item.SpeedLimitKB > 0;
        if (item.SpeedLimitKB > 0) LimitBox.Text = item.SpeedLimitKB.ToString();
        Parts.ItemsSource = _rows;
        _ready = true;
        _timer.Tick += (_, _) => Update();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        Update();
    }

    private void Update()
    {
        var i = _item;
        var percent = i.Percent;
        Title = (percent > 0 ? $"{percent:0}% " : "") + i.FileName;
        UrlText.Text = i.Url;
        UrlText.ToolTip = i.Url;
        StatusText.Text = i.Status switch { DownloadStatus.Downloading => T("Recebendo dados..."), DownloadStatus.Finishing when i.MovePercent is { } m => F("Movendo para {0} ({1}%)", i.Folder, m), _ => Labels.Status(i) };
        StatusText.ToolTip = StatusText.Text;
        StatusText.Foreground = Labels.Brush(i.Status);
        SizeText.Text = i.TotalBytes >= 0 ? Format.Size(i.TotalBytes) : i.Kind == DownloadKind.Hls && i.PartsTotal > 0 ? F("{0} partes", i.PartsTotal) : T("Não informado");
        DoneText.Text = Format.Size(i.DownloadedBytes) + (i.Kind == DownloadKind.Hls && i.PartsTotal > 0 ? "  (" + F("{0} de {1} partes, {2:0.0}%", i.PartsDone, i.PartsTotal, percent) + ")" : i.TotalBytes > 0 ? $"  ({percent:0.00}%)" : "");
        SpeedText.Text = i.IsActive ? Format.Speed(i.Speed) : "";
        EtaText.Text = Format.Time(i.Eta);
        ResumeText.Text = i.Status == DownloadStatus.Connecting && i.TotalBytes < 0 ? T("Verificando...") : i.Resumable ? T("Sim") : T("Não");
        PauseButton.Content = i.IsActive ? T("Pausar") : i.Status == DownloadStatus.Error ? T("Tentar de novo") : T("Continuar");
        // Mover um arquivo grande para outro disco demora e pode ser interrompido; as outras finalizações são instantâneas.
        PauseButton.IsEnabled = i.MovePercent is not null || i.Status is not (DownloadStatus.Finishing or DownloadStatus.Completed);
        Bar.Update(i);

        if (Parts.Visibility != Visibility.Visible) return;
        var segments = i.Segments;
        while (_rows.Count > segments.Count) _rows.RemoveAt(_rows.Count - 1);
        while (_rows.Count < segments.Count) _rows.Add(new PartRow { Number = _rows.Count + 1 });
        for (var n = 0; n < segments.Count; n++)
        {
            _rows[n].Done = Format.Size(segments[n].Position - segments[n].Start);
            _rows[n].Info = segments[n].Done ? T("Concluído") : i.IsActive ? segments[n].State is { Length: > 0 } s ? s : T("Aguardando") : T("Parado");
        }
    }

    private void OnPause(object sender, RoutedEventArgs e)
    {
        if (_item.IsActive) _ = App.Manager.StopAsync(_item);
        else App.Manager.Start(_item);
        Update();
    }

    private void OnLimit(object sender, RoutedEventArgs e)
    {
        if (_ready) App.Manager.SetItemLimit(_item, LimitOn.IsChecked == true && int.TryParse(LimitBox.Text, out var kb) ? Math.Clamp(kb, 1, 10_000_000) : 0);
    }

    private void OnDetails(object sender, RoutedEventArgs e)
    {
        var show = Parts.Visibility != Visibility.Visible;
        Parts.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DetailsButton.Content = show ? T("Ocultar detalhes") : T("Mostrar detalhes");
        Update();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class SchedulerWindow : Window
{
    private readonly List<(DayOfWeek Day, CheckBox Box)> _days = [];
    private DownloadQueue? _queue;
    private bool _reloading;

    private static DownloadManager M => App.Manager;

    public SchedulerWindow()
    {
        InitializeComponent();
        ConcurrentBox.ItemsSource = Enumerable.Range(1, 10).ToList();
        foreach (var (day, name) in new[] { (DayOfWeek.Monday, "Seg"), (DayOfWeek.Tuesday, "Ter"), (DayOfWeek.Wednesday, "Qua"), (DayOfWeek.Thursday, "Qui"), (DayOfWeek.Friday, "Sex"), (DayOfWeek.Saturday, "Sáb"), (DayOfWeek.Sunday, "Dom") })
        {
            var box = new CheckBox { Content = name, Margin = new Thickness(0, 4, 14, 4) };
            _days.Add((day, box));
            DaysPanel.Children.Add(box);
        }
        Reload(null);
    }

    private void Reload(Guid? select)
    {
        _reloading = true;
        QueueList.ItemsSource = M.Queues;
        QueueList.SelectedItem = M.Queue(select ?? DownloadQueue.MainId);
        _reloading = false;
        ShowQueue(M.Queue(select ?? DownloadQueue.MainId)!);
    }

    private void OnQueue(object sender, SelectionChangedEventArgs e)
    {
        if (_reloading || QueueList.SelectedItem is not DownloadQueue next || next == _queue) return;
        // Guarda o que foi editado antes de trocar de fila; se houver erro, volta para ela.
        if (!Store()) { _reloading = true; QueueList.SelectedItem = _queue; _reloading = false; return; }
        ShowQueue(next);
    }

    private void ShowQueue(DownloadQueue q)
    {
        _queue = q;
        NameBox.Text = q.Name;
        NameBox.IsEnabled = DeleteQueue.IsEnabled = q.Id != DownloadQueue.MainId;
        ConcurrentBox.SelectedItem = Math.Clamp(q.MaxConcurrent, 1, 10);
        ScheduleBox.IsChecked = q.ScheduleEnabled;
        StartBox.Text = q.StartAt.ToString(@"hh\:mm");
        StopBox.IsChecked = q.StopEnabled;
        StopTime.Text = q.StopAt.ToString(@"hh\:mm");
        foreach (var (day, box) in _days) box.IsChecked = q.Days.Contains(day);
        EndBox.SelectedIndex = (int)q.EndAction;
        RunButton.Content = q.Running ? "Parar fila" : "Iniciar fila agora";
        ShowFiles(null);
    }

    private void ShowFiles(DownloadItem? select)
    {
        var files = M.Items.Where(i => i.QueueId == _queue!.Id && i.Status != DownloadStatus.Completed).ToList();
        FileList.ItemsSource = files;
        FileList.SelectedItem = select;
        NoFiles.Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool TryTime(string text, out TimeSpan time) =>
        TimeSpan.TryParseExact(text.Trim(), [@"h\:mm", @"hh\:mm"], CultureInfo.InvariantCulture, out time) && time < TimeSpan.FromDays(1);

    private bool Store()
    {
        if (_queue is not { } q) return true;
        if (!TryTime(StartBox.Text, out var start) || !TryTime(StopTime.Text, out var stop)) { Dialogs.Error("Informe os horários no formato 23:00."); return false; }
        if (ScheduleBox.IsChecked == true && _days.All(d => d.Box.IsChecked != true)) { Dialogs.Error("Marque pelo menos um dia da semana."); return false; }
        if (ScheduleBox.IsChecked == true && StopBox.IsChecked == true && start == stop) { Dialogs.Error("O horário de parar deve ser diferente do de começar."); return false; }
        q.Name = NameBox.Text.Trim() is { Length: > 0 } n ? n : q.Name;
        q.MaxConcurrent = (int)ConcurrentBox.SelectedItem;
        q.ScheduleEnabled = ScheduleBox.IsChecked == true;
        q.StartAt = start;
        q.StopEnabled = StopBox.IsChecked == true;
        q.StopAt = stop;
        q.Days = [.. _days.Where(d => d.Box.IsChecked == true).Select(d => d.Day)];
        q.EndAction = (QueueEndAction)EndBox.SelectedIndex;
        return true;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!Store()) return;
        M.UpdateQueues();
        Close();
    }

    private void OnRun(object sender, RoutedEventArgs e)
    {
        if (!Store()) return;
        if (_queue!.Running) M.StopQueue(_queue);
        else M.StartQueue(_queue);
        M.UpdateQueues();
        ShowQueue(_queue);
    }

    private void OnNew(object sender, RoutedEventArgs e)
    {
        if (!Store() || Dialogs.Prompt(this, "Nova fila", "Nome da fila:", "Nova fila") is not { } name) return;
        if (M.Queues.Any(q => q.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase))) { Dialogs.Error("Já existe uma fila com esse nome."); return; }
        Reload(M.AddQueue(name).Id);
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (!Dialogs.Confirm($"Excluir a fila \"{_queue!.Name}\"?\nOs arquivos dela continuam na lista de downloads.")) return;
        M.RemoveQueue(_queue);
        _queue = null;
        Reload(null);
    }

    private void Move(int delta)
    {
        if (FileList.SelectedItem is not DownloadItem i) return;
        M.MoveInQueue(i, delta);
        ShowFiles(i);
    }

    private void OnUp(object sender, RoutedEventArgs e) => Move(-1);
    private void OnDown(object sender, RoutedEventArgs e) => Move(1);

    private void OnTake(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not DownloadItem i) return;
        M.SetQueue(i, null);
        ShowFiles(null);
    }
}

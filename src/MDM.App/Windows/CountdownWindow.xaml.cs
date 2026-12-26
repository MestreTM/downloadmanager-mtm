using System.Windows;
using System.Windows.Threading;
using Mdm.Core;

namespace Mdm.App.Windows;

/// <summary>Contagem antes de desligar, suspender ou sair; sempre pode ser cancelada.</summary>
public partial class CountdownWindow : Window
{
    private readonly QueueEndAction _action;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _left = 60;

    public CountdownWindow(QueueEndAction action)
    {
        _action = action;
        InitializeComponent();
        NowButton.Content = action switch { QueueEndAction.Shutdown => "Desligar agora", QueueEndAction.Sleep => "Suspender agora", QueueEndAction.Hibernate => "Hibernar agora", _ => "Sair agora" };
        _timer.Tick += (_, _) => { if (--_left <= 0) Run(); else UpdateText(); };
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        UpdateText();
    }

    private void UpdateText() => Info.Text = _action switch
    {
        QueueEndAction.Shutdown => "O computador será desligado", QueueEndAction.Sleep => "O computador será suspenso", QueueEndAction.Hibernate => "O computador vai hibernar", _ => "O MDM será fechado",
    } + $" em {_left} segundos.";

    private async void Run()
    {
        _timer.Stop();
        Close();
        if (_action is QueueEndAction.ExitApp) { App.Current.ExitAsync(); return; }
        await App.Manager.StopAllAsync();
        App.Manager.SaveState();
        Shell.Power(_action);
    }

    private void OnNow(object sender, RoutedEventArgs e) => Run();
    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}

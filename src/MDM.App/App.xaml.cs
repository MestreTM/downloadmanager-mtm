using System.Media;
using System.Windows;
using System.Windows.Threading;
using Mdm.App.Windows;
using Mdm.Core;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace Mdm.App;

public partial class App : Application
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private Mutex? _mutex;
    private WinForms.NotifyIcon? _tray;
    private readonly CancellationTokenSource _ipcStop = new();
    private readonly Dictionary<Guid, ProgressWindow> _progress = [];
    private bool _exiting;
    private string? _restart;
    public bool Exiting => _exiting;

    public static DownloadManager Manager { get; private set; } = null!;
    public static MainWindow MainView { get; private set; } = null!;
    public static new App Current => (App)Application.Current;
    public static string Version { get; } = typeof(App).Assembly.GetName().Version!.ToString(3);
    /// <summary>Execução de teste com pasta de dados própria: não mexe no Registro.</summary>
    public static bool Sandbox { get; } = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MDM_DATA_DIR"));

    public static DateTime? ExtensionSeenAt { get; private set; }
    public static event Action? ExtensionSeen;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        if (args.Contains("--register")) { BrowserIntegration.Register(AppContext.BaseDirectory); Shutdown(); return; }
        if (args.Contains("--unregister"))
        {
            BrowserIntegration.Unregister();
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true)) run?.DeleteValue("MDM", false);
            Shutdown();
            return;
        }

        _mutex = new Mutex(true, "MDM." + Ipc.InstanceKey, out var first);
        var url = args.FirstOrDefault(DownloadManager.IsSupportedUrl);
        if (args.Contains("--quit"))
        {
            if (!first)
            {
                await Ipc.SendAsync(new IpcRequest { Type = "quit" }, 2000);
                try { _mutex.WaitOne(15_000); } catch (AbandonedMutexException) { }
            }
            Shutdown();
            return;
        }
        if (!first)
        {
            await Ipc.SendAsync(url is null ? new IpcRequest { Type = "show" } : new IpcRequest { Type = "download", Download = new BrowserDownload { Url = url } }, 5000);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Write("Erro na interface: " + ex.Exception);
            ex.Handled = true;
            var text = F("Ocorreu um erro inesperado, mas o programa continua funcionando.\n\n{0}", ex.Exception.Message);
            // Uma falha ao mostrar o aviso encerraria o programa.
            try { Dialogs.Error(text); }
            catch (Exception second) { Log.Write("Aviso: " + second); MessageBox.Show(text, "Mestre Download Manager", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Write("Tarefa: " + ex.Exception); ex.SetObserved(); };

        // Antes do gerenciador: na primeira execução ele cria as pastas das categorias já no idioma certo.
        Lang.Use(JsonStore.Load<Settings>(AppPaths.Settings).Language);
        Manager = new DownloadManager();
        if (!File.Exists(AppPaths.Settings)) Manager.SaveSettings();
        ApplySettings();
        ThemeService.Start(Manager.Settings);
        MainView = new MainWindow();
        CreateTray();
        Manager.Finished += i => Dispatcher.BeginInvoke(() => OnFinished(i));
        Manager.QueueFinished += q => Dispatcher.BeginInvoke(() => OnQueueFinished(q));
        _ = Task.Run(() => Ipc.ServeAsync(OnIpc, _ipcStop.Token));

        if (!args.Contains("--background"))
        {
            MainView.Show();
            if (!Manager.Settings.ExtensionWizardShown && url is null)
            {
                Manager.Settings.ExtensionWizardShown = true;
                Manager.SaveSettings();
                _ = Dispatcher.BeginInvoke(() => new ExtensionWindow { Owner = MainView }.Show(), DispatcherPriority.ApplicationIdle);
            }
        }
        if (url is not null) AddFromUrl(new BrowserDownload { Url = url });
        UpdateService.Start(args.Contains("--updated"));
    }

    /// <summary>Aplica as opções que vivem fora do programa: início com o Windows, ponte e extensão.</summary>
    public static void ApplySettings()
    {
        try
        {
            JsonStore.Save(AppPaths.ExtensionConfig, ExtensionConfig.From(Manager.Settings));
            if (Sandbox) return;
            BrowserIntegration.Register(AppContext.BaseDirectory);
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (Manager.Settings.StartWithWindows) run.SetValue("MDM", $"\"{Environment.ProcessPath}\" --background");
            else run.DeleteValue("MDM", false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write("Configuração do sistema: " + ex.Message); }
    }

    // ---------- Pedidos de fora (navegador, segunda instância) ----------

    private IpcReply OnIpc(IpcRequest r)
    {
        var reply = new IpcReply { Ok = true, Running = true, Version = Version, Config = ExtensionConfig.From(Manager.Settings) };
        switch (r.Type)
        {
            case "ping":
                Dispatcher.BeginInvoke(() => { ExtensionSeenAt = DateTime.Now; ExtensionSeen?.Invoke(); });
                break;
            case "show": Dispatcher.BeginInvoke(ShowMain); break;
            case "quit": Dispatcher.BeginInvoke(ExitAsync); break;
            // A extensão pode estar com a configuração antiga: recusar aqui devolve o download ao navegador.
            case "download" when r.Download is { Auto: true } && !Manager.Settings.BrowserCapture: reply.Ok = false; break;
            case "download" when r.Download is { } d && DownloadManager.IsSupportedUrl(d.Url):
                Dispatcher.BeginInvoke(() => AddFromUrl(d));
                break;
            case "batch" when r.Items is { Count: > 0 } items:
                var valid = items.Where(i => DownloadManager.IsSupportedUrl(i.Url)).Take(5000).ToList();
                Dispatcher.BeginInvoke(() => Shell.ShowInFront(new BatchWindow(valid)));
                break;
            default: reply.Ok = false; reply.Error = T("Pedido não reconhecido"); break;
        }
        return reply;
    }

    public static DownloadItem NewItem(BrowserDownload d)
    {
        var name = string.IsNullOrWhiteSpace(d.FileName) ? FileNames.FromUrl(new Uri(d.Url)) : FileNames.Sanitize(d.FileName);
        var category = Manager.Settings.CategoryFor(name);
        return new DownloadItem
        {
            Url = d.Url.Trim(),
            Kind = DownloadManager.KindOf(d.Url),
            OriginalUrl = DownloadManager.IsSupportedUrl(d.OriginalUrl) && d.OriginalUrl != d.Url ? d.OriginalUrl : null,
            Referrer = d.Referrer,
            UserAgent = d.UserAgent,
            Cookies = d.Cookies,
            WantedVariant = d.VariantUrl,
            FileName = name,
            AutoName = string.IsNullOrWhiteSpace(d.FileName),
            Category = category.Name,
            Folder = category.Folder,
            Connections = Manager.Settings.Connections,
        };
    }

    public void AddFromUrl(BrowserDownload d)
    {
        var item = NewItem(d);
        var existing = Manager.Items.FirstOrDefault(i => i.Url == item.Url && i.Status != DownloadStatus.Completed && (d.VariantUrl is null || d.VariantUrl == (i.VariantUrl ?? i.WantedVariant)));
        if (existing is not null && Dialogs.Confirm(F("Este link já está na lista:\n{0}\n\nContinuar o download existente? (Não = baixar outra cópia)", existing.FileName)))
        {
            StartWithWindow(existing);
            return;
        }
        if (Manager.Settings.ShowInfoDialog) Shell.ShowInFront(new FileInfoWindow(item, d.Size));
        else
        {
            Manager.Add(item, true);
            ShowProgress(item);
        }
    }

    // ---------- Janelas de cada download ----------

    public void StartWithWindow(DownloadItem item)
    {
        Manager.Start(item);
        ShowProgress(item);
    }

    public void ShowProgress(DownloadItem item, bool force = false)
    {
        if (!force && !Manager.Settings.ShowProgressDialog) return;
        // Um arquivo pequeno pode terminar antes de a janela abrir.
        if (item.Status == DownloadStatus.Completed) return;
        if (!_progress.TryGetValue(item.Id, out var w))
        {
            w = new ProgressWindow(item);
            _progress[item.Id] = w;
            w.Closed += (_, _) => _progress.Remove(item.Id);
        }
        Shell.ShowInFront(w);
    }

    private void OnFinished(DownloadItem item)
    {
        if (_exiting) return;
        var inQueue = Manager.Queue(item.QueueId)?.Running == true;
        _progress.TryGetValue(item.Id, out var window);

        if (item.Status == DownloadStatus.Completed)
        {
            var end = window?.EndAction ?? QueueEndAction.None;
            var open = window?.OpenWhenDone == true;
            window?.Close();
            if (Manager.Settings.PlaySounds && !inQueue) SystemSounds.Asterisk.Play();
            if (open) Shell.OpenFile(item);
            if (end != QueueEndAction.None) RunEndAction(end);
            else if (!inQueue && !open && Manager.Settings.ShowCompleteDialog) Shell.ShowInFront(new CompleteWindow(item));
            else if (!MainView.IsVisible) Balloon(T("Download concluído"), item.FileName);
        }
        else if (item is { Status: DownloadStatus.Error, AuthRequired: true } && !inQueue) Shell.ShowInFront(new LoginPromptWindow(item));
        else if (window is null && !MainView.IsVisible) Balloon(T("O download falhou"), $"{item.FileName}\n{item.Error}");
    }

    private void OnQueueFinished(DownloadQueue queue)
    {
        if (_exiting) return;
        if (Manager.Settings.PlaySounds) SystemSounds.Asterisk.Play();
        Balloon(T("Fila concluída"), F("A fila \"{0}\" terminou.", queue.Display));
        RunEndAction(queue.EndAction);
    }

    private static void RunEndAction(QueueEndAction action)
    {
        if (action != QueueEndAction.None) Shell.ShowInFront(new CountdownWindow(action));
    }

    // ---------- Bandeja e encerramento ----------

    private void CreateTray()
    {
        using var stream = GetResourceStream(new Uri("pack://application:,,,/Assets/mdm.ico")).Stream;
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(T("Abrir o MDM"), null, (_, _) => ShowMain()).Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold);
        menu.Items.Add(T("Adicionar URL..."), null, (_, _) => MainView.AddUrl());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        var limit = new WinForms.ToolStripMenuItem(T("Limitar velocidade"), null, (_, _) => MainView.ToggleLimit());
        var clip = new WinForms.ToolStripMenuItem(T("Monitorar links copiados"), null, (_, _) => { Manager.Settings.MonitorClipboard ^= true; Manager.SaveSettings(); });
        menu.Items.Add(limit);
        menu.Items.Add(clip);
        menu.Items.Add(T("Parar todos os downloads"), null, (_, _) => _ = Manager.StopAllAsync());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(T("Procurar atualizações..."), null, (_, _) => ShowUpdate());
        menu.Items.Add(T("Sair"), null, (_, _) => ExitAsync());
        menu.Opening += (_, _) => { ThemeService.PaintTray(menu); limit.Checked = Manager.Settings.SpeedLimitEnabled; clip.Checked = Manager.Settings.MonitorClipboard; };
        _tray = new WinForms.NotifyIcon { Icon = new System.Drawing.Icon(stream, WinForms.SystemInformation.SmallIconSize), Text = "Mestre Download Manager", ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) ShowMain(); };
        _tray.BalloonTipClicked += (_, _) => ShowMain();
    }

    public void SetTrayText(string text)
    {
        if (_tray is not null && _tray.Text != text) _tray.Text = text;
    }

    public void Balloon(string title, string text) => _tray?.ShowBalloonTip(4000, title, text, WinForms.ToolTipIcon.None);

    /// <summary>Uma janela só, venha o pedido do menu, da bandeja ou das opções.</summary>
    public static void ShowUpdate()
    {
        var open = Current.Windows.OfType<UpdateWindow>().FirstOrDefault();
        if (open is null)
        {
            open = new UpdateWindow();
            if (MainView.IsVisible) { open.Owner = MainView; open.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        }
        Shell.ShowInFront(open);
    }

    public static void ShowMain()
    {
        MainView.Show();
        if (MainView.WindowState == WindowState.Minimized) MainView.WindowState = WindowState.Normal;
        MainView.Activate();
    }

    /// <summary>Fecha e abre de novo, continuando os downloads que estavam andando.</summary>
    public void Restart()
    {
        UpdateService.RememberActive();
        _restart = MainView.IsVisible ? "" : "--background";
        ExitAsync();
    }

    public async void ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        MainView.SaveLayout();
        foreach (Window w in Windows) w.Hide();
        _tray?.Dispose();
        _tray = null;
        _ipcStop.Cancel();
        await Manager.ShutdownAsync();
        if (_restart is not null)
        {
            // Sem o mutex, a nova instância não se confunde com uma segunda cópia.
            _mutex?.Dispose();
            try { System.Diagnostics.Process.Start(Environment.ProcessPath!, _restart)?.Dispose(); }
            catch (System.ComponentModel.Win32Exception ex) { Log.Write("Reabrir: " + ex.Message); }
        }
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // O Windows dá poucos segundos: grava o progresso de forma síncrona.
        _exiting = true;
        MainView?.SaveLayout();
        if (Manager is not null) Task.Run(Manager.ShutdownAsync).Wait(TimeSpan.FromSeconds(4));
        base.OnSessionEnding(e);
    }
}

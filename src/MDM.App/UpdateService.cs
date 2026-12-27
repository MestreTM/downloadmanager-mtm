using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Mdm.Core;

namespace Mdm.App;

public enum UpdatePhase { Idle, Checking, Available, Downloading, Ready, Installing, Error }

/// <summary>Cuida das atualizações: quando procurar, baixar e instalar sem atrapalhar os downloads. Tudo na thread da interface.</summary>
public static class UpdateService
{
    // Só a execução de teste, com pasta própria, pode apontar para outro servidor.
    private static readonly Updater Source = new(App.Sandbox && Environment.GetEnvironmentVariable("MDM_UPDATE_API") is { Length: > 0 } api ? api : null);
    private static readonly Version Current = Version.Parse(App.Version);
    private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromSeconds(20) };
    private static DateTime _nextCheck;
    private static string? _file;

    public static UpdatePhase Phase { get; private set; }
    public static UpdateInfo? Info { get; private set; }
    public static double Percent { get; private set; }
    public static string? Error { get; private set; }
    public static event Action? Changed;

    private static Settings S => App.Manager.Settings;
    private static bool Busy => Phase is UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.Installing;

    /// <summary>Uma cópia solta do programa (compilada ou extraída) não tem o que o instalador atualizar.</summary>
    public static bool CanInstall { get; } = File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    public static void Start(bool afterUpdate)
    {
        Source.Clean(Current);
        ResumeDownloads();
        if (afterUpdate) ReportResult();
        Timer.Tick += async (_, _) => await TickAsync();
        Timer.Start();
    }

    private static void Set(UpdatePhase phase, string? error = null)
    {
        Phase = phase;
        Error = error;
        Changed?.Invoke();
    }

    private static async Task TickAsync()
    {
        // Uma execução de teste só age sozinha contra um servidor de teste.
        if (S.Updates == UpdateMode.Off || Busy || (App.Sandbox && !Source.IsTest)) return;
        if (DateTime.UtcNow >= _nextCheck)
        {
            await CheckAsync();
            if (Phase == UpdatePhase.Available && S.Updates == UpdateMode.Notify) Announce();
        }
        if (S.Updates != UpdateMode.Auto || !CanInstall) return;
        if (Phase == UpdatePhase.Available) await DownloadAsync();
        // Uma versão que já falhou ao instalar não é tentada de novo sozinha: fica o botão na janela.
        if (Phase == UpdatePhase.Ready && S.UpdateTried != Info!.Version.ToString() && Idle) await InstallAsync(false);
    }

    /// <summary>Nada baixando e nenhuma janela aberta: reiniciar passa despercebido.</summary>
    private static bool Idle => App.Manager.ActiveCount == 0 && !App.Manager.Queues.Any(q => q.Running) && !Application.Current.Windows.Cast<Window>().Any(w => w.IsVisible);

    private static void Announce()
    {
        var version = Info!.Version.ToString();
        if (S.UpdateAnnounced == version) return;
        S.UpdateAnnounced = version;
        App.Manager.SaveSettings();
        App.Current.Balloon(T("Atualização disponível"), F("A versão {0} do MDM já pode ser instalada. Veja em Ajuda > Procurar atualizações.", version));
    }

    public static async Task CheckAsync()
    {
        if (Busy) return;
        var (oldInfo, oldFile) = (Info, _file);
        Set(UpdatePhase.Checking);
        try
        {
            Info = await Source.CheckAsync(S, Current);
            _nextCheck = DateTime.UtcNow.AddHours(12);
            _file = oldInfo is not null && oldInfo == Info ? oldFile : null;
            Set(Info is null ? UpdatePhase.Idle : _file is null ? UpdatePhase.Available : UpdatePhase.Ready);
        }
        catch (UpdateException ex) { Fail(ex); }
    }

    public static async Task DownloadAsync()
    {
        if (Busy || Info is null) return;
        Percent = 0;
        Set(UpdatePhase.Downloading);
        try
        {
            _file = await Source.DownloadAsync(Info, S, new Progress<double>(p =>
            {
                if (Phase != UpdatePhase.Downloading || p - Percent < 0.5) return;
                Percent = p;
                Changed?.Invoke();
            }));
            Set(UpdatePhase.Ready);
        }
        catch (UpdateException ex) { Fail(ex); }
    }

    private static void Fail(UpdateException ex)
    {
        Log.Write($"Atualização: {ex.Message} {ex.InnerException?.Message}");
        _nextCheck = DateTime.UtcNow.AddHours(1);
        Set(UpdatePhase.Error, ex.Message);
    }

    /// <summary>O instalador fecha o programa, troca os arquivos e abre de novo (com a janela, se ela estava aberta).</summary>
    public static async Task InstallAsync(bool show)
    {
        if (Busy || Info is null || _file is null || !CanInstall) return;
        Set(UpdatePhase.Installing);
        await using var file = await Updater.OpenVerifiedAsync(_file, Info);
        if (file is null)
        {
            _file = null;
            Fail(new UpdateException(T("O instalador baixado foi alterado ou apagado. Tente de novo.")));
            return;
        }
        S.UpdateTried = Info.Version.ToString();
        RememberActive();
        try
        {
            var start = new ProcessStartInfo(_file) { UseShellExecute = false };
            foreach (var a in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/UPDATE=" + (show ? "show" : "background"), "/LOG=" + Path.Combine(AppPaths.DataDir, "atualizacao.log") }) start.ArgumentList.Add(a);
            using var process = Process.Start(start)!;
            Log.Write($"Atualização: instalando a versão {Info.Version}");
            await process.WaitForExitAsync();
            // Só chega aqui se o instalador desistiu antes de fechar o programa.
            Fail(new UpdateException(F("O instalador não concluiu (código {0}).", process.ExitCode)));
        }
        catch (System.ComponentModel.Win32Exception ex) { Fail(new UpdateException(T("O Windows não permitiu abrir o instalador."), ex)); }
        S.ResumeAfterUpdate = null;
        App.Manager.SaveSettings();
    }

    public static void RememberActive()
    {
        S.ResumeAfterUpdate = [.. App.Manager.Items.Where(i => i.IsActive).Select(i => i.Id), .. App.Manager.Queues.Where(q => q.Running).Select(q => q.Id)];
        App.Manager.SaveSettings();
    }

    private static void ResumeDownloads()
    {
        if (S.ResumeAfterUpdate is not { } ids) return;
        S.ResumeAfterUpdate = null;
        App.Manager.SaveSettings();
        foreach (var item in App.Manager.Items.Where(i => ids.Contains(i.Id) && i.Status != DownloadStatus.Completed)) App.Manager.Start(item);
        foreach (var queue in App.Manager.Queues.Where(q => ids.Contains(q.Id))) App.Manager.StartQueue(queue);
    }

    private static void ReportResult()
    {
        if (Updater.ParseVersion(S.UpdateTried) > Updater.ParseVersion(App.Version))
        {
            Log.Write($"Atualização: a versão {S.UpdateTried} não foi instalada; veja atualizacao.log");
            App.Current.Balloon(T("A atualização não foi concluída"), F("O MDM continua na versão {0}. Tente de novo em Ajuda > Procurar atualizações.", App.Version));
            return;
        }
        Log.Write("Atualização: concluída, versão " + App.Version);
        App.Current.Balloon(T("MDM atualizado"), F("Agora você usa a versão {0}. A extensão se atualiza quando o navegador for reiniciado.", App.Version));
    }
}

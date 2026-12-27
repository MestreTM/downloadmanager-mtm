using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Mdm.App.Windows;
using Mdm.Core;

namespace Mdm.App;

public sealed class Cmd(Action run, Func<bool>? can = null) : ICommand
{
    public event EventHandler? CanExecuteChanged { add => CommandManager.RequerySuggested += value; remove => CommandManager.RequerySuggested -= value; }
    public bool CanExecute(object? parameter) => can?.Invoke() ?? true;
    public void Execute(object? parameter) => run();
}

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>Linha da lista principal. Refresh() lê o estado do motor na thread da interface.</summary>
public sealed class DownloadRow : Observable
{
    private string _name = "", _size = "", _status = "", _eta = "", _speed = "", _date = "", _description = "", _queue = "";
    private double _percent;
    private bool _active;
    private Brush _statusBrush = Brushes.Black;
    private ImageSource? _icon;

    public DownloadRow(DownloadItem item) { Item = item; Refresh(); }

    public DownloadItem Item { get; }
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Size { get => _size; private set => Set(ref _size, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Eta { get => _eta; private set => Set(ref _eta, value); }
    public string Speed { get => _speed; private set => Set(ref _speed, value); }
    public string Date { get => _date; private set => Set(ref _date, value); }
    public string Description { get => _description; private set => Set(ref _description, value); }
    public string Queue { get => _queue; private set => Set(ref _queue, value); }
    public double Percent { get => _percent; private set => Set(ref _percent, value); }
    public bool Active { get => _active; private set => Set(ref _active, value); }
    public Brush StatusBrush { get => _statusBrush; private set => Set(ref _statusBrush, value); }
    public ImageSource? Icon { get => _icon; private set => Set(ref _icon, value); }

    public void Refresh()
    {
        var i = Item;
        if (Name != i.FileName) { Icon = FileIcons.Get(i.FileName); Name = i.FileName; }
        Size = i.TotalBytes >= 0 ? Format.Size(i.TotalBytes) : i.DownloadedBytes > 0 ? Format.Size(i.DownloadedBytes) + "+" : "";
        Percent = i.Percent;
        Active = i.IsActive;
        Eta = Format.Time(i.Eta);
        Speed = Format.Speed(i.Speed);
        Date = MainWindow.LastActivity(i).ToString("g");
        Description = i.Description ?? "";
        Queue = App.Manager.Queue(i.QueueId)?.Display ?? "";
        Status = Labels.Status(i);
        StatusBrush = Labels.Brush(i.Status);
    }
}

public static class Labels
{
    public static string Status(DownloadItem i) => i.Status switch
    {
        DownloadStatus.Completed => T("Concluído"),
        DownloadStatus.Connecting => T("Conectando..."),
        DownloadStatus.Finishing => i.MovePercent is { } m ? F("Movendo {0}%", m) : T("Finalizando..."),
        DownloadStatus.Downloading => i.Percent > 0 ? $"{i.Percent:0.0}%" : T("Baixando"),
        DownloadStatus.Queued => i.Percent > 0 ? F("Na fila ({0:0.0}%)", i.Percent) : T("Na fila"),
        DownloadStatus.Error => i.Error ?? T("Erro"),
        _ => i.Percent > 0 ? F("Parado ({0:0.0}%)", i.Percent) : T("Parado"),
    };

    public static Brush Brush(DownloadStatus s) => (Brush)Application.Current.FindResource(s switch
    {
        DownloadStatus.Completed => "Good", DownloadStatus.Error => "Bad", DownloadStatus.Paused or DownloadStatus.Queued => "Muted", _ => "Text",
    });
}

/// <summary>Ícone do Windows para cada tipo de arquivo, pela extensão.</summary>
public static partial class FileIcons
{
    private static readonly ConcurrentDictionary<(string, bool), ImageSource?> Cache = new();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string path, uint attributes, ref ShFileInfo info, int size, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyIcon(nint icon);

    public static ImageSource? Get(string fileName, bool large = false) => Cache.GetOrAdd((Path.GetExtension(fileName).ToLowerInvariant(), large), k =>
    {
        var info = new ShFileInfo();
        const uint iconFlag = 0x100, useAttributes = 0x10, small = 0x1;
        if (SHGetFileInfo("x" + k.Item1, 0x80, ref info, Marshal.SizeOf<ShFileInfo>(), iconFlag | useAttributes | (k.Item2 ? 0 : small)) == 0 || info.Icon == 0) return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally { DestroyIcon(info.Icon); }
    });
}

/// <summary>Barra que mostra onde cada conexão está dentro do arquivo.</summary>
public sealed class SegmentBar : FrameworkElement
{
    private static DependencyProperty Color(string name) => DependencyProperty.Register(name, typeof(Brush), typeof(SegmentBar), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty BackProperty = Color("Back"), FillProperty = Color("Fill"), HeadProperty = Color("Head");
    private DownloadItem? _item;

    public SegmentBar()
    {
        SetResourceReference(BackProperty, "Track");
        SetResourceReference(FillProperty, "Bar");
        SetResourceReference(HeadProperty, "BarHead");
    }

    private Brush Back => (Brush)GetValue(BackProperty);
    private Brush Fill => (Brush)GetValue(FillProperty);
    private Brush Head => (Brush)GetValue(HeadProperty);
    public void Update(DownloadItem item) { _item = item; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
        if (_item is not { } item) return;
        if (item.Kind == DownloadKind.Hls || item.TotalBytes <= 0 || item.Status == DownloadStatus.Completed) { dc.DrawRectangle(Fill, null, new Rect(0, 0, w * item.Percent / 100, h)); return; }
        foreach (var s in item.Segments)
        {
            double x = w * s.Start / item.TotalBytes, p = w * s.Position / item.TotalBytes;
            if (p > x) dc.DrawRectangle(Fill, null, new Rect(x, 0, p - x, h));
            if (!s.Done) dc.DrawRectangle(Head, null, new Rect(Math.Min(p, w - 2), 0, 2, h));
        }
    }
}

public static partial class Shell
{
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool AddClipboardFormatListener(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool RemoveClipboardFormatListener(nint hwnd);
    [LibraryImport("powrprof.dll")] [return: MarshalAs(UnmanagedType.U1)] private static partial bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWake);

    public static void Open(string target, string? args = null)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, Arguments = args ?? "" })?.Dispose(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { } // o usuário cancelou o aviso do Windows
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException) { Dialogs.Error(F("Não foi possível abrir: {0}", ex.Message)); }
    }

    public static bool OpenFile(DownloadItem item)
    {
        if (!File.Exists(item.FullPath)) { Dialogs.Error(F("O arquivo não está mais na pasta:\n{0}", item.FullPath)); return false; }
        Open(item.FullPath);
        return true;
    }

    public static void OpenWith(DownloadItem item)
    {
        if (File.Exists(item.FullPath)) Open("rundll32.exe", "shell32.dll,OpenAs_RunDLL " + item.FullPath);
    }

    public static void OpenFolder(DownloadItem item)
    {
        if (File.Exists(item.FullPath)) Open("explorer.exe", $"/select,\"{item.FullPath}\"");
        else if (Directory.Exists(item.Folder)) Open("explorer.exe", $"\"{item.Folder}\"");
        else Dialogs.Error(F("A pasta não existe mais:\n{0}", item.Folder));
    }

    public static void Power(QueueEndAction action)
    {
        if (action == QueueEndAction.Shutdown) Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false })?.Dispose();
        else if (action is QueueEndAction.Sleep or QueueEndAction.Hibernate) SetSuspendState(action == QueueEndAction.Hibernate, false, false);
    }

    /// <summary>Traz para a frente uma janela aberta a pedido do navegador, sem deixá-la presa no topo.</summary>
    public static void ShowInFront(Window w)
    {
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Topmost = true;
        w.Activate();
        w.Topmost = false;
        w.Focus();
    }

    public static string? PickFolder(string? initial, Window owner)
    {
        var d = new Microsoft.Win32.OpenFolderDialog { Title = T("Escolha a pasta") };
        if (Directory.Exists(initial)) d.InitialDirectory = initial;
        return d.ShowDialog(owner) == true ? d.FolderName : null;
    }

    public static string? ClipboardText()
    {
        // Outro programa pode estar usando a área de transferência neste instante.
        for (var i = 0; i < 3; i++)
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch (COMException) { Thread.Sleep(30); }
        return null;
    }

    public static void Copy(string text)
    {
        try { Clipboard.SetDataObject(text, true); }
        catch (COMException) { Dialogs.Error(T("A área de transferência está em uso. Tente de novo.")); }
    }
}

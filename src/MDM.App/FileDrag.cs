using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Mdm.App.Windows;
using Mdm.Core;
using IDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Mdm.App;

/// <summary>Arrasta arquivos concluídos para pastas e programas, como o Explorador de Arquivos faz.</summary>
public static class FileDrag
{
    private const uint Copy = 1, Move = 2, Link = 4;
    private const int Dropped = 0x40100;

    public static bool Passed(Point start, Point now) =>
        Math.Abs(now.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance || Math.Abs(now.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    /// <summary>Faz de um elemento a alça para arrastar o arquivo.</summary>
    public static void Attach(FrameworkElement handle, DownloadItem item)
    {
        Point? start = null;
        handle.MouseLeftButtonDown += (_, e) => { start = e.GetPosition(handle); handle.CaptureMouse(); };
        handle.LostMouseCapture += (_, _) => start = null;
        handle.MouseLeftButtonUp += (_, _) => handle.ReleaseMouseCapture();
        handle.MouseMove += (_, e) =>
        {
            if (start is not { } from || !Passed(from, e.GetPosition(handle))) return;
            start = null;
            Run(Window.GetWindow(handle)!, [item]);
        };
    }

    /// <summary>O mouse deve chegar aqui preso a um elemento da janela: se o botão for solto antes de o Windows assumir, o arrasto só termina se o aviso vier para este programa.</summary>
    public static void Run(Window owner, IReadOnlyList<DownloadItem> items)
    {
        var files = items.Where(i => File.Exists(i.FullPath)).ToList();
        if (files.Count == 0) { Mouse.Capture(null); Dialogs.Error(F("O arquivo não está mais na pasta:\n{0}", items[0].FullPath)); return; }
        var tracked = files.Select(i => (Item: i, File: FileTracker.Open(i.FullPath))).ToList();
        var data = DataFor([.. files.Select(i => i.FullPath)]);
        var (result, effect) = (0, 0u);
        if (ButtonDown()) result = SHDoDragDrop(new WindowInteropHelper(owner).Handle, data, 0, Copy | Move | Link, out effect);
        Mouse.Capture(null);
        if (result < 0) Log.Write($"Arrastar: 0x{result:X8}");
        _ = FollowAsync(tracked, result == Dropped && effect != Copy);
    }

    /// <summary>O Explorador move depois de soltar e não diz para onde; por isso o arquivo é observado por um tempo.</summary>
    private static async Task FollowAsync(List<(DownloadItem Item, FileTracker? File)> tracked, bool mayMove)
    {
        for (var i = 0; mayMove && i < 60 && tracked.Count > 0; i++)
        {
            await Task.Delay(500);
            foreach (var t in tracked.Where(t => !File.Exists(t.Item.FullPath)).ToList())
            {
                if (t.File?.CurrentPath() is { } path) App.Manager.Relocate(t.Item, path);
                t.File?.Dispose();
                tracked.Remove(t);
            }
        }
        foreach (var t in tracked) t.File?.Dispose();
    }

    private static bool ButtonDown()
    {
        const int swapButtons = 23;
        return GetAsyncKeyState(GetSystemMetrics(swapButtons) != 0 ? 2 : 1) < 0;
    }

    private static IDataObject DataFor(string[] paths)
    {
        var ids = Array.ConvertAll(paths, ILCreateFromPath);
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists((uint)ids.Length, ids, out var array));
            var handler = new Guid("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4"); // BHID_DataObject
            var type = typeof(IDataObject).GUID;
            array.BindToHandler(null, ref handler, ref type, out var data);
            PreferCopy(data);
            return data;
        }
        finally { foreach (var id in ids) Marshal.FreeCoTaskMem(id); }
    }

    /// <summary>Sem isto, o Explorador moveria o arquivo quando a pasta fica no mesmo disco. Shift continua movendo.</summary>
    private static void PreferCopy(IDataObject data)
    {
        var format = new FORMATETC { cfFormat = (short)DataFormats.GetDataFormat("Preferred DropEffect").Id, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
        var medium = new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = Marshal.AllocHGlobal(4) };
        Marshal.WriteInt32(medium.unionmember, (int)Copy);
        data.SetData(ref format, ref medium, true);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(IBindCtx? context, ref Guid handler, ref Guid type, [MarshalAs(UnmanagedType.Interface)] out IDataObject data);
    }

    [DllImport("shell32.dll", EntryPoint = "ILCreateFromPathW", CharSet = CharSet.Unicode)] private static extern nint ILCreateFromPath(string path);
    [DllImport("shell32.dll")] private static extern int SHCreateShellItemArrayFromIDLists(uint count, nint[] ids, out IShellItemArray array);
    [DllImport("shell32.dll")] private static extern int SHDoDragDrop(nint owner, IDataObject data, nint source, uint allowed, out uint effect);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}

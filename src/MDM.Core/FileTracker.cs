using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mdm.Core;

/// <summary>Descobre para onde outro programa moveu um arquivo dentro do mesmo disco. Não impede ninguém de usar o arquivo.</summary>
public sealed partial class FileTracker : IDisposable
{
    private readonly SafeFileHandle _handle;
    private FileTracker(SafeFileHandle handle) => _handle = handle;

    public static FileTracker? Open(string path)
    {
        const uint readAttributes = 0x80, shareAll = 7, openExisting = 3;
        var handle = CreateFile(path, readAttributes, shareAll, 0, openExisting, 0, 0);
        if (!handle.IsInvalid) return new(handle);
        handle.Dispose();
        return null;
    }

    /// <summary>Endereço atual, ou null se o arquivo foi apagado ou está na Lixeira.</summary>
    public string? CurrentPath()
    {
        var buffer = new char[32_768];
        var n = GetFinalPathNameByHandle(_handle, buffer, (uint)buffer.Length, 0);
        if (n == 0 || n >= buffer.Length) return null;
        var path = new string(buffer, 0, (int)n);
        path = path.StartsWith(@"\\?\UNC\") ? @"\\" + path[8..] : path.StartsWith(@"\\?\") ? path[4..] : path;
        return path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) || !File.Exists(path) ? null : path;
    }

    public void Dispose() => _handle.Dispose();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint size, uint flags);
}

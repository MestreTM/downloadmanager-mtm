using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mdm.Core;

public static partial class NativeMethods
{
    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle handle, uint code, in byte input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string from, string to, uint flags);

    /// <summary>
    /// Move sem copiar. Devolve false se o destino fica em outro volume; File.Move copiaria por conta própria,
    /// sem andamento nem cancelamento e deixando um arquivo pela metade com o nome final.
    /// </summary>
    internal static bool TryMove(string from, string to)
    {
        const int notSameDevice = 17;
        static string Long(string p) => p.StartsWith(@"\\") ? p : @"\\?\" + Path.GetFullPath(p);
        if (MoveFileEx(Long(from), Long(to), 0)) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == notSameDevice) return false;
        throw error == 5 ? new UnauthorizedAccessException() : new IOException(Marshal.GetPInvokeErrorMessage(error), unchecked((int)0x80070000) | error);
    }

    public static string DownloadsFolder()
    {
        nint p = 0;
        try
        {
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out p) == 0 && Marshal.PtrToStringUni(p) is { Length: > 0 } s)
                return s;
        }
        finally { Marshal.FreeCoTaskMem(p); }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>
    /// Arquivo esparso: sem isto, gravar um trecho no fim de um arquivo grande obriga o NTFS a preencher com zeros
    /// todo o espaço anterior. Volumes sem suporte (exFAT/FAT32) simplesmente ignoram.
    /// </summary>
    internal static void SetSparse(SafeFileHandle handle, bool sparse) =>
        DeviceIoControl(handle, 0x000900C4, sparse ? (byte)1 : (byte)0, 1, 0, 0, out _, 0);
}

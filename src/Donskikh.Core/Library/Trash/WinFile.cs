using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Donskikh.Core.Library;

/// <summary>Чего нет в .NET: номер файла на томе, настоящий путь папки, различает ли папка регистр. Содержимое не читается.</summary>
[SupportedOSPlatform("windows")]
internal static class WinFile
{
    private const uint ReadData = 0x1, ReadAttributes = 0x80, Delete = 0x10000, ListDirectory = 0x1;
    private const uint ShareAll = 0x7, ShareReadDelete = 0x5, OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;

    /// <summary>Длинные пути и имена с точкой на конце открываются буквально, без правок Win32.</summary>
    private static string Verbatim(string path) =>
        path.Length > 2 && path[1] == ':' && !path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\" + path : path;

    /// <summary>Том, номер, размер и время изменения; null — файла нет или атрибуты не прочитать. Ссылка не разыменовывается.</summary>
    internal static FileIdentity? Identity(string path)
    {
        using var handle = CreateFile(Verbatim(path), ReadAttributes, ShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        return Identity(handle);
    }

    internal static FileIdentity? Identity(SafeFileHandle handle)
    {
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var i)) return null;
        return new FileIdentity(i.Volume, ((ulong)i.IndexHigh << 32) | i.IndexLow,
            ((long)i.SizeHigh << 32) | i.SizeLow, ((long)i.WriteHigh << 32) | i.WriteLow);
    }

    /// <summary>Настоящий путь существующей папки: ссылки, SUBST и короткие имена 8.3 раскрыты, буквы — как на диске.</summary>
    internal static string? FinalPath(string folder)
    {
        using var handle = CreateFile(Verbatim(folder), ReadAttributes, ShareAll, 0, OpenExisting, BackupSemantics, 0);
        return FinalPath(handle);
    }

    /// <summary>Где сейчас открытый файл: после переноса дескриптор указывает на новое место.</summary>
    internal static string? FinalPath(SafeFileHandle handle)
    {
        if (handle.IsInvalid) return null;
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        if (length > buffer.Length)
        {
            buffer = new char[length];
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        }
        if (length == 0 || length > buffer.Length) return null;
        var path = new string(buffer, 0, (int)length);
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    /// <summary>Папка с включённым различением регистра (fsutil, WSL): «A.wav» и «a.wav» в ней — разные файлы.</summary>
    internal static bool IsCaseSensitive(string folder)
    {
        using var handle = CreateFile(Verbatim(folder), ReadAttributes, ShareAll, 0, OpenExisting, BackupSemantics, 0);
        return !handle.IsInvalid && GetFileInformationByHandleEx(handle, 23 /* FileCaseSensitiveInfo */, out var flags, sizeof(uint)) && (flags & 1) != 0;
    }

    /// <summary>Можно ли сейчас убрать файл: 0 — да, иначе код Win32 (32 — открыт другой программой, 5 — нет прав).</summary>
    internal static int ProbeDelete(string path)
    {
        using var handle = CreateFile(Verbatim(path), Delete, ShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    /// <summary>
    /// Держать файл, пока он уходит в Корзину: писать в него никто не может, переносить — можно. Код Win32 — как у
    /// <see cref="ProbeDelete"/> (32 — в файл сейчас пишут).
    /// </summary>
    internal static SafeFileHandle Hold(string path, out int code)
    {
        var handle = CreateFile(Verbatim(path), ReadData | ReadAttributes, ShareReadDelete, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        code = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        return handle;
    }

    /// <summary>Открыть папку так, как её открывает FileSystemWatcher (право на список файлов): 0 — открылась, иначе код Win32.</summary>
    internal static int ProbeList(string folder)
    {
        using var handle = CreateFile(folder, ListDirectory, ShareAll, 0, OpenExisting, BackupSemantics | 0x40000000 /* FILE_FLAG_OVERLAPPED */, 0);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    /// <summary>GUID тома («{…}»), на котором лежит файл.</summary>
    internal static string? VolumeGuid(string path)
    {
        var root = new char[1024];
        if (!GetVolumePathName(path, root, (uint)root.Length)) return null;
        var name = new char[64];
        if (!GetVolumeNameForVolumeMountPoint(new string(root).TrimEnd('\0'), name, (uint)name.Length)) return null;
        var text = new string(name).TrimEnd('\0');
        int from = text.IndexOf('{'), to = text.IndexOf('}');
        return from >= 0 && to > from ? text[from..(to + 1)] : null;
    }

    internal static string Message(int code) => new Win32Exception(code).Message;

    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public uint Attributes, CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Information info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out uint value, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint size, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, [Out] char[] root, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string root, [Out] char[] name, uint size);
}

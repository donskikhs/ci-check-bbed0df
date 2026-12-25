namespace Donskikh.Core.Library;

/// <summary>
/// Файл, который видел человек, когда подтверждал Корзину: том, номер файла, размер и время изменения (Mac §119, P1.2).
/// Замена по тому же пути и запись поверх дают другой отпечаток — такой файл в Корзину не идёт.
/// </summary>
/// <param name="Id">Номер файла на томе; вне Windows (сборка для разработки) — время создания.</param>
public readonly record struct FileIdentity(ulong Volume, ulong Id, long Size, long Modified)
{
    /// <summary>null — файла нет, атрибуты не прочитать или путь сетевой (такие пути плеер сам не открывает).</summary>
    public static FileIdentity? Read(string path)
    {
        if (PathCanon.IsRemote(path)) return null;
        try
        {
            if (OperatingSystem.IsWindows()) return WinFile.Identity(path);
            var info = new FileInfo(path);
            return info.Exists ? new FileIdentity(0, (ulong)info.CreationTimeUtc.Ticks, info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>То же о папке: время меняется, когда в ней что-то появилось, исчезло или сменило имя (кроме FAT).</summary>
    internal static FileIdentity? ReadFolder(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return WinFile.Identity(path);
            var info = new DirectoryInfo(path);
            return info.Exists ? new FileIdentity(0, (ulong)info.CreationTimeUtc.Ticks, 0, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// Изменение было достаточно давно, чтобы следующее получило другое время: часы тома идут шагами (FAT — 2 с), и два
    /// изменения подряд могут выглядеть как одно.
    /// </summary>
    internal bool IsSettled =>
        (OperatingSystem.IsWindows() ? DateTime.UtcNow.ToFileTimeUtc() : DateTime.UtcNow.Ticks) - Modified > TimeSpan.FromSeconds(3).Ticks;

    /// <summary>
    /// Тот же файл после переноса в пределах тома: размер и время изменения перенос не меняет, а номер на exFAT может
    /// смениться вместе с папкой.
    /// </summary>
    internal bool SameContent(FileIdentity other) => Size == other.Size && Modified == other.Modified;
}

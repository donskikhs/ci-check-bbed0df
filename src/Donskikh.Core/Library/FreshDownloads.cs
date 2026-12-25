using System.Runtime.InteropServices;

namespace Donskikh.Core.Library;

/// <summary>Аудиофайл из «Загрузок»: появился в папке вчера или сегодня.</summary>
public sealed record DownloadedFile(string Path, long Size, DateTime When)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// Свежие загрузки (голосовые 25.12: «чтобы не тащить из Проводника», «только то, что скачал вчера и сегодня»). Папка только
/// читается: в медиатеку файл попадает, когда его включили или куда-то добавили.
/// </summary>
public static class FreshDownloads
{
    /// <summary>Больше показывать незачем: дальше — это уже папка с музыкой, её добавляют целиком.</summary>
    public const int Limit = 500;

    /// <summary>Подмена папки для тестов и обхода окон.</summary>
    public static string? FolderForTest { get; set; }

    /// <summary>
    /// Папка «Загрузки» этого пользователя; на Windows её часто переносят на другой диск, поэтому спрашиваем систему.
    /// null — её нет.
    /// </summary>
    public static string? Folder()
    {
        if (FolderForTest is { } test) return test;
        if (OperatingSystem.IsWindows())
            try
            {
                if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var known) == 0 && Directory.Exists(known)) return known;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) { }
        var usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(usual) ? usual : null;
    }

    /// <summary>
    /// Аудиофайлы, появившиеся с начала вчерашнего дня, новые — сверху. Время — когда файл создан здесь или записан, что позже:
    /// у распакованного из архива дата записи старая. Недокачанные отсеиваются сами: у них другое расширение.
    /// </summary>
    public static IReadOnlyList<DownloadedFile> Find(string folder, DateTime now, CancellationToken ct = default)
    {
        var since = now.Date.AddDays(-1);
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 3,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        var found = new List<DownloadedFile>();
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (!AudioFormats.Extensions.Contains(file.Extension)) continue;
            var when = file.CreationTime > file.LastWriteTime ? file.CreationTime : file.LastWriteTime;
            if (when < since || file.Length == 0 || AudioFormats.IsTypeScriptSource(file.FullName)) continue;
            found.Add(new DownloadedFile(file.FullName, file.Length, when));
        }
        return found.OrderByDescending(f => f.When).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).Take(Limit).ToList();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);
}

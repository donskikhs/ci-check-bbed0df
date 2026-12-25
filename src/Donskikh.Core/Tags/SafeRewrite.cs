using System.Security.Cryptography;

namespace Donskikh.Core.Tags;

/// <summary>Файл всё время меняет другая программа: наша запись не сделана, в файле осталась её версия.</summary>
public sealed class FileChangedException() : IOException(Localizer.T("Файл сейчас меняет другая программа — повторите позже."));

/// <summary>Версия файла: размер и время изменения.</summary>
public readonly record struct FileStamp(long Size, DateTime ModifiedUtc)
{
    public static FileStamp Read(string path)
    {
        var info = new FileInfo(path);
        return new FileStamp(info.Length, info.LastWriteTimeUtc); // файла нет — FileNotFoundException из Length
    }

    /// <summary>
    /// FAT хранит время с точностью 2 с: изменение сразу после чтения получит то же время. Такому времени, прочитанному
    /// по горячим следам, верить нельзя (тот же приём, что у git с индексом). У NTFS и APFS целых секунд почти не бывает.
    /// </summary>
    public bool MayHideChange(DateTime nowUtc) =>
        ModifiedUtc.Ticks % TimeSpan.TicksPerSecond == 0 && nowUtc - ModifiedUtc < TimeSpan.FromSeconds(3);
}

/// <summary>
/// Правка файла через копию рядом и атомарную замену. Копия — снимок прошлого: то, что другая программа записала в файл после
/// копирования, замена стёрла бы. Поэтому прямо перед заменой файл сверяется с тем, что скопировали (W10 №5); изменился —
/// всё заново с новой копии, несколько раз не вышло — <see cref="FileChangedException"/>, файл не тронут.
/// </summary>
internal static class SafeRewrite
{
    internal const int Attempts = 4;
    /// <summary>Содержимое сверяется у файлов до этого размера; у больших (видео) — размер и время.</summary>
    private const long HashLimit = 512L << 20;

    /// <summary>Для проверок: вызывается между правкой копии и сверкой, с путём файла. Виден только в своём потоке вызовов.</summary>
    internal static readonly AsyncLocal<Action<string>?> BeforeReplace = new();

    /// <summary>Правка тегов и запись меток — по очереди: одновременно на одном файле они только мешали бы друг другу.</summary>
    private static readonly Lock Gate = new();

    /// <returns>Версия, с которой сделана копия, и версия, получившаяся после замены.</returns>
    public static (FileStamp Source, FileStamp Result) Run(string path, Action<string> edit)
    {
        using var critical = CriticalWork.Begin($"запись тегов: {Path.GetFileName(path)}");
        lock (Gate)
            for (var attempt = 1; ; attempt++)
            {
                if (TryOnce(path, edit) is { } done) return done;
                AppLog.Warn($"Файл изменён другой программой во время записи тегов, попытка {attempt}: {path}");
                if (attempt == Attempts) throw new FileChangedException();
                Thread.Sleep(50 * attempt); // другая программа, возможно, ещё пишет
            }
    }

    private static (FileStamp, FileStamp)? TryOnce(string path, Action<string> edit)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temp = Path.Combine(dir, $".donskikh-{Guid.NewGuid():N}{Path.GetExtension(path)}");
        try
        {
            var source = FileStamp.Read(path);
            File.Copy(path, temp);
            var copied = source.Size <= HashLimit ? Hash(temp) : null;
            if (FileStamp.Read(path) != source) return null;
            try { edit(temp); }
            // Копия, снятая посреди чужой записи, могла не разобраться — это не повреждённый файл, а повод повторить.
            catch (Exception ex) when (ex is not FileChangedException && FileStamp.Read(path) != source) { return null; }
            BeforeReplace.Value?.Invoke(path);
            // Время может и не измениться (FAT — 2 с; редакторы тегов умеют его сохранять) — поэтому и содержимое.
            if (copied != null && FileStamp.Read(path) == source && !copied.AsSpan().SequenceEqual(Hash(path))) return null;
            if (FileStamp.Read(path) != source) return null;
            File.Replace(temp, path, destinationBackupFileName: null);
            return (source, FileStamp.Read(path));
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static byte[] Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        return SHA256.HashData(stream);
    }
}

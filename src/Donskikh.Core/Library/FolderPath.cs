using System.Text;

namespace Donskikh.Core.Library;

/// <summary>
/// Сравнение путей папок, как <c>FolderPath</c> на Mac: Unicode в форме NFC, без завершающего
/// разделителя. На Windows регистр букв не важен (NTFS), на Mac/Linux — важен.
/// </summary>
public static class FolderPath
{
    public static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer Comparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string Normalized(string path)
    {
        var value = path.Normalize(NormalizationForm.FormC);
        while (value.Length > 1 && IsSeparator(value[^1]) && !IsRoot(value)) value = value[..^1];
        return value;
    }

    /// <summary>
    /// Путь для хранения: без разделителя на конце, буквы — как на диске. Windows считает «Й» одним знаком и «И» + «◌̆»
    /// (папка, скопированная с Mac) разными именами, поэтому записанный в NFC путь такой папки не открывался, и плеер
    /// находил в ней 0 файлов (отчёт 9fd09f). NFC — только для сравнения.
    /// </summary>
    public static string Stored(string path)
    {
        while (path.Length > 1 && IsSeparator(path[^1]) && !IsRoot(path)) path = path[..^1];
        return path;
    }

    /// <summary>Остаток пути внутри папки — буквами самого <paramref name="path"/>; null — путь не в папке.</summary>
    public static string? Rest(string folder, string path, StringComparison? comparison = null)
    {
        var f = Normalized(folder).Replace('\\', '/').TrimEnd('/') + "/";
        if (!path.Normalize(NormalizationForm.FormC).Replace('\\', '/').StartsWith(f, comparison ?? Comparison)) return null;
        // Длина в знаках у двух записей одного имени разная — место ищется по числу разделителей.
        var left = f.Count(c => c == '/');
        for (var i = 0; i < path.Length; i++)
            if (IsSeparator(path[i]) && --left == 0) return path[(i + 1)..];
        return null;
    }

    /// <summary>Как <see cref="Rest"/>, но буквы папки — те же самые, форма Unicode не подменяется.</summary>
    public static string? RestExactly(string folder, string path, StringComparison? comparison = null)
    {
        var f = folder.Replace('\\', '/').TrimEnd('/') + "/";
        return path.Length > f.Length && path.Replace('\\', '/').StartsWith(f, comparison ?? Comparison) ? path[f.Length..] : null;
    }

    /// <summary>
    /// Как путь записан на диске, если отличается только формой Unicode; null — такой папки или файла нет
    /// или подходят сразу несколько (тогда выбрать нельзя).
    /// </summary>
    public static string? FindOnDisk(string path)
    {
        if (Directory.Exists(path) || File.Exists(path)) return path;
        var parent = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(parent) || name.Length == 0 || FindOnDisk(parent) is not { } dir) return null;
        try
        {
            return OnlySame(Directory.EnumerateFileSystemEntries(dir), name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Единственный путь, имя которого отличается от <paramref name="name"/> только записью; несколько — null.</summary>
    internal static string? OnlySame(IEnumerable<string> entries, string name)
    {
        var same = entries.Where(e => Same(Path.GetFileName(e), name)).Take(2).ToList();
        return same.Count == 1 ? same[0] : null;
    }

    /// <summary>
    /// На диске есть отдельный файл или папка именно с таким написанием. APFS форму Unicode не различает, и ответ «есть»
    /// там ничего не доказывает, — на Mac всегда false.
    /// </summary>
    public static bool HasOwnEntry(string path) => !OperatingSystem.IsMacOS() && (Directory.Exists(path) || File.Exists(path));

    /// <summary>Файл именно с таким именем есть на диске, и запись с похожим именем — не он. Сетевой путь не спрашиваем.</summary>
    public static bool IsAnotherFile(string path) => !PathCanon.IsRemote(path) && HasOwnEntry(path);

    /// <summary>Внутри именно этой папки: буквы пути те же, форма Unicode не подменяется.</summary>
    public static bool ContainsExactly(string folder, string path)
    {
        var f = Stored(folder);
        return path.Length > f.Length && path.StartsWith(f, Comparison) && (IsSeparator(path[f.Length]) || IsSeparator(f[^1]));
    }

    /// <summary>
    /// Самая глубокая из папок, в которой лежит путь: по точным буквам, а если такой нет — без учёта формы Unicode, когда
    /// подходит одна. Две папки «й» разных форм рядом — разные, и файл каждой принадлежит своей (W10 №8).
    /// </summary>
    public static T? Owner<T>(IEnumerable<T> folders, Func<T, string> pathOf, string path) where T : class
    {
        var list = folders as IReadOnlyCollection<T> ?? folders.ToList();
        if (list.Where(f => ContainsExactly(pathOf(f), path)).MaxBy(f => pathOf(f).Length) is { } exact) return exact;
        var similar = list.Where(f => Contains(pathOf(f), path)).GroupBy(f => Normalized(pathOf(f)).Length).MaxBy(g => g.Key)?.ToList();
        if (similar is not [var only]) return null;
        // Папка с написанием из самого пути есть на диске — значит, «похожая» — соседняя, а не эта (ревью W13).
        return Rest(pathOf(only), path) is { } rest && path.Length > rest.Length && IsAnotherFile(Stored(path[..^rest.Length])) ? null : only;
    }

    /// <summary>
    /// Что лежит в папке, в исходном порядке. Лежащее в папке с другой формой тех же букв — только если эта папка записана
    /// не так, как на диске: точных путей в ней нет, и на диске такого написания нет.
    /// </summary>
    public static List<T> Inside<T>(string folder, IEnumerable<T> items, Func<T, string> pathOf, bool? formsDiffer = null)
    {
        var found = items.Where(i => Contains(folder, pathOf(i))).ToList();
        var exact = found.Where(i => ContainsExactly(folder, pathOf(i))).ToList();
        if (exact.Count == found.Count || !(formsDiffer ?? !OperatingSystem.IsMacOS())) return found;
        // Сетевую папку не спрашиваем: отключённый сервер отвечает минутами.
        return exact.Count > 0 || IsAnotherFile(folder) ? exact : found;
    }

    /// <summary>Один файл или папка: те же буквы, либо другая форма, если отдельного файла с таким написанием нет.</summary>
    public static bool SameEntry(string a, string b) =>
        string.Equals(Stored(a), Stored(b), Comparison)
        || Same(a, b) && (PathCanon.IsRemote(a) || !(HasOwnEntry(a) && HasOwnEntry(b)));

    /// <summary>Лежит ли <paramref name="path"/> внутри папки <paramref name="folder"/> (на любой глубине).</summary>
    public static bool Contains(string folder, string path)
    {
        var f = Normalized(folder);
        var p = path.Normalize(NormalizationForm.FormC);
        if (p.Length <= f.Length || !p.StartsWith(f, Comparison)) return false;
        return IsSeparator(p[f.Length]) || IsSeparator(f[^1]);
    }

    public static bool Same(string a, string b) => string.Equals(Normalized(a), Normalized(b), Comparison);

    /// <summary>Папка с разделителем на конце — для поиска по началу пути.</summary>
    public static string Prefix(string folder)
    {
        var f = Normalized(folder);
        return IsSeparator(f[^1]) ? f : f + Path.DirectorySeparatorChar;
    }

    private static bool IsSeparator(char c) => c == '/' || c == '\\';
    private static bool IsRoot(string value) => value is "/" || (value.Length == 3 && value[1] == ':');
}

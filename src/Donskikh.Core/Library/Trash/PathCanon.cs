using System.Text;

namespace Donskikh.Core.Library;

/// <summary>
/// Один вид пути для всех сравнений Корзины (Mac §121.1, M28): запись медиатеки, лист CUE и диск могут писать один файл
/// по-разному — регистр, «..», ссылка на папку, SUBST, короткое имя 8.3, «й» одним знаком или двумя. Помнит папки, поэтому
/// живёт один проход. Не потокобезопасен.
/// </summary>
public sealed class PathCanon
{
    private readonly Dictionary<string, (string Path, bool Exists)> _folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _caseSensitive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _names = new(StringComparer.Ordinal);

    /// <summary>Тесты: том различает регистр букв.</summary>
    public bool? CaseSensitiveOverride { get; init; }

    /// <summary>Сетевая папка или подключённый сетевой диск: ничего там не открываем.</summary>
    public static bool IsRemote(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (NetworkPath.IsNetwork(path)) return true;
        if (path.Length < 2 || path[1] != ':' || !char.IsAsciiLetter(path[0])) return false;
        try { return new DriveInfo(path[..1]).DriveType == DriveType.Network; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Без регистра и формы Unicode — для подсказок «где искать», не для решения.</summary>
    public static string Loose(string text) => text.Normalize(NormalizationForm.FormC).ToLowerInvariant();

    /// <summary>
    /// Ключ файла. NTFS хранит «й» одним знаком и двумя как разные файлы, поэтому у существующего файла остаются буквы
    /// диска; к NFC приводится только то, чего на диске нет. <paramref name="following"/>: false — файл заведомо не ссылка.
    /// </summary>
    public string Key(string path, bool following = true)
    {
        var full = Physical(path, following);
        if (IsRemote(full)) return Loose(full).Replace('/', '\\');
        if (OperatingSystem.IsMacOS() || !Exists(full)) full = full.Normalize(NormalizationForm.FormC);
        return IsCaseSensitive(Path.GetDirectoryName(full) ?? full) ? full : full.ToLowerInvariant();
    }

    /// <summary>Ключ записи: у «образ#cueNN» — ключ образа и номер.</summary>
    public string TrackKey(string filePath)
    {
        if (!CueImport.IsVirtualPath(filePath)) return Key(filePath);
        var at = filePath.LastIndexOf("#cue", StringComparison.Ordinal);
        return Key(filePath[..at]) + filePath[at..];
    }

    /// <summary>Физический путь: папки и ссылки разыменованы, буквы — как на диске. Сетевой — только разбор текста.</summary>
    public string Physical(string path, bool following = true)
    {
        if (!Path.IsPathFullyQualified(path)) return path;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (ArgumentException) { return path; }
        if (IsRemote(full)) return full;
        var name = Path.GetFileName(full);
        if (name.Length == 0 || Path.GetDirectoryName(full) is not { } parent) return full;
        var (folder, exists) = Folder(parent);
        var result = Path.Combine(folder, exists ? OnDisk(folder, name) : name);
        return exists && following && Target(result, isFolder: false) is { } target ? Physical(target, following: false) : result;
    }

    private (string Path, bool Exists) Folder(string path)
    {
        if (_folders.TryGetValue(path, out var known)) return known;
        var result = Resolve(path);
        _folders[path] = result;
        return result;
    }

    private (string Path, bool Exists) Resolve(string path)
    {
        if (OperatingSystem.IsWindows() && Directory.Exists(path) && WinFile.FinalPath(path) is { } final) return (final, true);
        var name = Path.GetFileName(path);
        if (name.Length == 0 || Path.GetDirectoryName(path) is not { } up) return (path, Directory.Exists(path));
        var (parent, exists) = Folder(up);
        var full = Path.Combine(parent, exists ? OnDisk(parent, name) : name);
        if (!exists || !Directory.Exists(full)) return (full, false);
        return Target(full, isFolder: true) is { } target ? Folder(target) : (full, true);
    }

    /// <summary>Имя буквами диска, если отличается только формой Unicode; нет такого или таких несколько — как дано.</summary>
    private string OnDisk(string folder, string name)
    {
        // APFS форму не различает; проверка на диске ответила бы «есть» на оба написания.
        if (OperatingSystem.IsMacOS() || Exists(Path.Combine(folder, name)) || name.All(char.IsAscii)) return name;
        if (!_names.TryGetValue(folder, out var names))
        {
            names = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    var found = Path.GetFileName(entry);
                    if (found.All(char.IsAscii)) continue;
                    names[Loose(found)] = names.ContainsKey(Loose(found)) ? "" : found;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _names[folder] = names;
        }
        return names.TryGetValue(Loose(name), out var real) && real.Length > 0 ? real : name;
    }

    private bool IsCaseSensitive(string folder)
    {
        if (CaseSensitiveOverride is { } forced) return forced;
        if (_caseSensitive.TryGetValue(folder, out var known)) return known;
        var result = OperatingSystem.IsWindows() ? WinFile.IsCaseSensitive(folder) : !OperatingSystem.IsMacOS();
        _caseSensitive[folder] = result;
        return result;
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static string? Target(string path, bool isFolder)
    {
        try
        {
            FileSystemInfo info = isFolder ? new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget == null ? null : info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

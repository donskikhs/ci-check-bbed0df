using Donskikh.Core.Playlists;

namespace Donskikh.Core.Library;

/// <summary>
/// Поиск по пути, когда одно имя бывает записано по-разному. NTFS хранит «й» одним знаком и «и» + «◌̆» как два разных файла,
/// и оба могут лежать рядом (W10 №8), поэтому сначала — точное написание (регистр — по правилам системы), а без учёта формы
/// Unicode, регистра и вида разделителей — только когда подходящий один: так находится путь, записанный другой программой.
/// </summary>
public sealed class PathIndex<T>
{
    private readonly Dictionary<string, List<T>> _exact = new(FolderPath.Comparer);
    private readonly Dictionary<string, List<T>> _loose = new(StringComparer.Ordinal);

    public void Add(string path, T value)
    {
        Add(_exact, Exact(path), value);
        Add(_loose, PlaylistPathMatcher.Normalize(path), value);
    }

    /// <summary>Записанные именно так; если таких нет — все, что отличаются только написанием.</summary>
    public IReadOnlyList<T> All(string path) =>
        _exact.TryGetValue(Exact(path), out var same) ? same
        : _loose.TryGetValue(PlaylistPathMatcher.Normalize(path), out var similar) ? similar : [];

    /// <summary>Путь ведёт к одной записи; <paramref name="exact"/> — написан он точно так же.</summary>
    public bool TryGet(string path, out T value, out bool exact)
    {
        exact = _exact.TryGetValue(Exact(path), out var found);
        if (exact || _loose.TryGetValue(PlaylistPathMatcher.Normalize(path), out found) && found.Count == 1)
        {
            value = found![0];
            return true;
        }
        value = default!;
        return false;
    }

    public bool TryGet(string path, out T value) => TryGet(path, out value, out _);

    private static string Exact(string path) => OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;

    private static void Add(Dictionary<string, List<T>> map, string key, T value)
    {
        if (map.TryGetValue(key, out var list)) list.Add(value); else map[key] = [value];
    }
}

/// <summary>
/// Исключённые папки: свои буквы — всегда, другая форма Unicode — только если папки с таким написанием на диске нет
/// (путь записала прежняя версия). Иначе исключение «й» убирало бы и соседнюю папку «й» другой формы.
/// </summary>
public sealed class ExcludedFolders(IReadOnlyCollection<string> paths, Func<string, bool>? hasOwnEntry = null)
{
    private readonly Dictionary<string, bool> _own = new(StringComparer.Ordinal);

    public bool Contains(string path)
    {
        foreach (var folder in paths)
        {
            if (FolderPath.ContainsExactly(folder, path)) return true;
            if (!FolderPath.Contains(folder, path)) continue;
            if (!_own.TryGetValue(folder, out var own)) _own[folder] = own = (hasOwnEntry ?? FolderPath.HasOwnEntry)(folder);
            if (!own) return true;
        }
        return false;
    }
}

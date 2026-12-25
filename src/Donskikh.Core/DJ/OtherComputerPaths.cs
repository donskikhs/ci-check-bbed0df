using Donskikh.Core.Playlists;

namespace Donskikh.Core.DJ;

/// <summary>
/// Файлы библиотеки DJ-программы с другого компьютера (коллекция Traktor с Mac): диск и начало пути там другие, поэтому
/// трек ищется по остатку пути — самое длинное совпадение с конца: имя файла, папка над ним и т. д.
/// Похожие без единственного лучшего не подставляются.
/// </summary>
public static class OtherComputerPaths
{
    /// <summary>Найденный трек; <c>Tail</c> — сколько частей пути совпало с конца (1 — только имя файла).</summary>
    public readonly record struct Found(long Id, int Tail);

    /// <param name="library">Пути медиатеки. Два имени, отличающихся только записью букв, — похожие: ни одно не подставляется.</param>
    public static Dictionary<string, Found> Match(IEnumerable<(long Id, string Path)> library, IEnumerable<string> files, CancellationToken ct = default)
    {
        var result = new Dictionary<string, Found>();
        var wanted = files.Select(f => (File: f, Parts: Parts(PlaylistPathMatcher.Normalize(f)))).Where(x => x.Parts.Length > 0).ToList();
        if (wanted.Count == 0) return result;
        var names = wanted.Select(x => x.Parts[^1]).ToHashSet();
        var byName = library.Select(t => (t.Id, Parts: Parts(PlaylistPathMatcher.Normalize(t.Path)))).Where(x => x.Parts.Length > 0 && names.Contains(x.Parts[^1]))
            .ToLookup(x => x.Parts[^1]);
        foreach (var (file, parts) in wanted)
        {
            ct.ThrowIfCancellationRequested();
            var (best, tail, same) = (0L, 0, 0);
            foreach (var (id, candidate) in byName[parts[^1]])
            {
                var n = CommonTail(parts, candidate);
                if (n > tail) (best, tail, same) = (id, n, 1);
                else if (n == tail) same++;
            }
            // Одно имя файла («Intro.mp3») или общая папка диска («CD1/01.mp3») — ещё не тот же трек.
            var folder = parts.Length > 1 ? parts[^2] : "";
            if (same == 1 && (tail > 2 || tail == 2 && !IsDiscFolder(folder))) result[file] = new Found(best, tail);
        }
        // Один трек на несколько файлов: у кого совпало больше — точнее. Одинаково сильные — один и тот же файл, только если
        // путь внутри диска совпал целиком (диск на Mac переименовали, или это копия на втором диске); иначе это разные
        // файлы («/old-a/set/a.mp3» и «/old-b/set/a.mp3»), какой из них наш — неизвестно, не подставляется ни один.
        foreach (var group in result.GroupBy(kv => kv.Value.Id).Where(g => g.Count() > 1).ToList())
        {
            var longest = group.Max(kv => kv.Value.Tail);
            var sameFile = group.Where(kv => kv.Value.Tail == longest).Select(kv => InsideVolume(kv.Key)).Distinct().Count() == 1;
            foreach (var (file, found) in group)
                if (found.Tail < longest || !sameFile) result.Remove(file);
        }
        return result;
    }

    private static bool IsDiscFolder(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^(cd|disc|disk|диск|side|сторона)?[\s_\-]*[0-9a-dа-г]{0,2}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Путь без имени диска: «/Volumes/USB/Music/a.mp3» и «/Music/a.mp3» (загрузочный диск) → «Music/a.mp3».</summary>
    private static string InsideVolume(string file)
    {
        var parts = Parts(PlaylistPathMatcher.Normalize(file));
        return string.Join('/', parts is ["volumes", _, .. var rest] ? rest : parts);
    }

    private static string[] Parts(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static int CommonTail(string[] a, string[] b)
    {
        var n = 0;
        while (n < a.Length && n < b.Length && a[a.Length - 1 - n] == b[b.Length - 1 - n]) n++;
        return n;
    }
}

using Donskikh.Core.Playlists;

namespace Donskikh.Core.Library;

/// <summary>Отрезок образа по листу CUE: номер и границы в кадрах CD (1/75 с), как в самом листе (Mac M27).</summary>
/// <param name="End">null — до конца файла.</param>
public readonly record struct CueSegment(string Track, long Start, long? End)
{
    public static CueSegment From(string track, double start, double? end) => new(track, Frame(start), end is { } e ? Frame(e) : null);
    private static long Frame(double seconds) => (long)Math.Round(seconds * 75, MidpointRounding.AwayFromZero);
}

/// <summary>Что говорит лист CUE на диске: какие отрезки он даёт каждому образу (ключ образа — <see cref="PathCanon.Key"/>).</summary>
public sealed class SheetCheck
{
    public enum State
    {
        /// <summary>Листа на диске нет — решает медиатека.</summary>
        Missing,
        /// <summary>Не прочитан, разобран не полностью или файл не находится однозначно — решать нельзя.</summary>
        Unreadable,
        Tracks,
    }

    private readonly HashSet<string>? _files;

    private SheetCheck(State kind, Dictionary<string, HashSet<CueSegment>>? map = null, HashSet<string>? files = null)
    {
        Kind = kind;
        Map = map ?? [];
        _files = files;
    }

    public State Kind { get; }
    public IReadOnlyDictionary<string, HashSet<CueSegment>> Map { get; }

    public static readonly SheetCheck Missing = new(State.Missing), Unreadable = new(State.Unreadable, files: []);

    /// <summary>Не разобранный лист и файлы, которые он всё же называет (<see cref="CueSheetLinks.References(byte[], string, PathCanon)"/>); null — не прочитан совсем.</summary>
    public static SheetCheck UnreadableNaming(HashSet<string>? files) => new(State.Unreadable, files: files);

    /// <summary>Не разобранный лист держит файл, только если назвал именно его: «01» есть в любом листе (INDEX 01).</summary>
    public bool Blocks(string key) => Kind == State.Unreadable && (_files == null || _files.Contains(CueSheetLinks.Bare(key)));
    public static SheetCheck Of(Dictionary<string, HashSet<CueSegment>> map) => map.Count == 0 ? Unreadable : new(State.Tracks, map);

    /// <summary>Один лист под двумя написаниями пути: берётся худший ответ.</summary>
    public SheetCheck Merge(SheetCheck other)
    {
        if (Kind == State.Missing) return other;
        if (other.Kind == State.Missing || Kind == State.Unreadable) return this;
        if (other.Kind == State.Unreadable) return other;
        var map = Map.ToDictionary(p => p.Key, p => p.Value.ToHashSet());
        foreach (var (image, segments) in other.Map)
            if (!map.TryAdd(image, segments.ToHashSet())) map[image].UnionWith(segments);
        return Of(map);
    }
}

/// <summary>
/// Выбранные отрезки. Лист «закрыт», если каждый его отрезок — выбранная запись из этого же листа или с теми же
/// границами (второй лист с той же разметкой). Те же номера с другими границами — другие треки (M27).
/// </summary>
public sealed class CueCoverage
{
    private readonly Dictionary<string, List<(string? Sheet, CueSegment? Segment)>> _rows = [];

    public CueCoverage(IEnumerable<TrashRow> rows, PathCanon canon)
    {
        foreach (var row in rows)
        {
            var track = canon.TrackKey(row.FilePath);
            if (!_rows.TryGetValue(track, out var list)) _rows[track] = list = [];
            list.Add((row.CuePath is { } sheet ? canon.Key(sheet) : null,
                row.CueStart is { } start ? CueSegment.From(track, start, row.CueEnd) : null));
        }
    }

    /// <param name="sheet">Ключ листа.</param>
    public bool Covers(IEnumerable<CueSegment> segments, string sheet) =>
        segments.All(s => _rows.TryGetValue(s.Track, out var rows) && rows.Any(r => r.Sheet == sheet || r.Segment == s));
}

/// <summary>
/// Папки на диске в эту минуту: каждая читается один раз за проход. Между файлами группы не хранится — лист мог
/// появиться только что, а на FAT время папки этого не показывает.
/// </summary>
public sealed class FolderListings
{
    public sealed class Listing
    {
        /// <summary>Имя и имя без расширения (<see cref="PathCanon.Loose"/>) → аудиофайлы папки.</summary>
        internal readonly Dictionary<string, List<string>> Audio = [], Stems = [];
        public List<string> Names { get; } = [];
        public List<string> Folders { get; } = [];
        public List<string> Sheets { get; } = [];
    }

    private readonly Dictionary<string, Listing?> _known = new(StringComparer.Ordinal);
    /// <summary>Файлы, которые называет лист, — раз за проход.</summary>
    internal Dictionary<string, HashSet<string>?> References { get; } = new(StringComparer.Ordinal);

    /// <summary>null — папку не прочитать (или её нет).</summary>
    public Listing? this[string folder]
    {
        get
        {
            if (!_known.TryGetValue(folder, out var listing)) _known[folder] = listing = Read(folder);
            return listing;
        }
    }

    private static Listing? Read(string folder)
    {
        if (PathCanon.IsRemote(folder)) return null;
        var result = new Listing();
        try
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                var name = entry.Name;
                if (entry.Attributes.HasFlag(FileAttributes.Directory))
                {
                    if (!name.StartsWith('.')) result.Folders.Add(entry.FullName);
                    continue;
                }
                result.Names.Add(name);
                // Скрытые и системные файлы плеер в папках не видит.
                if (name.StartsWith('.') || (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                if (Path.GetExtension(name).Equals(".cue", StringComparison.OrdinalIgnoreCase)) result.Sheets.Add(entry.FullName);
                else if (AudioFormats.IsSupported(entry.FullName))
                {
                    Add(result.Audio, PathCanon.Loose(name), entry.FullName);
                    Add(result.Stems, PathCanon.Loose(Path.GetFileNameWithoutExtension(name)), entry.FullName);
                }
            }
        }
        // Чтение оборвалось — список неполный, по нему решать нельзя.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { return null; }
        result.Folders.Sort(StringComparer.Ordinal);
        result.Sheets.Sort(StringComparer.Ordinal);
        return result;
    }

    private static void Add(Dictionary<string, List<string>> map, string key, string path)
    {
        if (map.TryGetValue(key, out var list)) list.Add(path); else map[key] = [path];
    }
}

/// <summary>Чтение листов CUE с диска и поиск листов, которым нужен файл (Mac M27, M29).</summary>
public static class CueSheetLinks
{
    /// <summary>Спутники трека с тем же именем: текст, обложка, журнал — образом листа быть не могут.</summary>
    private static readonly HashSet<string> Companions = [".lrc", ".txt", ".cue", ".log", ".jpg", ".jpeg", ".png", ".gif", ".webp",
        ".pdf", ".nfo", ".m3u", ".m3u8", ".md5", ".sfv", ".accurip"];

    public static SheetCheck Read(string path, PathCanon canon, FolderListings folders)
    {
        // Лист на сетевом диске не открываем — значит, и проверить по нему нельзя.
        if (PathCanon.IsRemote(path)) return SheetCheck.Unreadable;
        if (!File.Exists(path)) return SheetCheck.Missing;
        CueSheet sheet;
        try { sheet = CueSheet.Read(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return SheetCheck.Unreadable; }
        if (sheet.Tracks.Count == 0 || sheet.IsStructurallyIncomplete) return SheetCheck.Unreadable;
        var files = sheet.Files;
        var map = new Dictionary<string, HashSet<CueSegment>>();
        var found = new Dictionary<string, string?>();
        foreach (var name in files)
        {
            if (Resolve(name, path, files.Count == 1, folders) is { } media) found[name] = media;
            // Лист на несколько файлов, и этого уже нет (ушёл в Корзину первым из альбома): остальные известны.
            else if (files.Count > 1 && IsGone(name, path, folders)) found[name] = null;
            else return SheetCheck.Unreadable;
        }
        foreach (var track in sheet.Tracks)
        {
            if (found[track.Start.File] is not { } media) continue;
            var image = canon.Key(media);
            if (!map.TryGetValue(image, out var segments)) map[image] = segments = [];
            segments.Add(CueSegment.From(CueImport.VirtualPath(image, track.Number), track.Start.Seconds, track.End));
        }
        return SheetCheck.Of(map);
    }

    /// <summary>Те же правила, что у <see cref="CueImport.Resolve"/>, но два подходящих файла — не «первый», а «неизвестно».</summary>
    private static string? Resolve(string name, string sheet, bool isOnly, FolderListings folders)
    {
        if (Candidate(name, sheet) is not { } candidate) return null;
        if (folders[Path.GetDirectoryName(candidate)!] is { } there)
        {
            if (there.Audio.TryGetValue(PathCanon.Loose(Path.GetFileName(candidate)), out var exact)) return Only(exact, Path.GetFileName(candidate), Path.GetFileName);
            if (there.Stems.TryGetValue(PathCanon.Loose(Path.GetFileNameWithoutExtension(candidate)), out var same)
                && Only(same, Path.GetFileNameWithoutExtension(candidate), Path.GetFileNameWithoutExtension) is { } stem) return stem;
        }
        return isOnly && folders[Path.GetDirectoryName(Path.GetFullPath(sheet))!] is { } own
            && own.Stems.TryGetValue(PathCanon.Loose(Path.GetFileNameWithoutExtension(sheet)), out var bySheet)
            ? Only(bySheet, Path.GetFileNameWithoutExtension(sheet), Path.GetFileNameWithoutExtension) : null;
    }

    /// <summary>Из похожих имён — записанное буква в букву («й» двух форм рядом — разные файлы), иначе единственное.</summary>
    private static string? Only(List<string> similar, string name, Func<string, string?> nameOf)
    {
        var exact = similar.Where(p => string.Equals(nameOf(p), name, FolderPath.Comparison)).ToList();
        return (exact.Count > 0 ? exact : similar) is [var only] ? only : null;
    }

    private static string? Candidate(string name, string sheet)
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sheet))!,
                name.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
            return PathCanon.IsRemote(path) || Path.GetDirectoryName(path) == null ? null : path;
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Папка читается, и файла с таким именем (с любым расширением) в ней нет; не прочитать — false.</summary>
    private static bool IsGone(string name, string sheet, FolderListings folders)
    {
        if (Candidate(name, sheet) is not { } candidate) return false;
        var folder = Path.GetDirectoryName(candidate)!;
        if (folders[folder] is not { } listing)
            // Папки диска («CD1») больше нет — нет и файла. Отключённый диск или нет прав — решать нельзя.
            return !Directory.Exists(folder) && Path.GetDirectoryName(folder) is { } up && folders[up] != null;
        string wanted = PathCanon.Loose(Path.GetFileNameWithoutExtension(candidate)), full = PathCanon.Loose(Path.GetFileName(candidate));
        return !listing.Names.Any(n =>
        {
            var loose = PathCanon.Loose(n);
            return (Path.GetFileNameWithoutExtension(loose) == wanted || loose.StartsWith(full + ".", StringComparison.Ordinal))
                && !Companions.Contains(Path.GetExtension(loose));
        });
    }

    /// <summary>Ключ файла без расширения: FILE может называть «CDImage.wav», а рядом лежит «CDImage.flac».</summary>
    public static string Bare(string key) => PathCanon.Loose(Path.Combine(Path.GetDirectoryName(key) ?? "", Path.GetFileNameWithoutExtension(key)));

    /// <summary>Файлы, которые называет лист, — и в отброшенных разбором треках. Только подсказка «где искать» или отказ.</summary>
    public static HashSet<string> References(byte[] data, string path, PathCanon canon)
    {
        var names = CueSheet.FileNames(CueSheet.Decode(data).Text).Distinct().ToList();
        var files = new HashSet<string>();
        foreach (var name in names)
            if (Candidate(name, path) is { } file) files.Add(Bare(canon.Key(file)));
        if (names.Count <= 1) files.Add(Bare(canon.Key(path)));
        return files;
    }

    private const long ReferenceLimit = 4 << 20; // больше — точно не лист CUE

    /// <summary>null — лист не открыть (занят, нет прав).</summary>
    internal static HashSet<string>? References(string path, PathCanon canon)
    {
        try { return new FileInfo(path).Length > ReferenceLimit ? [] : References(File.ReadAllBytes(path), path, canon); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>Какие листы CUE могут держать файл: его папка, соседние папки и указатель листов медиатеки.</summary>
public sealed class SheetScan
{
    /// <summary>Больше подпапок одной папки подряд не просматривается — дальше по указателю листов.</summary>
    private const int NeighbourLimit = 128;

    private readonly SheetReferences _references;
    private readonly CueSheetIndex? _index;
    private readonly List<string> _roots;

    public SheetScan(CueSheetIndex? index = null, IEnumerable<string>? roots = null)
    {
        _index = index;
        _references = index?.References ?? new SheetReferences();
        var canon = new PathCanon();
        _roots = (roots ?? []).Where(r => !PathCanon.IsRemote(r)).Select(r => canon.Physical(r)).ToList();
    }

    /// <summary>Указатель листов — по диску на эту минуту (<see cref="CueSheetIndex.Refresh"/>).</summary>
    public void Refresh() => _index?.Refresh();

    /// <summary>Папки, чьи листы не узнать, а они могут называть любой файл медиатеки.</summary>
    public IReadOnlyList<string> UnreadableFolders => _index?.UnreadableFolders ?? [];

    /// <summary>
    /// Листы, которые могут называть файл: из его папки, из соседних и по указателю. Разбирает их вызывающий. Лист, который
    /// не открыть, тоже в списке, где бы он ни лежал: проверить по нему нельзя.
    /// </summary>
    public IReadOnlyList<string> Naming(string file, PathCanon canon, FolderListings folders)
    {
        var physical = canon.Physical(file);
        var key = canon.Key(file);
        var bare = CueSheetLinks.Bare(key);
        var folder = Path.GetDirectoryName(physical)!;
        var own = folders[folder]?.Sheets ?? [];
        return own.Concat(Neighbours(folder, folders).SelectMany(n => folders[n]?.Sheets ?? [])).Concat(_index?.Naming(key) ?? [])
            .Where(s => References(s, canon, folders) is not { } files || files.Contains(bare))
            .DistinctBy(s => canon.Key(s)).ToList();
    }

    /// <summary>Что называет лист: между файлами группы помнится, пока не изменился сам лист.</summary>
    internal HashSet<string>? References(string sheet, PathCanon canon, FolderListings folders)
    {
        if (folders.References.TryGetValue(sheet, out var known)) return known;
        return folders.References[sheet] = _references.Get(sheet, canon);
    }

    /// <summary>Подпапки, папки рядом и папки выше до корня медиатеки (файл вне медиатеки — на ступень выше).</summary>
    private IEnumerable<string> Neighbours(string folder, FolderListings folders)
    {
        IEnumerable<string> Children(string of) => folders[of]?.Folders.Take(NeighbourLimit) ?? [];
        foreach (var child in Children(folder)) yield return child;
        var root = _roots.Where(r => FolderPath.Same(r, folder) || FolderPath.Contains(r, folder)).MinBy(r => r.Length);
        var parent = Path.GetDirectoryName(folder);
        if (parent == null || root != null && FolderPath.Same(root, folder)) yield break;
        if (Path.GetDirectoryName(parent) != null)
            foreach (var beside in Children(parent)) if (beside != folder) yield return beside;
        yield return parent;
        while (root != null && !FolderPath.Same(root, parent) && FolderPath.Contains(root, parent) && Path.GetDirectoryName(parent) is { } up)
            yield return parent = up;
    }
}

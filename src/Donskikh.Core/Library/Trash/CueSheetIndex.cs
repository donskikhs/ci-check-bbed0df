using System.Collections.Concurrent;
using System.IO.Enumeration;

namespace Donskikh.Core.Library;

/// <summary>Что называют листы CUE; перечитывается, когда лист изменился. Потокобезопасен.</summary>
internal sealed class SheetReferences
{
    private readonly ConcurrentDictionary<string, (FileIdentity Identity, HashSet<string> Files)> _known = new(StringComparer.Ordinal);

    /// <summary>null — лист есть, но не читается. Неизменившийся лист отдаёт тот же самый набор.</summary>
    public HashSet<string>? Get(string sheet, PathCanon canon)
    {
        var identity = FileIdentity.Read(sheet);
        var known = _known.TryGetValue(sheet, out var old) ? old : default;
        if (identity != null && known.Files != null && known.Identity == identity && identity.Value.IsSettled) return known.Files;
        if (CueSheetLinks.References(sheet, canon) is not { } files) return null;
        if (known.Files?.SetEquals(files) == true) files = known.Files;
        if (identity is { } id) _known[sheet] = (id, files);
        return files;
    }
}

/// <summary>
/// Листы CUE папок медиатеки: по файлу — листы, где бы они ни лежали (<c>lists/cd.cue</c> с <c>FILE "../album.wav"</c>).
/// Обход — при показе окна и заново после «Да»; перед каждым файлом — <see cref="Refresh"/>: сверяются время каждой папки и
/// отпечаток каждого листа, перечитывается только изменившееся (W10 №2). Полный обход на каждый файл не нужен: новый,
/// удалённый или переименованный лист меняет время своей папки. Где этому верить нельзя (FAT, exFAT, ссылки, папка менялась
/// только что, в ней есть скрытое) — папка перечисляется каждый раз.
/// Папка или лист, которые не прочитать, могут ссылаться на любой файл: пока они есть, в Корзину не идёт ничего.
/// </summary>
public sealed class CueSheetIndex
{
    private sealed class Folder(string path, Folder? parent, bool reliable, IReadOnlyList<string> links)
    {
        public string Path { get; } = path;
        public Folder? Parent { get; } = parent;
        /// <summary>Время папки на этом томе меняется вместе с её содержимым.</summary>
        public bool Reliable { get; } = reliable;
        /// <summary>Куда ведут ссылки на пути к этой папке: второй раз туда не заходим (кольцо).</summary>
        public IReadOnlyList<string> Links { get; } = links;
        public FileIdentity? Stamp;
        /// <summary>Пока отпечаток тот же, папку можно не перечислять.</summary>
        public bool Settled;
        public bool Unreadable;
        public HashSet<string> Children = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>?> Sheets = new(StringComparer.Ordinal);
    }

    private static readonly HashSet<string> ReliableFormats = new(StringComparer.OrdinalIgnoreCase)
        { "NTFS", "ReFS", "apfs", "hfs", "ext2", "ext3", "ext4", "ext2/ext3", "btrfs", "xfs" };

    private static readonly ParallelOptions Workers = new() { MaxDegreeOfParallelism = 8 };

    private readonly List<string> _roots;
    private readonly ExcludedFolders _excluded;
    private readonly Dictionary<string, Folder> _folders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenRoots = new(StringComparer.Ordinal);
    private Dictionary<string, List<string>> _byFile = [];
    private List<string> _unreadableSheets = [];

    internal SheetReferences References { get; } = new();

    /// <summary>Папки, которые не прочитать: какие там листы — неизвестно.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> WarnedFolders = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> UnreadableFolders { get; private set; } = [];

    private CueSheetIndex(IEnumerable<string> roots, IReadOnlyCollection<string> excluded)
    {
        _roots = roots.Where(r => !PathCanon.IsRemote(r)).Distinct().ToList();
        _excluded = new ExcludedFolders(excluded);
    }

    /// <summary>Листы, которые могут называть файл; лист, который не открыть, — для любого файла.</summary>
    public IEnumerable<string> Naming(string key) => _byFile.GetValueOrDefault(CueSheetLinks.Bare(key), []).Concat(_unreadableSheets);

    /// <summary>
    /// Обход папок медиатеки (кроме сетевых и исключённых). Читает диск — не в потоке окна. Корня, которого нет (диск не
    /// подключён), обход не ждёт: его файлов на месте тоже нет.
    /// </summary>
    public static CueSheetIndex Build(IEnumerable<string> roots, IReadOnlyCollection<string> excluded, CancellationToken ct = default)
    {
        var index = new CueSheetIndex(roots, excluded);
        index.Pass(ct);
        return index;
    }

    /// <summary>
    /// Привести к тому, что на диске сейчас. Повторяется, пока проход не подтвердит предыдущий: лист, переехавший во время
    /// прохода из ещё не проверенной папки в уже проверенную, иначе остался бы незамеченным.
    /// </summary>
    public void Refresh(CancellationToken ct = default)
    {
        for (var pass = 0; pass < 6; pass++)
            if (!Pass(ct)) return;
        UnreadableFolders = [.. UnreadableFolders, .. _roots]; // всё время меняется — решать не по чему
    }

    /// <returns>Что-то изменилось.</returns>
    private bool Pass(CancellationToken ct)
    {
        var changed = false;
        var lost = new List<string>();
        foreach (var root in _roots.Where(r => !_folders.ContainsKey(r) && !Excluded(r)))
        {
            if (Directory.Exists(root)) changed |= Walk(root, null, IsReliable(root), [], ct);
            // Корень был, а теперь вместе с ним нет и папки выше — отключили диск, а не удалили листы.
            else if (_seenRoots.Contains(root) && !(Path.GetDirectoryName(root) is { } up && LibraryImporter.CanList(up))) lost.Add(root);
        }

        var folders = _folders.Values.OrderBy(f => f.Path.Length).ToArray(); // сначала верхние: они удаляют и находят нижние
        var stamps = new FileIdentity?[folders.Length];
        Parallel.For(0, folders.Length, Workers, i => stamps[i] = folders[i].Settled ? FileIdentity.ReadFolder(folders[i].Path) : null);
        for (var i = 0; i < folders.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var folder = folders[i];
            if (folder.Settled && stamps[i] is { } stamp && stamp == folder.Stamp) continue;
            if (_folders.TryGetValue(folder.Path, out var current) && ReferenceEquals(current, folder)) changed |= List(folder, ct);
        }

        var sheets = _folders.Values.SelectMany(f => f.Sheets.Keys.Select(s => (Folder: f, Sheet: s))).ToArray();
        var files = new HashSet<string>?[sheets.Length];
        Parallel.For(0, sheets.Length, Workers, () => new PathCanon(), (i, _, canon) => { files[i] = References.Get(sheets[i].Sheet, canon); return canon; }, _ => { });
        ct.ThrowIfCancellationRequested();
        for (var i = 0; i < sheets.Length; i++)
        {
            var (folder, sheet) = sheets[i];
            if (ReferenceEquals(folder.Sheets[sheet], files[i])) continue;
            folder.Sheets[sheet] = files[i];
            changed = true;
        }

        UnreadableFolders = [.. lost, .. _folders.Values.Where(f => f.Unreadable).Select(f => f.Path)];
        if (!changed) return false;
        _byFile = [];
        _unreadableSheets = [];
        foreach (var (sheet, named) in _folders.Values.SelectMany(f => f.Sheets))
        {
            if (named == null) { _unreadableSheets.Add(sheet); continue; }
            foreach (var file in named)
                if (_byFile.TryGetValue(file, out var list)) list.Add(sheet); else _byFile[file] = [sheet];
        }
        return true;
    }

    private bool Walk(string path, Folder? parent, bool reliable, IReadOnlyList<string> links, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_folders.ContainsKey(path)) return false;
        var folder = _folders[path] = new Folder(path, parent, reliable, links);
        if (parent == null) _seenRoots.Add(path);
        List(folder, ct);
        return _folders.ContainsKey(path);
    }

    /// <summary>Перечислить одну папку: новые подпапки обходятся, исчезнувшие забываются. true — содержимое изменилось.</summary>
    private bool List(Folder folder, CancellationToken ct)
    {
        var stamp = FileIdentity.ReadFolder(folder.Path); // до перечисления: появившееся после него изменит время
        var changed = false;
        if (folder.Stamp is { } old && stamp is { } now && (old.Volume, old.Id) != (now.Volume, now.Id))
        {
            Forget(folder); // под тем же именем другая папка
            changed = true;
        }
        var children = new Dictionary<string, bool>(StringComparer.Ordinal);
        var sheets = new HashSet<string>(StringComparer.Ordinal);
        var hidden = false;
        try
        {
            var entries = new FileSystemEnumerable<(string Path, FileAttributes Attributes)>(folder.Path,
                (ref FileSystemEntry e) => (e.ToFullPath(), e.Attributes),
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => e.IsDirectory || Path.GetExtension(e.FileName).Equals(".cue", StringComparison.OrdinalIgnoreCase),
            };
            foreach (var (path, attributes) in entries)
            {
                // Скрытое плеер в папках не видит; перестанет быть скрытым — время папки не изменится.
                if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) { hidden = true; continue; }
                if (Excluded(path)) continue;
                if ((attributes & FileAttributes.Directory) != 0) children[path] = (attributes & FileAttributes.ReparsePoint) != 0;
                else sheets.Add(path);
            }
        }
        catch (DirectoryNotFoundException)
        {
            Remove(folder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Один раз за запуск: указатель строится заново при каждой Корзине, и одна папка без доступа писалась в журнал
            // при каждом удалении (отчёт 9a8ca6).
            if (!folder.Unreadable && WarnedFolders.TryAdd(folder.Path, 0)) AppLog.Warn($"Корзина: папка не прочитана ({folder.Path}): {ex.Message}");
            folder.Settled = false;
            (changed, folder.Unreadable) = (changed || !folder.Unreadable, true);
            return changed;
        }
        changed |= folder.Unreadable;
        folder.Unreadable = false;
        folder.Stamp = stamp;
        folder.Settled = folder.Reliable && !hidden && stamp?.IsSettled == true;

        foreach (var gone in folder.Children.Where(c => !children.ContainsKey(c)).ToList())
        {
            if (_folders.TryGetValue(gone, out var child)) Remove(child);
            changed = true;
        }
        folder.Children = [.. children.Keys];
        foreach (var (path, isLink) in children)
        {
            if (_folders.ContainsKey(path)) continue;
            if (!isLink) { changed |= Walk(path, folder, folder.Reliable, folder.Links, ct); continue; }
            var target = new PathCanon().Physical(path);
            if (!folder.Links.Contains(target)) changed |= Walk(path, folder, reliable: false, [.. folder.Links, target], ct);
        }
        foreach (var gone in folder.Sheets.Keys.Where(s => !sheets.Contains(s)).ToList()) changed |= folder.Sheets.Remove(gone);
        foreach (var sheet in sheets) changed |= folder.Sheets.TryAdd(sheet, null);
        return changed;
    }

    private void Forget(Folder folder)
    {
        foreach (var path in folder.Children)
            if (_folders.TryGetValue(path, out var child)) Remove(child);
        folder.Children = new(StringComparer.Ordinal);
        folder.Sheets.Clear();
    }

    private void Remove(Folder folder)
    {
        Forget(folder);
        _folders.Remove(folder.Path);
        if (folder.Parent != null) folder.Parent.Settled = false; // исчезла раньше, чем это показала папка выше
    }

    /// <summary>Сама исключённая папка или внутри неё (место внутри папки исключено — исключена и она). Соседняя «й» — нет.</summary>
    private bool Excluded(string path) => _excluded.Contains(Path.Combine(path, "?"));

    private static bool IsReliable(string root)
    {
        try { return ReliableFormats.Contains(new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(root)! : root).DriveFormat); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}

using Donskikh.Core.Database;

namespace Donskikh.Core.Library;

/// <param name="Unavailable">Папка не открылась (нет на диске или нет доступа) — это не «в ней нет музыки».</param>
public sealed record ImportResult(int Found, int Added, int Updated, int Failed, bool Unavailable = false);

/// <summary>Итог проверки папок (как <c>lastSummary</c> на Mac).</summary>
public sealed record ScanSummary(int Found, int Added, int Updated, int Moved, int Missing, int Restored,
    int Failed, int Unchanged, int UnavailableFolders, long ElapsedMs, bool FoldersChanged = false)
{
    public string Text
    {
        get
        {
            var parts = new List<string> { Localizer.F("файлов {0}", Found) };
            if (Added > 0) parts.Add(Localizer.F("новых {0}", Added));
            if (Updated > 0) parts.Add(Localizer.F("обновлено {0}", Updated));
            if (Moved > 0) parts.Add(Localizer.F("перемещено {0}", Moved));
            if (Restored > 0) parts.Add(Localizer.F("вернулись {0}", Restored));
            if (Missing > 0) parts.Add(Localizer.F("пропали {0}", Missing));
            if (Failed > 0) parts.Add(Localizer.F("не прочитано {0}", Failed));
            if (UnavailableFolders > 0) parts.Add(Localizer.F("недоступных папок {0}", UnavailableFolders));
            return string.Join(", ", parts);
        }
    }
}

/// <summary>
/// Импорт и проверка папок, как <c>LibraryImportService</c> на Mac: обход диска, сверка с базой
/// (<see cref="LibrarySyncPlanner"/>), чтение тегов только новых и изменённых файлов, перемещённые
/// файлы сохраняют избранное, историю и плейлисты, пропавшие помечаются «отсутствует».
/// Папка, которая сейчас недоступна (отключён диск), треки не теряет.
/// </summary>
public sealed class LibraryImporter(LibraryDatabase db)
{
    /// <summary>Предупреждения CUE, уже записанные в журнал за этот запуск: папки проверяются снова и снова.</summary>
    private static readonly HashSet<(string Folder, string Warning)> LoggedCue = [];

    private readonly LibraryRepository _repo = new(db);

    /// <summary>
    /// Отдельные файлы (перетащили из Проводника, открыли двойным щелчком) — как на Mac: трек добавляется в медиатеку
    /// (в папку медиатеки, если файл лежит в ней, иначе — сам по себе), уже известный — находится по пути.
    /// Возвращает id треков в том же порядке (неподдерживаемые и нечитаемые — пропускаются).
    /// </summary>
    public IReadOnlyList<long> ImportFiles(IEnumerable<string> paths)
    {
        var folders = _repo.Folders();
        var excluded = new ExcludedFolders(_repo.ExcludedPaths());
        var now = LibraryRepository.Now();
        var ids = new List<long>();
        foreach (var raw in paths)
        {
            var path = Path.GetFullPath(raw);
            if (!AudioFormats.IsSupported(path) || !File.Exists(path) || AudioFormats.IsTypeScriptSource(path)) continue;
            _repo.Unhide([path]); // явное добавление возвращает убранный вручную
            if (_repo.TrackIdByPath(path) is { } known) { ids.Add(known); continue; }
            try
            {
                // Файл из исключённой подпапки — сам по себе, без папки: иначе следующая проверка папки
                // не нашла бы его (исключённое не обходится) и отметила бы «нет файла» (аудит 01.12).
                var owner = excluded.Contains(path) ? null : FolderPath.Owner(folders, f => f.Path, path)?.Id;
                _repo.UpsertTrack(MetadataReader.Read(path, owner, now));
                if (_repo.TrackIdByPath(path) is { } id) ids.Add(id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"Файл не добавлен: {Path.GetFileName(path)}: {ex.Message}");
            }
        }
        return ids;
    }

    /// <summary>Трек CUE (или сам образ), чей CUE сейчас не прочитать: такие записи проверка не трогает.</summary>
    private static bool IsHeld(string path, HashSet<string> held)
    {
        var media = CueImport.MediaOf(path);
        // Другая форма букв — тот же образ, только если отдельного файла с таким именем нет.
        return held.Contains(media) || held.Any(h => FolderPath.Same(h, media)) && !FolderPath.HasOwnEntry(media);
    }

    /// <summary>Добавляет папку в медиатеку и проверяет её.</summary>
    public ImportResult ImportFolder(string folder, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var path = FolderPath.Stored(Path.GetFullPath(folder));
        // Эта же папка, записанная прежней версией другой формой букв (и потому недоступная), — исправляется, а не двоится.
        var same = _repo.Folders().Where(f => FolderPath.Same(f.Path, path)).ToList();
        var ghost = same is [var only] && only.Path != path && !Directory.Exists(only.Path) ? only : null;
        try { if (ghost != null) _repo.RelocateFolder(ghost.Id, path); }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { AppLog.Warn($"Прежняя запись папки оставлена: {ex.Message}"); ghost = null; }
        var id = ghost?.Id ?? _repo.AddFolder(path);
        var s = Scan([id], progress, ct);
        return new ImportResult(s.Found, s.Added, s.Updated, s.Failed, s.UnavailableFolders > 0);
    }

    /// <summary>Папки, записанные прежними версиями не теми знаками, что на диске («Й» с Mac), получают настоящий путь.</summary>
    private bool RepairSpelling()
    {
        var repaired = false;
        // Имя из одних латинских знаков иначе записать нельзя; сетевые пути не трогаем: отключённый сервер отвечает минутами.
        // Верхние — раньше: вложенные переезжают вместе с ними, поэтому путь каждой перечитывается.
        foreach (var id in _repo.Folders().Where(f => !f.Path.All(char.IsAscii)).OrderBy(f => f.Path.Length).Select(f => f.Id).ToList())
        {
            if (_repo.Folders().FirstOrDefault(x => x.Id == id) is not { } f || NetworkPath.IsNetwork(f.Path) || Directory.Exists(f.Path)) continue;
            if (FolderPath.FindOnDisk(f.Path) is not { } real || real == f.Path) continue;
            try { _repo.RelocateFolder(f.Id, real); repaired = true; AppLog.Info($"Путь папки исправлен по диску: {real}"); }
            catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                // Такая папка или её файлы уже есть отдельными записями — проверка остальных папок из-за этого не срывается.
                AppLog.Warn($"Путь папки не исправлен: {real}: {ex.Message}");
            }
        }
        return repaired;
    }

    /// <summary>Проверяет папки медиатеки (все, если <paramref name="folderIds"/> не задан).</summary>
    public ScanSummary Scan(IReadOnlyCollection<long>? folderIds = null, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var startedAt = LibraryRepository.Now();
        var foldersChanged = RepairSpelling();
        var all = _repo.Folders();
        var targets = all.Where(f => folderIds == null || folderIds.Contains(f.Id)).ToList();
        var excluded = new ExcludedFolders(_repo.ExcludedPaths());

        // Каждый файл принадлежит самой глубокой папке медиатеки, в которой лежит.
        long OwnerOf(string path, long fallback) => FolderPath.Owner(all, f => f.Path, path)?.Id ?? fallback;

        var available = new List<Models.LibraryFolder>();
        int unavailable = 0, skipped = 0;
        var disk = new Dictionary<string, DiskFile>(FolderPath.Comparer);
        var cueEntries = new Dictionary<string, CueImport.Entry>(FolderPath.Comparer);
        var heldMedia = new HashSet<string>(FolderPath.Comparer);
        var seen = new HashSet<string>(FolderPath.Comparer); // все аудиофайлы на диске, в том числе убранные, образы CUE и нечитаемые
        foreach (var folder in targets)
        {
            // Нет папки или нет доступа к ней — это не «все треки пропали» (как на Mac 1.1.8): папка пропускается.
            if (!Directory.Exists(folder.Path) || !CanList(folder.Path)) { unavailable++; foldersChanged |= folder.ScanStatus != "unavailable"; _repo.MarkFolderScanned(folder.Id, "unavailable"); continue; }
            available.Add(folder);
            foldersChanged |= folder.ScanStatus == "unavailable"; // вернулась: слежение и подпись в окне
            var audio = EnumerateAudio(folder.Path, excluded).ToList();
            seen.UnionWith(audio);
            // Образы CUE: треки — виртуальные записи, сам образ целиком в медиатеку не попадает.
            var cue = CueImport.Build(EnumerateCue(folder.Path, excluded), audio, path => OwnerOf(path, folder.Id));
            lock (LoggedCue) foreach (var w in cue.Warnings.Where(w => LoggedCue.Add((folder.Path, w)))) AppLog.Warn($"CUE: {w}");
            heldMedia.UnionWith(cue.HeldMedia);
            foreach (var entry in cue.Entries)
            {
                cueEntries[entry.Disk.Path] = entry;
                disk.TryAdd(entry.Disk.Path, entry.Disk);
            }
            foreach (var path in audio.Where(a => !cue.CoveredMedia.Contains(a)))
            {
                ct.ThrowIfCancellationRequested();
                if (disk.ContainsKey(path)) continue;
                try
                {
                    var info = new FileInfo(path);
                    disk[path] = new DiskFile(path, OwnerOf(path, folder.Id), info.Length, ToUnix(info.LastWriteTimeUtc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Раньше файл пропадал молча.
                    if (skipped++ < 5) AppLog.Warn($"Файл не открывается, пропущен: {path}: {ex.Message}");
                }
            }
        }

        if (skipped > 5) AppLog.Warn($"Файлов, которые не открываются: {skipped}");

        // Убранные вручную проверка не возвращает (Mac 1.1.14, «Удалить из медиатеки» держится).
        var storedAll = _repo.StoredFiles();
        foreach (var path in HiddenOnDisk(_repo.HiddenPaths(), disk.Keys, storedAll.Select(s => s.Path), FolderPath.HasOwnEntry)) disk.Remove(path);
        // Исключённые подпапки проверка не обходит — значит, и «нет файла» там не ставит (аудит 01.12).
        var inScope = storedAll.Where(s => IsInScope(s.Path) && !excluded.Contains(s.Path)
                                           && !(heldMedia.Count > 0 && IsHeld(s.Path, heldMedia))).ToList();
        // Трек соседней папки «й» другой формы проверяется вместе с ней, а не помечается здесь «нет файла».
        bool IsInScope(string path) => available.Any(f => FolderPath.ContainsExactly(f.Path, path))
            || available.Any(f => FolderPath.Contains(f.Path, path)) && !all.Any(f => FolderPath.ContainsExactly(f.Path, path)) && !FolderPath.HasOwnEntry(path);
        var inScopeIds = inScope.Select(s => s.Id).ToHashSet();
        var elsewhere = storedAll.Where(s => s.IsMissing && !inScopeIds.Contains(s.Id)).ToList();
        var plan = LibrarySyncPlanner.Plan(inScope, disk.Values.ToList(), elsewhere, seen);

        int added = 0, updated = 0, failed = 0;
        var now = LibraryRepository.Now();
        var mediaTags = new Dictionary<string, Models.Track>(FolderPath.Comparer); // теги образа — один раз на образ
        using (var tx = _repo.BeginTransaction())
        {
            foreach (var move in plan.Moved)
            {
                cueEntries.TryGetValue(move.NewPath, out var moved);
                _repo.MoveTrack(move.TrackId, move.NewPath, move.FolderId, tx, moved?.MediaPath, moved?.CuePath);
            }
            foreach (var id in plan.Restored) _repo.SetMissing(id, false, tx);
            foreach (var (id, modified) in plan.Retouched) _repo.SetFileModified(id, modified, tx);
            foreach (var id in plan.Missing) _repo.SetMissing(id, true, tx);
            for (var i = 0; i < plan.ToRead.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = plan.ToRead[i];
                try
                {
                    Models.Track? track;
                    if (cueEntries.TryGetValue(file.Path, out var entry))
                    {
                        if (!mediaTags.TryGetValue(entry.MediaPath, out var media))
                            mediaTags[entry.MediaPath] = media = MetadataReader.Read(entry.MediaPath, file.FolderId, now);
                        track = CueImport.Metadata(entry, media);
                        if (track == null) { failed++; Note(file, Localizer.T("Трек CUE не найден в файле образа"), tx); continue; }
                    }
                    else
                    {
                        track = MetadataReader.Read(file.Path, file.FolderId, now);
                    }
                    if (_repo.UpsertTrack(track, tx)) added++; else updated++;
                    _repo.ForgetUnreadable(file.Path, tx);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    Note(file, ex.Message, tx);
                }
                progress?.Report(i + 1);
            }
            tx.Commit();
        }

        foreach (var folder in available) _repo.MarkFolderScanned(folder.Id, failed == 0 ? "done" : "partial");
        var summary = new ScanSummary(disk.Count, added, updated, plan.Moved.Count, plan.Missing.Count,
            plan.Restored.Count, failed, plan.UnchangedCount, unavailable, watch.ElapsedMilliseconds, foldersChanged);
        _repo.RecordScan(targets.Count == 1 ? targets[0].Id : null, startedAt, summary.Found, added, updated, failed,
            unavailable > 0 ? "partial" : "done");
        return summary;
    }

    /// <summary>
    /// Файлы на диске, убранные вручную. Записанный другой формой букв считается убранным, только если он один такой,
    /// файла с записанным именем нет и этого файла нет в медиатеке: соседний «й» другой формы никто не убирал.
    /// </summary>
    internal static List<string> HiddenOnDisk(IReadOnlySet<string> hidden, IReadOnlyCollection<string> disk, IEnumerable<string> stored, Func<string, bool> hasOwnEntry)
    {
        if (hidden.Count == 0) return [];
        var result = disk.Where(hidden.Contains).ToList();
        var exact = result.ToHashSet(FolderPath.Comparer);
        var other = hidden.Where(h => !exact.Contains(h) && !h.All(char.IsAscii)).GroupBy(FolderPath.Normalized, FolderPath.Comparer)
            .ToDictionary(g => g.Key, g => g.ToList(), FolderPath.Comparer);
        if (other.Count == 0) return result;
        var known = stored.ToHashSet(FolderPath.Comparer);
        result.AddRange(disk.Where(p => !p.All(char.IsAscii)).GroupBy(FolderPath.Normalized, FolderPath.Comparer)
            .Where(g => g.Count() == 1 && !known.Contains(g.First()) && other.TryGetValue(g.Key, out var names) && !names.Any(hasOwnEntry))
            .Select(g => g.First()));
        return result;
    }

    /// <summary>Нечитаемый файл — в список «Нечитаемые файлы» (окно после проверки папок, как на Mac).</summary>
    private void Note(DiskFile file, string reason, Microsoft.Data.Sqlite.SqliteTransaction tx)
    {
        try { _repo.NoteUnreadable(file.Path, file.FileSize, file.FileModified, reason, tx); }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { AppLog.Warn($"Нечитаемый файл не записан: {ex.Message}"); }
    }

    private static double ToUnix(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>Файлы CUE папки и подпапок.</summary>
    public static IEnumerable<string> EnumerateCue(string folder, ExcludedFolders? excluded = null) =>
        Directory.EnumerateFiles(folder, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        })
        .Where(p => string.Equals(Path.GetExtension(p), ".cue", StringComparison.OrdinalIgnoreCase))
        .Where(p => excluded == null || !excluded.Contains(p))
        .Order(StringComparer.OrdinalIgnoreCase);

    /// <summary>Аудиофайлы папки и подпапок; скрытые/системные, недоступные и исключённые папки пропускаются.</summary>
    /// <summary>Папку можно прочитать (без доступа обход тихо вернул бы пустой список).</summary>
    public static bool CanList(string folder)
    {
        try
        {
            using var e = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            e.MoveNext();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return false; }
    }

    /// <summary>Копия, в которую плеер сейчас пишет теги (<c>TagWriter</c>, <c>SeratoTags</c>): через миг она заменит файл.</summary>
    internal static bool IsOwnTemporary(string path) => Path.GetFileName(path).StartsWith(".donskikh-", StringComparison.Ordinal);

    public static IEnumerable<string> EnumerateAudio(string folder, ExcludedFolders? excluded = null) =>
        Directory.EnumerateFiles(folder, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        })
        .Where(p => AudioFormats.IsSupported(p) && !IsOwnTemporary(p))
        .Where(p => excluded == null || !excluded.Contains(p))
        .Where(p => !AudioFormats.IsTypeScriptSource(p))
        .Order(StringComparer.OrdinalIgnoreCase);
}

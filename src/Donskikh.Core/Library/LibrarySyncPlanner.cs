namespace Donskikh.Core.Library;

/// <summary>
/// Файл, найденный на диске при проверке папки. <paramref name="LegacyModified"/> — у треков CUE: как дату записывала
/// прежняя версия (позднейшая из дат образа и CUE), чтобы узнать неизменённые записи старой базы (W6, 14.12).
/// </summary>
public sealed record DiskFile(string Path, long FolderId, long FileSize, double? FileModified, double? LegacyModified = null);

/// <summary>Трек, уже записанный в базе: только то, что нужно для сверки с диском.</summary>
public sealed record StoredFile(long Id, string Path, long? FolderId, long FileSize, double? FileModified, bool IsMissing)
{
    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>Что сделать с медиатекой после проверки папок.</summary>
public sealed class LibrarySyncPlan
{
    public sealed record Move(long TrackId, string NewPath, long FolderId);

    /// <summary>Новые или изменённые файлы: прочитать теги и записать.</summary>
    public List<DiskFile> ToRead { get; } = [];
    /// <summary>Файл найден по новому пути — переносим запись, сохраняя избранное, историю и плейлисты.</summary>
    public List<Move> Moved { get; } = [];
    /// <summary>Файлы снова на месте после пометки «отсутствует».</summary>
    public List<long> Restored { get; } = [];
    /// <summary>Файлов больше нет на диске — помечаем «отсутствует» (записи не удаляются).</summary>
    public List<long> Missing { get; } = [];
    /// <summary>Файлы на месте и не менялись.</summary>
    public int UnchangedCount { get; set; }
    /// <summary>Не менялись, но дата в базе записана по-старому — переписать дату, ничего не перечитывая.</summary>
    public List<(long TrackId, double? FileModified)> Retouched { get; } = [];
}

/// <summary>
/// Сверяет содержимое папок на диске с базой — перенос <c>LibrarySyncPlanner.swift</c> 1:1.
/// Чистая функция: без доступа к диску и базе.
/// Перемещение: новый файл совпадает по размеру с пропавшим треком и при этом совпадает имя файла
/// или дата изменения (переименование сохраняет дату, перенос в другую папку — имя).
/// </summary>
public static class LibrarySyncPlanner
{
    /// <summary>Допуск при сравнении дат изменения (файловые системы хранят их с разной точностью).</summary>
    public const double DateTolerance = 1;

    /// <param name="seen">Все аудиофайлы на диске, включая не вошедшие в <paramref name="disk"/> (образы CUE, убранные, занятые).</param>
    public static LibrarySyncPlan Plan(IReadOnlyList<StoredFile> stored, IReadOnlyList<DiskFile> disk,
        IReadOnlyList<StoredFile>? missingElsewhere = null, IReadOnlySet<string>? seen = null)
    {
        var plan = new LibrarySyncPlan();
        var storedByPath = new Dictionary<string, StoredFile>(FolderPath.Comparer);
        foreach (var s in stored) storedByPath.TryAdd(s.Path, s);
        var diskPaths = new HashSet<string>(disk.Select(d => d.Path), FolderPath.Comparer);

        var newFiles = new List<DiskFile>();
        foreach (var file in disk)
        {
            if (!storedByPath.TryGetValue(file.Path, out var known)) { newFiles.Add(file); continue; }
            if (known.FileSize == file.FileSize && DatesMatch(known.FileModified, file.FileModified))
            {
                plan.UnchangedCount++;
                if (known.IsMissing) plan.Restored.Add(known.Id);
            }
            else if (known.FileSize == file.FileSize && IsLegacyMatch(known, file))
            {
                plan.UnchangedCount++;
                plan.Retouched.Add((known.Id, file.FileModified));
                if (known.IsMissing) plan.Restored.Add(known.Id);
            }
            else
            {
                plan.ToRead.Add(file);
            }
        }

        // Пропавшие треки проверенных папок + уже отсутствующие из других мест. Треки CUE в поиске
        // перемещений не участвуют: у них размер и дата образа, и образ иначе «нашёлся» бы как переехавший трек.
        var candidates = stored.Where(s => !diskPaths.Contains(s.Path) && seen?.Contains(s.Path) != true && !CueImport.IsVirtualPath(s.Path)).ToList();
        var storedIds = stored.Select(s => s.Id).ToHashSet();
        if (missingElsewhere != null)
            candidates.AddRange(missingElsewhere.Where(m => !storedIds.Contains(m.Id) && !CueImport.IsVirtualPath(m.Path)));

        // Треки CUE ищутся среди треков CUE: то же имя образа с номером трека и тот же размер образа
        // (папку с альбомом перенесли или переименовали — записи, оценки и история сохраняются, как на Mac 1.1.8).
        var cueCandidates = stored.Where(s => !diskPaths.Contains(s.Path) && CueImport.IsVirtualPath(s.Path)).ToList();
        if (missingElsewhere != null)
            cueCandidates.AddRange(missingElsewhere.Where(m => !storedIds.Contains(m.Id) && CueImport.IsVirtualPath(m.Path)));

        // Тот же путь, записанный другой формой букв («Й» с Mac двумя знаками): это та же запись, а не новый файл, — но только
        // когда одна запись и один файл. Размер и дата при этом не важны: по прежнему написанию файла нет, другого кандидата
        // нет, а изменившийся файл на своём месте и при обычной проверке остаётся той же записью (теги перечитываются).
        // Файл с прежним написанием есть (хотя бы образ CUE или занятый) или подходят двое — это разные файлы рядом (W10 №9).
        var respelled = newFiles.Count == 0 ? [] : Respelled(stored, diskPaths, seen);

        var matched = new HashSet<long>(respelled.Values.Select(s => s.Id));
        // Прежнее имя буква в букву — раньше похожего имени и даты: иначе «й» одной формы забирал бы запись соседнего «й» другой.
        var byName = candidates.Concat(cueCandidates).ToLookup(c => c.FileName, FolderPath.Comparer);
        var sameName = new Dictionary<string, StoredFile>(FolderPath.Comparer);
        foreach (var file in newFiles.Where(f => !respelled.ContainsKey(f.Path)))
            if (byName[Path.GetFileName(file.Path)].FirstOrDefault(c => !matched.Contains(c.Id) && c.FileSize == file.FileSize) is { } named)
            {
                matched.Add(named.Id);
                sameName[file.Path] = named;
            }

        foreach (var file in newFiles)
        {
            if (respelled.TryGetValue(file.Path, out var same))
            {
                plan.Moved.Add(new LibrarySyncPlan.Move(same.Id, file.Path, file.FolderId));
                if (same.FileSize == file.FileSize && IsLegacyMatch(same, file)) plan.Retouched.Add((same.Id, file.FileModified));
                else if (same.FileSize != file.FileSize || !DatesMatch(same.FileModified, file.FileModified)) plan.ToRead.Add(file);
                continue;
            }
            if (CueImport.IsVirtualPath(file.Path))
            {
                var cueName = Path.GetFileName(file.Path);
                var cueMatch = sameName.GetValueOrDefault(file.Path) ?? cueCandidates.FirstOrDefault(c => !matched.Contains(c.Id) && c.FileSize == file.FileSize &&
                    FolderPath.Same(c.FileName, cueName));
                if (cueMatch != null)
                {
                    matched.Add(cueMatch.Id);
                    plan.Moved.Add(new LibrarySyncPlan.Move(cueMatch.Id, file.Path, file.FolderId));
                    if (IsLegacyMatch(cueMatch, file)) plan.Retouched.Add((cueMatch.Id, file.FileModified));
                    else if (!DatesMatch(cueMatch.FileModified, file.FileModified)) plan.ToRead.Add(file);
                }
                else plan.ToRead.Add(file);
                continue;
            }
            var name = Path.GetFileName(file.Path);
            var match = sameName.GetValueOrDefault(file.Path) ?? candidates.FirstOrDefault(c =>
                !matched.Contains(c.Id) && c.FileSize == file.FileSize &&
                (FolderPath.Same(c.FileName, name) ||
                 DatesMatch(c.FileModified, file.FileModified, requireBoth: true)));
            if (match != null)
            {
                matched.Add(match.Id);
                plan.Moved.Add(new LibrarySyncPlan.Move(match.Id, file.Path, file.FolderId));
                // Если содержимое тоже поменялось — перечитываем по новому пути.
                if (!DatesMatch(match.FileModified, file.FileModified)) plan.ToRead.Add(file);
            }
            else
            {
                plan.ToRead.Add(file);
            }
        }

        foreach (var track in stored)
            if (!diskPaths.Contains(track.Path) && !matched.Contains(track.Id) && !track.IsMissing)
                plan.Missing.Add(track.Id);
        return plan;
    }

    /// <summary>Новый файл → запись, которая отличается от него только написанием пути; соответствие однозначно с обеих сторон.</summary>
    private static Dictionary<string, StoredFile> Respelled(IReadOnlyList<StoredFile> stored, HashSet<string> diskPaths, IReadOnlySet<string>? seen)
    {
        var result = new Dictionary<string, StoredFile>(FolderPath.Comparer);
        // Путь из одних латинских знаков иначе не записать.
        var gone = stored.Where(s => !diskPaths.Contains(s.Path) && seen?.Contains(CueImport.MediaOf(s.Path)) != true && !s.Path.All(char.IsAscii))
            .GroupBy(s => FolderPath.Normalized(s.Path), FolderPath.Comparer).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First(), FolderPath.Comparer);
        if (gone.Count == 0) return result;
        var known = stored.Select(s => s.Path).ToHashSet(FolderPath.Comparer);
        foreach (var group in diskPaths.Concat(seen ?? new HashSet<string>()).Where(p => !p.All(char.IsAscii)).Distinct(FolderPath.Comparer)
                     .GroupBy(FolderPath.Normalized, FolderPath.Comparer))
            if (group.Count() == 1 && gone.TryGetValue(group.Key, out var record) && diskPaths.Contains(group.First()) && !known.Contains(group.First()))
                result[group.First()] = record;
        return result;
    }

    private static bool IsLegacyMatch(StoredFile known, DiskFile file) =>
        file.LegacyModified != null && !DatesMatch(known.FileModified, file.FileModified) && DatesMatch(known.FileModified, file.LegacyModified);

    /// <summary>
    /// Даты совпадают с допуском. Если какой-то даты нет — совпадение, только если нет обеих,
    /// и никогда при <paramref name="requireBoth"/> (тогда отсутствие даты не подтверждает перемещение).
    /// </summary>
    public static bool DatesMatch(double? a, double? b, bool requireBoth = false)
    {
        if (a is not { } x || b is not { } y) return !requireBoth && a == null && b == null;
        return Math.Abs(x - y) <= DateTolerance;
    }
}

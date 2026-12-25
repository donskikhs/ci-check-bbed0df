using System.Text.Json;
using Donskikh.Core.Library;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

public sealed partial class LibraryRepository
{
    /// <summary>
    /// Папку перенесли (другой диск, другой компьютер) или её путь записан не теми буквами: путь папки и всё, что лежит
    /// в ней, — на новое место одной транзакцией: вложенные папки медиатеки, треки (и вложенных папок, и добавленные сами
    /// по себе), образы и листы CUE, убранные вручную, исключённые, нечитаемые, журналы удаления. Остальное (метки, анализ,
    /// плейлисты, история) сохраняется. На новом месте уже есть такая папка или трек — ничего не меняется, понятная ошибка:
    /// какую из двух записей оставить, решает пользователь (W10 №9). Возвращает число перенесённых треков.
    /// </summary>
    public int RelocateFolder(long folderId, string newPath)
    {
        using var tx = C.BeginTransaction();
        var folders = new List<(long Id, string Path, bool Excluded)>();
        Read("SELECT id, path, is_excluded FROM folders", tx, r => folders.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2) != 0)));
        var old = folders.Where(f => f.Id == folderId && !f.Excluded).Select(f => f.Path).FirstOrDefault()
            ?? throw new InvalidOperationException("Папки нет в медиатеке");
        var target = FolderPath.Stored(Path.GetFullPath(newPath));
        if (string.Equals(old, target, FolderPath.Comparison)) return 0;

        // Пути с другого компьютера сравниваются без учёта регистра и вида разделителей. Другая форма букв — тоже наша папка,
        // если рядом нет второй папки медиатеки, которая отличается только этим: её содержимое не трогаем.
        var hasTwin = folders.Any(f => f.Id != folderId && string.Equals(FolderPath.Normalized(f.Path), FolderPath.Normalized(old), StringComparison.OrdinalIgnoreCase));
        string? Moved(string? path, bool anySpelling = true)
        {
            if (path == null) return null;
            var tail = FolderPath.RestExactly(old, path, StringComparison.OrdinalIgnoreCase)
                ?? (anySpelling && !hasTwin ? FolderPath.Rest(old, path, StringComparison.OrdinalIgnoreCase) : null);
            var rest = tail?.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            return rest is { Length: > 0 } ? Path.Combine([target, .. rest]) : null;
        }

        // ── Папки ──
        var movingFolders = folders.Where(f => f.Id != folderId).Select(f => (f.Id, f.Excluded, New: Moved(f.Path))).Where(f => f.New != null)
            .Select(f => (f.Id, f.Excluded, New: f.New!)).Append((Id: folderId, Excluded: false, New: target)).ToList();
        var movingIds = movingFolders.Select(f => f.Id).ToHashSet();
        var staying = folders.Where(f => !movingIds.Contains(f.Id)).DistinctBy(f => f.Path, FolderPath.Comparer).ToDictionary(f => f.Path, FolderPath.Comparer);
        foreach (var f in movingFolders.ToList())
        {
            if (!staying.TryGetValue(f.New, out var there)) continue;
            // Исключение на новом месте: такое же — одно и то же; саму папку пользователь указал явно (как «Добавить папку»).
            if (there.Excluded && (f.Excluded || f.Id == folderId)) Run("DELETE FROM folders WHERE id = $id", tx, ("$id", there.Id));
            else throw f.Id == folderId ? new InvalidOperationException(Localizer.T("Эта папка уже есть в медиатеке.")) : Occupied(f.New);
        }
        MoveRows("folders", "id", "path", movingFolders.Select(f => ((object)f.Id, f.New)).ToList(), tx);

        // ── Треки ──
        var all = new List<(long Id, long? Folder, string File, string? Media, string? Cue)>();
        Read("SELECT id, folder_id, file_path, media_path, cue_path FROM tracks", tx,
            r => all.Add((r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.GetString(2), Str(r, 3), Str(r, 4))));
        var movingTracks = new List<(long Id, string File)>();
        var paths = new HashSet<string>(FolderPath.Comparer);
        var moved = 0;
        foreach (var t in all)
        {
            var owned = t.Folder is { } owner && movingIds.Contains(owner);
            var (file, media, cue) = (Moved(t.File, owned), Moved(t.Media, owned), Moved(t.Cue, owned));
            if (file != null) movingTracks.Add((t.Id, file)); else paths.Add(t.File);
            if (file == null && media == null && cue == null) continue;
            moved++;
            if (media != null || cue != null)
                Run("UPDATE tracks SET media_path = $m, cue_path = $c WHERE id = $id", tx,
                    ("$m", (object?)(media ?? t.Media) ?? DBNull.Value), ("$c", (object?)(cue ?? t.Cue) ?? DBNull.Value), ("$id", t.Id));
        }
        // Занято — только тем, что остаётся. Две записи одного файла внутри папки (имя меняли регистром) переезжают обе: раньше
        // они тоже были двумя, и отказ «место занято» тут ни о чём не говорит (ревью W13).
        var exact = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, file) in movingTracks)
            if (paths.Contains(file) || !exact.Add(file)) throw Occupied(file);
        MoveRows("tracks", "id", "file_path", movingTracks.Select(t => ((object)t.Id, t.File)).ToList(), tx);

        // ── Списки по пути ──
        // Убранное вручную переезжает; но трек, который есть в медиатеке на этом месте, важнее: иначе проверка папки сочла бы его убранным.
        MoveKeys("hidden_tracks", replace: true);
        foreach (var (_, file) in movingTracks) Run("DELETE FROM hidden_tracks WHERE path = $p", tx, ("$p", file));
        MoveKeys("unreadable_files", replace: true);
        // Незавершённый перенос в Корзину: по прежнему пути файла уже нет, и следующий запуск решил бы, что он в Корзине.
        // Его записи сверяются с треками по путям, поэтому переписываются и они.
        var trash = new List<(string Path, string Rows)>();
        Read("SELECT path, rows FROM win_trash_journal", tx, r => trash.Add((r.GetString(0), r.GetString(1))));
        foreach (var (path, text) in trash)
        {
            List<TrashRow>? was;
            try { was = JsonSerializer.Deserialize<List<TrashRow>>(text); }
            catch (JsonException) { continue; } // не прочитать и при запуске — записи по ней не удалятся
            var now = was?.ConvertAll(r => r with { FilePath = Moved(r.FilePath) ?? r.FilePath, MediaPath = Moved(r.MediaPath) ?? r.MediaPath, CuePath = Moved(r.CuePath) ?? r.CuePath });
            if (now != null && !now.SequenceEqual(was!)) Run("UPDATE win_trash_journal SET rows = $r WHERE path = $p", tx, ("$r", JsonSerializer.Serialize(now)), ("$p", path));
        }
        MoveKeys("win_trash_journal", replace: false);
        var journal = new List<(long Id, string?[] Paths)>();
        Read("SELECT track_id, file_path, cue_path, media_path, scope_root FROM removal_journal", tx,
            r => journal.Add((r.GetInt64(0), [Str(r, 1), Str(r, 2), Str(r, 3), Str(r, 4)])));
        foreach (var (id, was) in journal)
        {
            var now = was.Select(p => p == null ? null : Moved(p) ?? (FolderPath.Stored(p) == old ? target : p)).ToArray();
            if (now.SequenceEqual(was)) continue;
            Run("UPDATE removal_journal SET file_path = $f, cue_path = $c, media_path = $m, scope_root = $s WHERE track_id = $id", tx,
                ("$f", now[0]!), ("$c", (object?)now[1] ?? DBNull.Value), ("$m", (object?)now[2] ?? DBNull.Value), ("$s", (object?)now[3] ?? DBNull.Value), ("$id", id));
        }
        tx.Commit();
        return moved;

        void MoveKeys(string table, bool replace)
        {
            var keys = new List<string>();
            Read($"SELECT path FROM {table}", tx, r => keys.Add(r.GetString(0)));
            var rows = keys.Select(k => (Old: k, New: Moved(k))).Where(k => k.New != null).Select(k => ((object)k.Old, k.New!)).ToList();
            var left = keys.Except(rows.Select(r => (string)r.Item1)).ToHashSet(FolderPath.Comparer);
            foreach (var (_, path) in rows)
            {
                if (!left.Contains(path)) continue;
                if (!replace) throw Occupied(path);
                Run($"DELETE FROM {table} WHERE path = $p" + (OperatingSystem.IsWindows() ? " COLLATE NOCASE" : ""), tx, ("$p", path));
            }
            MoveRows(table, "path", "path", rows, tx);
        }
    }

    private static InvalidOperationException Occupied(string path) => new(Localizer.F(
        "На новом месте в медиатеке уже есть «{0}». Уберите из медиатеки то, что там добавлено, и укажите новое место снова: метки, оценки и плейлисты прежней папки сохранятся.", path));

    /// <summary>
    /// Новые пути строк с уникальным путём. Новый путь одной строки бывает прежним путём другой («A» → «A/B»), поэтому
    /// сначала все получают временные имена.
    /// </summary>
    private void MoveRows(string table, string key, string column, IReadOnlyList<(object Key, string New)> rows, SqliteTransaction tx)
    {
        for (var i = 0; i < rows.Count; i++)
            Run($"UPDATE {table} SET {column} = $n WHERE {key} = $k", tx, ("$n", "\u0001" + i), ("$k", rows[i].Key));
        for (var i = 0; i < rows.Count; i++)
            Run($"UPDATE {table} SET {column} = $n WHERE {column} = $k", tx, ("$n", rows[i].New), ("$k", "\u0001" + i));
    }

    private void Read(string sql, SqliteTransaction tx, Action<SqliteDataReader> row)
    {
        using var cmd = Command(sql, tx);
        using var r = cmd.ExecuteReader();
        while (r.Read()) row(r);
    }
}

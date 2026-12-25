using System.Text.Json;
using Donskikh.Core.Library;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>
/// Корзина: записи по физическому файлу, удаление записей, чьи файлы ушли, и журнал начатых переносов: файл и база не
/// меняются одной операцией, и выключение компьютера между ними оставило бы запись без файла (W10 №3).
/// </summary>
public sealed partial class LibraryRepository
{
    /// <summary><paramref name="previous"/> возвращается как есть, если база с тех пор не менялась: группа файлов читает её один раз.</summary>
    public TrashRowIndex TrashRows(TrashRowIndex? previous = null)
    {
        var token = TrashToken();
        if (previous?.Token == token) return previous;
        var rows = new List<TrashRowIndex.Source>();
        using var cmd = Command("SELECT id, file_path, media_path, cue_path, cue_start, cue_end, folder_id IS NULL FROM tracks");
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new(new TrashRow(r.GetInt64(0), r.GetString(1), Str(r, 2), Str(r, 3), Dbl(r, 4), Dbl(r, 5)), r.GetInt64(6) != 0));
        return new TrashRowIndex(rows, token);
    }

    private string TrashToken() => $"{Scalar("SELECT total_changes()")}/{Scalar("PRAGMA data_version")}";

    /// <summary>Этот файл сейчас уйдёт в Корзину: строка журнала — до переноса.</summary>
    /// <param name="index">Указатель записей остаётся верным: строки журнала его не касаются.</param>
    public void BeginTrash(TrashItem item, TrashRowIndex? index = null)
    {
        var current = index != null && index.Token == TrashToken();
        Run("INSERT OR REPLACE INTO win_trash_journal (path, identity, rows, started_at) VALUES ($p, $i, $r, $t)", null,
            ("$p", item.DiskPath), ("$i", JsonSerializer.Serialize(item.Guards[0].Identity)), ("$r", JsonSerializer.Serialize(item.Rows)), ("$t", Now()));
        if (current) index!.Removed([], TrashToken());
    }

    /// <summary>Перенос закончен: удалить записи ушедшего файла (<paramref name="rows"/>) и строку журнала — одной транзакцией.</summary>
    public IReadOnlyList<long> FinishTrash(string diskPath, IEnumerable<TrashRow> rows, TrashRowIndex? index = null)
    {
        var current = index != null && index.Token == TrashToken();
        var removed = RemoveTrashed(rows, diskPath);
        if (current) index!.Removed(removed, TrashToken());
        return removed;
    }

    /// <summary>
    /// Закончить переносы, оборванные выключением компьютера или аварией. До первой проверки папок: иначе она пометила бы
    /// записи отсутствующими без сверки. Файла нет на месте, а запись прежняя — она отмечается «нет файла», но не удаляется: между
    /// сбоем и запуском человек мог сам переложить файл, и вместе с записью пропали бы метки и оценка (ревью W13). Найдётся —
    /// проверка папок вернёт её. На месте любой файл — запись как была; диск не подключён — до следующего раза.
    /// </summary>
    /// <returns>Сколько записей отмечено.</returns>
    public int RecoverTrash(Func<string, FileIdentity?, TrashPlace>? look = null)
    {
        look ??= TrashJournal.Look;
        try
        {
            var journal = new List<(string Path, string? Identity, string Rows)>();
            using (var cmd = Command("SELECT path, identity, rows FROM win_trash_journal ORDER BY started_at"))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) journal.Add((r.GetString(0), Str(r, 1), r.GetString(2)));
            var count = 0;
            foreach (var (path, identity, text) in journal)
            {
                List<TrashRow> rows = [];
                var place = TrashPlace.Unclear;
                try
                {
                    rows = JsonSerializer.Deserialize<List<TrashRow>>(text) ?? [];
                    place = look(path, identity == null ? null : JsonSerializer.Deserialize<FileIdentity?>(identity));
                }
                catch (JsonException ex) { AppLog.Warn($"Корзина: строка журнала не прочитана ({path}): {ex.Message}"); }
                AppLog.Info($"Корзина: прошлый перенос оборвался ({path}): {place}");
                if (place == TrashPlace.DiskUnavailable) continue;
                using var tx = C.BeginTransaction();
                if (place == TrashPlace.Gone)
                    foreach (var row in rows.DistinctBy(x => x.Id))
                        count += Run("UPDATE tracks SET is_missing = 1 WHERE id = $id AND file_path = $f AND media_path IS $m AND cue_path IS $c", tx,
                            ("$id", row.Id), ("$f", row.FilePath), ("$m", (object?)row.MediaPath ?? DBNull.Value), ("$c", (object?)row.CuePath ?? DBNull.Value));
                Run("DELETE FROM win_trash_journal WHERE path = $p", tx, ("$p", path));
                tx.Commit();
            }
            if (journal.Count > 0) AppLog.Info($"Корзина: строк журнала {journal.Count}, записей «нет файла» {count}");
            return count;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Корзина: оборванный перенос не закончен, попробую при следующем запуске", ex);
            return 0;
        }
    }

    /// <summary>
    /// Удаляет записи, которые сейчас совпадают с подтверждёнными (путь, образ, лист), — сверка и удаление в одной
    /// транзакции. В «Убраны вручную» путь не пишется: файла нет, а вернут из Корзины — проверка папок найдёт его снова.
    /// Возвращает id удалённых.
    /// </summary>
    /// <param name="journal">Строка журнала, которая снимается вместе с записями.</param>
    public IReadOnlyList<long> RemoveTrashed(IEnumerable<TrashRow> rows, string? journal = null)
    {
        var removed = new List<long>();
        using var tx = C.BeginTransaction();
        foreach (var row in rows.DistinctBy(r => r.Id))
        {
            var n = Run("DELETE FROM tracks WHERE id = $id AND file_path = $f AND media_path IS $m AND cue_path IS $c", tx,
                ("$id", row.Id), ("$f", row.FilePath), ("$m", (object?)row.MediaPath ?? DBNull.Value), ("$c", (object?)row.CuePath ?? DBNull.Value));
            if (n > 0) removed.Add(row.Id);
        }
        if (removed.Count > 0) RenumberPlaylists(tx);
        if (journal != null) Run("DELETE FROM win_trash_journal WHERE path = $p", tx, ("$p", journal));
        tx.Commit();
        return removed;
    }
}

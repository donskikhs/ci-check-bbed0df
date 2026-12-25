using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>
/// Повреждённая медиатека при открытии (как Mac 1.1.15: раньше Windows-версия только писала «Не удалось открыть
/// медиатеку» и оставалась пустой). Только при явном повреждении файла (SQLITE_CORRUPT / SQLITE_NOTADB) — временная
/// ошибка (занят, нет доступа, диск) базу не трогает.
/// Порядок: файлы откладываются в <c>Backups</c> как «damaged» → данные спасаются <c>VACUUM INTO</c> → если не вышло —
/// последняя исправная копия → если нет и её — новая пустая медиатека (повреждённая остаётся в <c>Backups</c>).
/// </summary>
public static class LibraryRecovery
{
    public const string DamagedKind = "damaged";
    public enum Outcome { Salvaged, FromBackup, Fresh }

    /// <summary>Ошибка — именно повреждение файла базы, а не временная.</summary>
    public static bool IsCorruption(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is SqliteException { SqliteErrorCode: 11 or 26 }) return true; // SQLITE_CORRUPT, SQLITE_NOTADB
        return false;
    }

    /// <summary>Восстановить медиатеку на месте <paramref name="libraryPath"/>; источник — путь спасённого или копии.</summary>
    public static (Outcome Outcome, string? Source) Recover(string libraryPath, DateTime? now = null)
    {
        SqliteConnection.ClearAllPools();
        var dir = LibraryBackup.DirectoryFor(libraryPath);
        Directory.CreateDirectory(dir);
        var stamp = (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var damaged = Path.Combine(dir, $"library-{stamp}-{DamagedKind}.sqlite");
        for (var i = 2; File.Exists(damaged); i++) damaged = Path.Combine(dir, $"library-{stamp}-{DamagedKind}-{i}.sqlite");
        SetAside(libraryPath, damaged);
        AppLog.Warn($"Медиатека повреждена — отложена в {Path.GetFileName(damaged)}");
        LibraryBackup.PruneKind(dir, DamagedKind, 2);

        var salvage = libraryPath + ".salvage";
        try
        {
            if (File.Exists(salvage)) File.Delete(salvage);
            try
            {
                using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = damaged, Pooling = false }.ToString());
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA trusted_schema = OFF";
                cmd.ExecuteNonQuery();
                cmd.CommandText = "VACUUM INTO $target";
                cmd.Parameters.AddWithValue("$target", salvage);
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException ex)
            {
                // VACUUM INTO копирует и индексы: одна испорченная страница индекса — и не переносится ничего (аудит
                // 08.12). Тогда строки переносятся по таблицам, в обход индексов, в новую медиатеку.
                AppLog.Warn($"VACUUM INTO не прошёл ({ex.Message}) — перенос строк по таблицам");
                SqliteConnection.ClearAllPools();
                try { File.Delete(salvage); } catch (Exception) { }
                CopyRows(damaged, salvage);
            }
            SqliteConnection.ClearAllPools();
            RemoveUniqueDuplicates(salvage);
            LibraryBackup.Verify(salvage);
            File.Move(salvage, libraryPath);
            AppLog.Info("Медиатека спасена из повреждённого файла (VACUUM INTO)");
            return (Outcome.Salvaged, damaged);
        }
        catch (Exception ex)
        {
            // Любая ошибка (в том числе нет доступа к файлу) — к копиям; исключение отсюда оставило бы человека без
            // медиатеки, а следующий запуск молча начал бы пустую (аудит 08.12).
            AppLog.Warn($"Спасти данные не удалось: {ex.Message}");
            SqliteConnection.ClearAllPools();
            try { File.Delete(salvage); } catch (Exception) { }
        }

        foreach (var backup in LibraryBackup.List(dir).Where(b => b.Kind != DamagedKind && !RawCopy.IsMatch(Path.GetFileName(b.Path))))
        {
            try
            {
                LibraryBackup.Verify(backup.Path);
                File.Copy(backup.Path, libraryPath);
                AppLog.Info($"Медиатека восстановлена из копии {Path.GetFileName(backup.Path)}");
                return (Outcome.FromBackup, backup.Path);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Копия {Path.GetFileName(backup.Path)} не подходит: {ex.Message}");
                try { if (File.Exists(libraryPath)) File.Delete(libraryPath); } catch (Exception) { }
            }
        }
        AppLog.Warn("Исправных копий нет — начата новая медиатека (повреждённая сохранена в Backups)");
        return (Outcome.Fresh, null);
    }

    /// <summary>
    /// Новая медиатека со схемой этой версии, в неё — строки каждой таблицы повреждённой (<c>NOT INDEXED</c>: чтение
    /// по самой таблице, не по индексу; общие столбцы). Таблица не читается — пропускается; не прочитались треки —
    /// спасать нечего (исключение, дальше копии).
    /// </summary>
    private static void CopyRows(string damaged, string target)
    {
        new LibraryDatabase(target).Dispose(); // схема и миграции этой версии
        SqliteConnection.ClearAllPools();
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA trusted_schema = OFF; PRAGMA foreign_keys = OFF; ATTACH DATABASE $old AS old";
        cmd.Parameters.AddWithValue("$old", damaged);
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        static string Q(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
        List<string> Read(string sql, string? arg = null)
        {
            using var q = c.CreateCommand();
            q.CommandText = sql;
            if (arg != null) q.Parameters.AddWithValue("$a", arg);
            var list = new List<string>();
            using var r = q.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }
        var tables = Read("SELECT name FROM main.sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\'");
        var copied = 0;
        foreach (var table in tables)
        {
            try
            {
                var columns = Read("SELECT name FROM main.pragma_table_info($a)", table)
                    .Intersect(Read("SELECT name FROM old.pragma_table_info($a)", table)).ToList();
                if (columns.Count == 0) continue;
                var list = string.Join(", ", columns.Select(Q));
                using var tx = c.BeginTransaction();
                using (var del = c.CreateCommand()) { del.Transaction = tx; del.CommandText = $"DELETE FROM main.{Q(table)}"; del.ExecuteNonQuery(); }
                using (var ins = c.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = $"INSERT OR IGNORE INTO main.{Q(table)} ({list}) SELECT {list} FROM old.{Q(table)} NOT INDEXED";
                    copied += ins.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch (SqliteException ex)
            {
                if (table == "tracks") throw;
                AppLog.Warn($"Таблица {table} не прочиталась при спасении: {ex.Message}");
            }
        }
        // Всё — в сам файл (без -wal рядом): дальше он переезжает на место медиатеки один.
        cmd.CommandText = "DETACH DATABASE old; PRAGMA journal_mode = DELETE";
        cmd.ExecuteNonQuery();
        AppLog.Warn($"Медиатека: перенесено строк по таблицам — {copied}");
    }

    /// <summary>«Сырые» копии (<c>…-raw.sqlite</c>, <c>…-raw-2.sqlite</c>) — не для восстановления.</summary>
    private static readonly System.Text.RegularExpressions.Regex RawCopy = new(@"-raw(-\d+)?\.sqlite$");

    /// <summary>
    /// Основной файл и его -wal/-shm — в копии вместе или никак: не переехавший -wal рядом с новой медиатекой SQLite
    /// применил бы к ней (аудит 08.12). Не вышло — всё возвращается на место, исключение наружу (файлы целы).
    /// </summary>
    private static void SetAside(string libraryPath, string damaged)
    {
        var moved = new List<(string From, string To)>();
        try
        {
            File.Move(libraryPath, damaged);
            moved.Add((libraryPath, damaged));
            foreach (var side in new[] { "-wal", "-shm" })
            {
                if (!File.Exists(libraryPath + side)) continue;
                File.Move(libraryPath + side, damaged + side, overwrite: true);
                moved.Add((libraryPath + side, damaged + side));
            }
        }
        catch (Exception)
        {
            for (var i = moved.Count - 1; i >= 0; i--)
                try { File.Move(moved[i].To, moved[i].From); } catch (Exception) { }
            throw;
        }
    }

    /// <summary>
    /// Как Mac <c>removeUniqueDuplicates</c>: VACUUM INTO переносит и строки, которые сломанный уникальный индекс
    /// пропустил дважды, — тогда проверка спасённого не проходит и терялись бы все изменения после копии. Если
    /// пересборка индексов не идёт, из каждой группы дублей остаётся первая строка (меньший rowid).
    /// </summary>
    internal static void RemoveUniqueDuplicates(string path)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA trusted_schema = OFF";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "REINDEX";
        try { cmd.ExecuteNonQuery(); return; }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { } // SQLITE_CONSTRAINT — дубли
        cmd.CommandText = "PRAGMA foreign_keys = ON"; // связанные строки дублей уходят каскадом, как на Mac
        cmd.ExecuteNonQuery();
        static string Q(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
        var tables = new List<string>();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\'";
        using (var r = cmd.ExecuteReader()) while (r.Read()) tables.Add(r.GetString(0));
        var removed = 0;
        foreach (var table in tables)
        {
            var unique = new List<string>();
            using (var list = c.CreateCommand())
            {
                list.CommandText = "SELECT name FROM pragma_index_list($t) WHERE \"unique\" = 1";
                list.Parameters.AddWithValue("$t", table);
                using var r = list.ExecuteReader();
                while (r.Read()) unique.Add(r.GetString(0));
            }
            foreach (var index in unique)
            {
                var columns = new List<string>();
                using (var info = c.CreateCommand())
                {
                    info.CommandText = "SELECT name FROM pragma_index_info($i)";
                    info.Parameters.AddWithValue("$i", index);
                    using var r = info.ExecuteReader();
                    while (r.Read()) columns.Add(r.IsDBNull(0) ? "" : r.GetString(0));
                }
                if (columns.Count == 0 || columns.Any(x => x.Length == 0)) continue; // индекс по выражению — решит REINDEX
                var all = string.Join(", ", columns.Select(Q));
                var notNull = string.Join(" AND ", columns.Select(x => Q(x) + " IS NOT NULL"));
                using var delete = c.CreateCommand();
                delete.CommandText = $"DELETE FROM {Q(table)} WHERE {notNull} AND rowid NOT IN (SELECT MIN(rowid) FROM {Q(table)} WHERE {notNull} GROUP BY {all})";
                try { removed += delete.ExecuteNonQuery(); } catch (SqliteException) { } // без rowid — решит REINDEX
            }
        }
        cmd.CommandText = "REINDEX";
        cmd.ExecuteNonQuery();
        AppLog.Warn($"Медиатека: после спасения убрано дублей под уникальными индексами: {removed}");
    }
}

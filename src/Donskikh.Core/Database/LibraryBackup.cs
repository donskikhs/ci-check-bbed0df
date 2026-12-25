using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>
/// Резервные копии медиатеки — как <c>LibraryBackupService</c> на Mac: папка <c>Backups</c> рядом с базой.
/// Автоматическая копия — раз в сутки (5 последних), защитная — перед любым массовым удалением (5 последних, как Mac 1.1.15:
/// каждая размером с медиатеку;
/// не получилось сделать копию — удаление отменяется). Восстановление — при следующем запуске, до открытия базы:
/// сначала копия текущего состояния, проверка выбранной копии, затем замена. Живая база не подменяется на ходу.
/// </summary>
public static class LibraryBackup
{
    public const int AutoKept = 5, ProtectiveKept = 5, RestoreKept = 2;
    public const string AutoKind = "auto", ProtectiveKind = "before-remove", ManualKind = "manual", RestoreKind = "before-restore";
    public static readonly TimeSpan AutoInterval = TimeSpan.FromHours(24);

    public sealed class BackupException(string message, Exception? inner = null) : Exception(message, inner);

    public sealed record Info(string Path, string Kind, DateTime Created, long Size);

    public static string DirectoryFor(string libraryPath) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(libraryPath))!, "Backups");

    private static string PendingFile(string libraryPath) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(libraryPath))!, "restore.pending");

    /// <summary>
    /// Копия открытой базы средствами SQLite (согласованный снимок, с записями журнала WAL). Вызывать в потоке базы.
    /// Имя: library-ГГГГММДД-ЧЧММСС-вид.sqlite; в одну секунду — с номером (как на Mac 1.1.9).
    /// </summary>
    public static string Create(LibraryDatabase db, string kind, DateTime? now = null)
    {
        var dir = DirectoryFor(db.Path);
        var stamp = (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        try
        {
            Directory.CreateDirectory(dir);
            var target = System.IO.Path.Combine(dir, $"library-{stamp}-{kind}.sqlite");
            for (var i = 2; File.Exists(target); i++) target = System.IO.Path.Combine(dir, $"library-{stamp}-{kind}-{i}.sqlite");
            var temp = target + ".part";
            using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp, Pooling = false }.ToString()))
            {
                copy.Open();
                db.Connection.BackupDatabase(copy);
            }
            SqliteConnection.ClearAllPools();
            File.Move(temp, target);
            Prune(dir, kind);
            AppLog.Info($"Резервная копия медиатеки ({kind}): {System.IO.Path.GetFileName(target)}");
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            AppLog.Error($"Резервная копия медиатеки ({kind}) не сделана", ex);
            throw new BackupException(Localizer.F("Не удалось сделать резервную копию медиатеки: {0}", ex.Message), ex);
        }
    }

    /// <summary>
    /// Автоматическая копия, если с прошлой прошёл <paramref name="interval"/> (по умолчанию сутки; на Mac — день или
    /// неделя). Ошибка — только в журнал.
    /// </summary>
    public static string? CreateAutoIfDue(LibraryDatabase db, DateTime? now = null, TimeSpan? interval = null)
    {
        var current = now ?? DateTime.Now;
        var every = interval ?? AutoInterval;
        var last = List(DirectoryFor(db.Path)).Where(b => b.Kind == AutoKind).Select(b => (DateTime?)b.Created).Max();
        if (last is { } l && current >= l && current - l < every - TimeSpan.FromHours(1)) return null;
        try { return Create(db, AutoKind, current); }
        catch (BackupException) { return null; }
    }

    /// <summary>Удалить копию (вместе с её -wal/-shm). Копию, запланированную к восстановлению, удалить нельзя.</summary>
    public static void Delete(string libraryPath, string backupPath)
    {
        var full = System.IO.Path.GetFullPath(backupPath);
        if (!string.Equals(System.IO.Path.GetDirectoryName(full), System.IO.Path.GetFullPath(DirectoryFor(libraryPath)), StringComparison.OrdinalIgnoreCase))
            throw new BackupException(Localizer.T("Это не копия этой медиатеки."));
        if (HasPendingRestore(libraryPath) && string.Equals(File.ReadAllText(PendingFile(libraryPath)).Trim(), full, StringComparison.OrdinalIgnoreCase))
            throw new BackupException(Localizer.T("Из этой копии медиатека будет восстановлена при следующем запуске — сейчас её удалить нельзя."));
        try
        {
            foreach (var file in new[] { full, full + "-wal", full + "-shm" })
                if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BackupException(Localizer.F("Копия не удалена: {0}", ex.Message), ex);
        }
    }

    public static IReadOnlyList<Info> List(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        var list = new List<Info>();
        foreach (var path in Directory.EnumerateFiles(directory, "library-*.sqlite"))
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(path); // library-20261126-101500-auto[-2]
            var parts = name.Split('-', 4);
            if (parts.Length < 4 || !DateTime.TryParseExact(parts[1] + parts[2], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var created)) continue;
            var kind = parts[3];
            var dash = kind.LastIndexOf('-');
            if (dash > 0 && int.TryParse(kind[(dash + 1)..], out _)) kind = kind[..dash];
            list.Add(new Info(path, kind, created, new FileInfo(path).Length));
        }
        return list.OrderByDescending(b => b.Created).ThenByDescending(b => b.Path, StringComparer.Ordinal).ToList();
    }

    private static void Prune(string directory, string kind)
    {
        if (kind == ManualKind) return; // ручные копии удаляет только человек
        PruneKind(directory, kind, kind switch { AutoKind => AutoKept, RestoreKind => RestoreKept, _ => ProtectiveKept });
    }

    /// <summary>Оставить <paramref name="keep"/> последних копий вида <paramref name="kind"/> (вместе с их -wal/-shm).</summary>
    public static void PruneKind(string directory, string kind, int keep)
    {
        foreach (var old in List(directory).Where(b => b.Kind == kind).Skip(keep))
            foreach (var file in new[] { old.Path, old.Path + "-wal", old.Path + "-shm" })
            {
                try { if (File.Exists(file)) File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
    }

    /// <summary>Копия пригодна: читается, целостна и не новее этой версии программы.</summary>
    public static void Verify(string backupPath)
    {
        try
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            c.Open();
            // Чужой файл медиатеки: функции схемы (в индексах и умолчаниях) не исполняются (аудит 01.12).
            using (var safe = c.CreateCommand()) { safe.CommandText = "PRAGMA trusted_schema = OFF"; safe.ExecuteNonQuery(); }
            using var check = c.CreateCommand();
            check.CommandText = "PRAGMA integrity_check";
            var result = check.ExecuteScalar() as string;
            if (result != "ok") throw new BackupException(Localizer.F("Копия повреждена: {0}", result ?? "?"));
            check.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(check.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version > Migrations.Latest) throw new BackupException(Localizer.T("Копия сделана более новой версией программы."));
            check.CommandText = "SELECT COUNT(*) FROM tracks";
            check.ExecuteScalar();
            // Копия — медиатека плеера, а не любая база с таблицей tracks: нужные таблицы есть, своих триггеров и
            // представлений нет (чужой файл переноса не оставит в базе свой код — аудит 01.12).
            foreach (var table in new[] { "tracks", "folders", "playlists", "playlist_tracks", "settings", "cue_points" })
            {
                check.CommandText = $"SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '{table}'";
                if (check.ExecuteScalar() == null) throw new BackupException(Localizer.F("Это не медиатека плеера: нет таблицы {0}.", table));
            }
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type IN ('trigger', 'view')";
            if (Convert.ToInt32(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
                throw new BackupException(Localizer.T("В копии есть посторонние триггеры или представления — она не принимается."));
        }
        catch (SqliteException ex) { throw new BackupException(Localizer.F("Копия не читается: {0}", ex.Message), ex); }
        finally { SqliteConnection.ClearAllPools(); }
    }

    /// <summary>Запомнить: при следующем запуске восстановить эту копию (её проверка — сразу).</summary>
    public static void ScheduleRestore(string libraryPath, string backupPath)
    {
        Verify(backupPath);
        File.WriteAllText(PendingFile(libraryPath), System.IO.Path.GetFullPath(backupPath));
    }

    public static void CancelRestore(string libraryPath)
    {
        try { File.Delete(PendingFile(libraryPath)); } catch (IOException) { }
    }

    public static bool HasPendingRestore(string libraryPath) => File.Exists(PendingFile(libraryPath));

    /// <summary>
    /// До открытия базы: если запланировано восстановление — копия текущей базы («before-restore»), проверка
    /// выбранной копии и замена. Возвращает путь восстановленной копии или null. Ошибка — база не меняется.
    /// </summary>
    public static string? ApplyPendingRestore(string libraryPath)
    {
        var pending = PendingFile(libraryPath);
        if (!File.Exists(pending)) return null;
        var source = File.ReadAllText(pending).Trim();
        Verify(source);
        File.Delete(pending); // проверенная копия ставится один раз
        if (File.Exists(libraryPath))
        {
            // Текущая база повреждена или от более новой версии (её не открыть) — сохраняется копией файлов:
            // восстановление нужнее всего именно тогда (аудит 01.12, P1).
            try
            {
                using (var db = new LibraryDatabase(libraryPath)) Create(db, RestoreKind);
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException or BackupException)
            {
                var dir = DirectoryFor(libraryPath);
                Directory.CreateDirectory(dir);
                var copy = System.IO.Path.Combine(dir, $"library-{DateTime.Now:yyyyMMdd-HHmmss}-{RestoreKind}-raw.sqlite");
                SqliteConnection.ClearAllPools();
                File.Copy(libraryPath, copy, overwrite: true);
                foreach (var side in new[] { "-wal", "-shm" })
                    if (File.Exists(libraryPath + side)) File.Copy(libraryPath + side, copy + side, overwrite: true);
                AppLog.Warn($"Текущая медиатека не открылась ({ex.GetType().Name}) — сохранена копией файлов перед восстановлением");
                PruneKind(dir, RestoreKind + "-raw", RestoreKept);
            }
            SqliteConnection.ClearAllPools();
        }
        var temp = libraryPath + ".restoring";
        File.Copy(source, temp, overwrite: true);
        foreach (var side in new[] { libraryPath + "-wal", libraryPath + "-shm" })
            if (File.Exists(side)) File.Delete(side);
        File.Move(temp, libraryPath, overwrite: true);
        AppLog.Info($"Медиатека восстановлена из копии {System.IO.Path.GetFileName(source)}");
        return source;
    }
}

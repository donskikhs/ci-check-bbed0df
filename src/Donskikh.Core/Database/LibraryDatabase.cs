using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>
/// SQLite-медиатека. Схема и номера версий (<c>PRAGMA user_version</c>) совпадают с macOS-версией
/// (миграции 001–019), поэтому файл <c>library.sqlite</c> читается обеими версиями.
/// Отличие только в путях к файлам (см. PLAN.md, «Перенос медиатеки с Mac»).
/// </summary>
public sealed class LibraryDatabase : IDisposable
{
    public const string FileName = "library.sqlite";

    public SqliteConnection Connection { get; }
    public string Path { get; }

    public LibraryDatabase(string path)
    {
        Path = path;
        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        Connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        try
        {
            Connection.Open();
            Prepare();
        }
        catch
        {
            // Повреждённый файл (Windows не даёт перенести открытый файл): соединение закрывается сразу,
            // иначе «спасение медиатеки» не может отложить его в Backups (облако 08.12, 0.17.0).
            Connection.Dispose();
            throw;
        }
    }

    private void Prepare()
    {
        // Функции, которые нужны умным плейлистам (как на Mac): текст без регистра и диакритики,
        // путь в составной форме Unicode, имя файла без папок (на Windows разделитель «\»).
        Connection.CreateFunction("sonora_fold", (string? s) => s == null ? null : TextFold.Fold(s), isDeterministic: true);
        Connection.CreateFunction("sonora_nfc", (string? s) => s?.Normalize(System.Text.NormalizationForm.FormC), isDeterministic: true);
        Connection.CreateFunction("sonora_filename", (string? s) => s == null ? null : System.IO.Path.GetFileName(s.Replace('\\', '/')), isDeterministic: true);
        Execute("PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL;");
        Migrate();
    }

    /// <summary>
    /// Путь к базе. Переменная окружения <c>DONSKIKH_LIBRARY_NAME</c> (как <c>SONORA_LIBRARY_NAME</c> на Mac)
    /// даёт отдельную тестовую медиатеку: <c>…\DONSKIKH\Media Player\Libraries\&lt;имя&gt;\library.sqlite</c>.
    /// </summary>
    public static string DefaultPath()
    {
        // DONSKIKH_DATA_DIR — своя папка данных (тесты окна, облачная проверка).
        var root = Environment.GetEnvironmentVariable("DONSKIKH_DATA_DIR") is { Length: > 0 } dataDir
            ? dataDir
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DONSKIKH", "Media Player");
        var name = Environment.GetEnvironmentVariable("DONSKIKH_LIBRARY_NAME");
        if (!string.IsNullOrWhiteSpace(name))
        {
            var safe = string.Concat(name.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            return System.IO.Path.Combine(root, "Libraries", safe, FileName);
        }
        return System.IO.Path.Combine(root, FileName);
    }

    public int UserVersion
    {
        get
        {
            using var cmd = Connection.CreateCommand();
            cmd.CommandText = "PRAGMA user_version";
            return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public void Execute(string sql, SqliteTransaction? tx = null)
    {
        using var cmd = Connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void Migrate()
    {
        var current = UserVersion;
        // База Windows 0.16.0 (тестовые сборки 01.12): 21 = hidden_tracks без журнала Mac — догоняется 21–23.
        if (current == 21 && !TableExists("removal_journal")) current = 20;
        if (current > Migrations.Latest)
            throw new InvalidOperationException(
                $"База создана более новой версией программы (схема {current}, поддерживается до {Migrations.Latest}).");

        foreach (var (version, _, sql) in Migrations.All.Where(m => m.Version > current).OrderBy(m => m.Version))
        {
            using var tx = Connection.BeginTransaction();
            Execute(sql, tx);
            Execute($"PRAGMA user_version = {version}", tx);
            tx.Commit();
        }
        Execute(Migrations.WindowsTables);
    }

    private bool TableExists(string name)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() != null;
    }

    public void Dispose() => Connection.Dispose();
}

/// <summary>Миграции — дословно SQL из <c>Core/Database/Migrations/*.swift</c>.</summary>
public static class Migrations
{
    public static readonly (int Version, string Name, string Sql)[] All =
    [
        (1, "Исходная схема", """
            CREATE TABLE folders (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                path          TEXT    NOT NULL UNIQUE,
                bookmark      BLOB,
                is_excluded   INTEGER NOT NULL DEFAULT 0,
                date_added    REAL    NOT NULL,
                date_scanned  REAL,
                scan_status   TEXT    NOT NULL DEFAULT 'pending'
            );

            CREATE TABLE tracks (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                file_path     TEXT    NOT NULL UNIQUE,
                folder_id     INTEGER REFERENCES folders(id) ON DELETE SET NULL,
                bookmark      BLOB,
                title         TEXT    NOT NULL,
                artist        TEXT,
                album         TEXT,
                album_artist  TEXT,
                genre         TEXT,
                year          INTEGER,
                track_number  INTEGER,
                disc_number   INTEGER,
                duration      REAL    NOT NULL DEFAULT 0,
                bitrate       INTEGER,
                sample_rate   INTEGER,
                channels      INTEGER,
                format        TEXT    NOT NULL,
                file_size     INTEGER NOT NULL DEFAULT 0,
                bpm           REAL,
                musical_key   TEXT,
                camelot_key   TEXT,
                artwork_path  TEXT,
                is_favorite   INTEGER NOT NULL DEFAULT 0,
                is_missing    INTEGER NOT NULL DEFAULT 0,
                date_added    REAL    NOT NULL,
                date_modified REAL,
                file_modified REAL,
                play_count    INTEGER NOT NULL DEFAULT 0,
                last_played   REAL
            );

            CREATE INDEX idx_tracks_folder      ON tracks(folder_id);
            CREATE INDEX idx_tracks_artist      ON tracks(artist COLLATE NOCASE);
            CREATE INDEX idx_tracks_album       ON tracks(album COLLATE NOCASE);
            CREATE INDEX idx_tracks_date_added  ON tracks(date_added);
            CREATE INDEX idx_tracks_last_played ON tracks(last_played);
            CREATE INDEX idx_tracks_favorite    ON tracks(is_favorite) WHERE is_favorite = 1;

            CREATE TABLE playlists (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                name        TEXT    NOT NULL,
                created_at  REAL    NOT NULL,
                modified_at REAL    NOT NULL,
                sort_index  INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE playlist_tracks (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                playlist_id INTEGER NOT NULL REFERENCES playlists(id) ON DELETE CASCADE,
                track_id    INTEGER NOT NULL REFERENCES tracks(id)    ON DELETE CASCADE,
                position    INTEGER NOT NULL
            );

            CREATE INDEX idx_playlist_tracks_order ON playlist_tracks(playlist_id, position);
            CREATE INDEX idx_playlist_tracks_track ON playlist_tracks(track_id);

            CREATE TABLE play_history (
                id        INTEGER PRIMARY KEY AUTOINCREMENT,
                track_id  INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
                played_at REAL    NOT NULL
            );

            CREATE INDEX idx_play_history_time ON play_history(played_at);

            CREATE TABLE scan_history (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                folder_id     INTEGER REFERENCES folders(id) ON DELETE CASCADE,
                started_at    REAL    NOT NULL,
                finished_at   REAL    NOT NULL,
                files_found   INTEGER NOT NULL DEFAULT 0,
                files_added   INTEGER NOT NULL DEFAULT 0,
                files_updated INTEGER NOT NULL DEFAULT 0,
                files_failed  INTEGER NOT NULL DEFAULT 0,
                status        TEXT    NOT NULL
            );

            CREATE TABLE settings (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """),
        (2, "Анализ звука", """
            ALTER TABLE tracks ADD COLUMN analyzed_bpm  REAL;
            ALTER TABLE tracks ADD COLUMN analyzed_key  TEXT;
            ALTER TABLE tracks ADD COLUMN beat_offset   REAL;
            ALTER TABLE tracks ADD COLUMN cue_in        REAL;
            ALTER TABLE tracks ADD COLUMN cue_out       REAL;
            ALTER TABLE tracks ADD COLUMN loudness      REAL;
            ALTER TABLE tracks ADD COLUMN analyzed_at   REAL;
            CREATE INDEX idx_tracks_analyzed ON tracks(analyzed_at);
            """),
        (3, "Пересчёт сетки ударов",
            "UPDATE tracks SET analyzed_at = NULL WHERE analyzed_at IS NOT NULL"),
        (4, "Надёжность сетки ударов", """
            ALTER TABLE tracks ADD COLUMN grid_confidence REAL;
            UPDATE tracks SET analyzed_at = NULL WHERE analyzed_at IS NOT NULL;
            """),
        (5, "Ошибки анализа отдельно от результата", """
            ALTER TABLE tracks ADD COLUMN analysis_failed_at REAL;
            ALTER TABLE tracks ADD COLUMN analysis_error TEXT;
            UPDATE tracks SET analyzed_at = NULL
            WHERE analyzed_at IS NOT NULL
              AND analyzed_bpm IS NULL AND analyzed_key IS NULL AND beat_offset IS NULL
              AND grid_confidence IS NULL
              AND COALESCE(loudness, 0) = 0 AND COALESCE(cue_in, 0) = 0;
            """),
        (6, "Свой порядок папок и треков в папке", """
            ALTER TABLE folders ADD COLUMN sort_index INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE folder_track_order (
                folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
                track_id  INTEGER NOT NULL REFERENCES tracks(id)  ON DELETE CASCADE,
                position  INTEGER NOT NULL,
                PRIMARY KEY (folder_id, track_id)
            );
            """),
        (7, "Повтор анализа после исправления чтения MP3", """
            UPDATE tracks SET analysis_failed_at = NULL, analysis_error = NULL
            WHERE analysis_failed_at IS NOT NULL AND analyzed_at IS NULL;
            """),
        (8, "Вложенные плейлисты и избранные папки", """
            ALTER TABLE playlists ADD COLUMN parent_id INTEGER REFERENCES playlists(id) ON DELETE SET NULL;
            CREATE INDEX idx_playlists_parent ON playlists(parent_id);
            CREATE TABLE sidebar_pins (
                kind     TEXT    NOT NULL,
                ref      TEXT    NOT NULL,
                position INTEGER NOT NULL,
                PRIMARY KEY (kind, ref)
            );
            """),
        (9, "ReplayGain", """
            ALTER TABLE tracks ADD COLUMN rg_track_gain     REAL;
            ALTER TABLE tracks ADD COLUMN rg_track_peak     REAL;
            ALTER TABLE tracks ADD COLUMN rg_album_gain     REAL;
            ALTER TABLE tracks ADD COLUMN rg_album_peak     REAL;
            ALTER TABLE tracks ADD COLUMN replaygain_read_at REAL;
            CREATE INDEX idx_tracks_replaygain_read ON tracks(replaygain_read_at);
            """),
        (10, "Расчёт ReplayGain", """
            ALTER TABLE tracks ADD COLUMN rg_calc_track_gain REAL;
            ALTER TABLE tracks ADD COLUMN rg_calc_track_peak REAL;
            ALTER TABLE tracks ADD COLUMN rg_calc_album_gain REAL;
            ALTER TABLE tracks ADD COLUMN rg_calc_album_peak REAL;
            ALTER TABLE tracks ADD COLUMN rg_calc_at         REAL;
            ALTER TABLE tracks ADD COLUMN rg_calc_error      TEXT;
            """),
        (11, "Время прослушивания", """
            ALTER TABLE play_history ADD COLUMN listened_seconds REAL NOT NULL DEFAULT 0;
            CREATE INDEX IF NOT EXISTS idx_play_history_track ON play_history(track_id);
            """),
        (12, "Умные плейлисты", """
            ALTER TABLE playlists ADD COLUMN smart_rules_json TEXT;
            ALTER TABLE tracks ADD COLUMN rating INTEGER;
            CREATE INDEX idx_tracks_bpm ON tracks(bpm);
            CREATE INDEX idx_tracks_key ON tracks(musical_key);
            CREATE INDEX idx_tracks_camelot ON tracks(camelot_key);
            CREATE INDEX idx_tracks_play_count ON tracks(play_count);
            """),
        (13, "Границы воспроизведения",
            "ALTER TABLE tracks ADD COLUMN play_start REAL; ALTER TABLE tracks ADD COLUMN play_end REAL;"),
        (14, "Звуковые дорожки видео", """
            ALTER TABLE tracks ADD COLUMN has_video INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE tracks ADD COLUMN audio_tracks TEXT;
            ALTER TABLE tracks ADD COLUMN audio_track_id INTEGER;
            UPDATE tracks SET has_video = 1 WHERE format IN ('MOV', 'M4V');
            """),
        (15, "Треки из CUE", """
            ALTER TABLE tracks ADD COLUMN media_path TEXT;
            ALTER TABLE tracks ADD COLUMN cue_path TEXT;
            ALTER TABLE tracks ADD COLUMN cue_start REAL;
            ALTER TABLE tracks ADD COLUMN cue_end REAL;
            CREATE INDEX IF NOT EXISTS idx_tracks_media_path ON tracks(media_path);
            """),
        (16, "Playback origins and transitions", """
            ALTER TABLE play_history ADD COLUMN origin TEXT NOT NULL DEFAULT 'unknown';
            ALTER TABLE play_history ADD COLUMN mix_mode TEXT;
            CREATE TABLE IF NOT EXISTS playback_transitions (
                id INTEGER PRIMARY KEY, played_at REAL NOT NULL,
                from_track_id INTEGER, to_track_id INTEGER, mode TEXT NOT NULL
            );
            """),
        (17, "Индекс переходов",
            "CREATE INDEX IF NOT EXISTS idx_playback_transitions_played_at ON playback_transitions(played_at)"),
        (18, "Метки и петли", """
            CREATE TABLE IF NOT EXISTS cue_points (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                track_id    INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
                kind        TEXT    NOT NULL CHECK (kind IN ('hot', 'loop')),
                slot        INTEGER NOT NULL CHECK (slot BETWEEN 0 AND 7),
                start       REAL    NOT NULL,
                end_time    REAL,
                name        TEXT,
                color       TEXT,
                origin      TEXT    NOT NULL DEFAULT 'user',
                modified_at REAL    NOT NULL,
                UNIQUE (track_id, kind, slot)
            );
            CREATE INDEX IF NOT EXISTS idx_cue_points_track ON cue_points(track_id);
            CREATE TABLE IF NOT EXISTS cue_imports (
                track_id      INTEGER PRIMARY KEY REFERENCES tracks(id) ON DELETE CASCADE,
                file_modified REAL    NOT NULL
            );
            """),
        (19, "Теги для умных плейлистов", """
            ALTER TABLE tracks ADD COLUMN comment TEXT;
            ALTER TABLE tracks ADD COLUMN composer TEXT;
            ALTER TABLE tracks ADD COLUMN grouping TEXT;
            ALTER TABLE tracks ADD COLUMN label TEXT;
            ALTER TABLE tracks ADD COLUMN remixer TEXT;
            ALTER TABLE tracks ADD COLUMN explicit INTEGER;
            ALTER TABLE tracks ADD COLUMN extra_tags_read_at REAL;
            ALTER TABLE tracks ADD COLUMN serato_bpm REAL;
            ALTER TABLE tracks ADD COLUMN serato_first_beat REAL;
            CREATE INDEX IF NOT EXISTS idx_tracks_extra_tags_pending ON tracks(extra_tags_read_at) WHERE extra_tags_read_at IS NULL;
            CREATE TABLE IF NOT EXISTS unreadable_files (
                path          TEXT PRIMARY KEY,
                file_size     INTEGER NOT NULL,
                file_modified REAL,
                reason        TEXT NOT NULL,
                no_audio      INTEGER NOT NULL DEFAULT 0,
                noted_at      REAL NOT NULL
            );
            """),
        (20, "Строение треков для автосведения", """
            ALTER TABLE tracks ADD COLUMN mix_structure TEXT;
            """),
        // 21–23 — те же номера и SQL, что на Mac (1.1.13–1.1.14): схема одна у обеих версий (аудит 01.12, P1 — было 21 = hidden_tracks).
        (21, "Журнал удалённых отсутствующих", """
            CREATE TABLE IF NOT EXISTS removal_journal (
                track_id    INTEGER PRIMARY KEY,
                file_path   TEXT    NOT NULL,
                cue_path    TEXT,
                media_path  TEXT,
                scope_root  TEXT,
                removed_at  REAL    NOT NULL
            );
            """),
        (22, "Порядок плейлистов в журнале удалённых", """
            CREATE TABLE IF NOT EXISTS removal_order (
                op          INTEGER NOT NULL,
                playlist_id INTEGER NOT NULL,
                entry_id    INTEGER NOT NULL,
                rank        INTEGER NOT NULL,
                PRIMARY KEY (op, entry_id)
            );
            ALTER TABLE removal_journal ADD COLUMN op INTEGER;
            """),
        (23, "Убранные из медиатеки вручную", """
            CREATE TABLE IF NOT EXISTS hidden_tracks (
                path      TEXT PRIMARY KEY,
                hidden_at REAL NOT NULL
            );
            """),
        // 24–26 — номера и SQL Mac 1.1.14–1.1.16: схема одна у обеих версий. source_version на Windows пока не заполняется.
        (24, "Версия источника трека из CUE", "ALTER TABLE tracks ADD COLUMN source_version TEXT"),
        (25, "Проверка качества по спектру", """
            ALTER TABLE tracks ADD COLUMN quality_verdict INTEGER;
            ALTER TABLE tracks ADD COLUMN quality_cutoff REAL;
            ALTER TABLE tracks ADD COLUMN quality_kbps INTEGER;
            ALTER TABLE tracks ADD COLUMN quality_checked_at REAL;
            """),
        (26, "ISRC трека", """
            ALTER TABLE tracks ADD COLUMN isrc TEXT;
            CREATE INDEX IF NOT EXISTS idx_tracks_isrc ON tracks(isrc) WHERE isrc IS NOT NULL;
            """),
    ];

    /// <summary>
    /// Таблицы только Windows-версии: номера схемы общие с Mac, занимать их нельзя, поэтому они создаются отдельно при каждом
    /// открытии. Приставка win_ — чтобы не столкнуться с будущими таблицами Mac; Mac их не замечает.
    /// </summary>
    public const string WindowsTables = """
        -- Перенос в Корзину, который начат, но записи ещё не удалены (W10 №3): сверяется при следующем запуске.
        CREATE TABLE IF NOT EXISTS win_trash_journal (
            path       TEXT PRIMARY KEY,
            identity   TEXT,
            rows       TEXT NOT NULL,
            started_at REAL NOT NULL
        );
        -- Метки, которые в плеере удалили или передвинули, а в тегах файла они, возможно, ещё есть (W10 №4): из файла они не
        -- возвращаются. Хранится место: новая метка Serato в той же ячейке — другая. Снимается, когда в файле такой уже нет.
        CREATE TABLE IF NOT EXISTS win_deleted_cues (
            track_id   INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
            kind       TEXT    NOT NULL,
            slot       INTEGER NOT NULL,
            start      REAL    NOT NULL,
            end_time   REAL    NOT NULL DEFAULT 0,
            deleted_at REAL    NOT NULL,
            -- 1 — удаления никто не видел, оно предположено (файл читала прежняя версия, а метки в медиатеке нет): в плеер метка
            -- не возвращается, но и из файла не стирается (ревью W13).
            guessed    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (track_id, kind, slot, start, end_time)
        );
        -- Какую версию файла прочитали (дополнение к общей с Mac cue_imports): размер и «времени верить нельзя» (FAT, 2 с).
        -- Строка действует, пока её время равно времени в cue_imports: иначе метки читала старая версия или Mac.
        CREATE TABLE IF NOT EXISTS win_cue_files (
            track_id      INTEGER PRIMARY KEY REFERENCES tracks(id) ON DELETE CASCADE,
            file_modified REAL    NOT NULL,
            file_size     INTEGER NOT NULL,
            recheck       INTEGER NOT NULL DEFAULT 0
        );
        -- Теги файла отстают от медиатеки (W10 №6): ставится вместе с правкой, снимается после проверенной записи файла.
        CREATE TABLE IF NOT EXISTS win_cue_writes (
            track_id INTEGER PRIMARY KEY REFERENCES tracks(id) ON DELETE CASCADE,
            since    REAL    NOT NULL
        );
        -- Метки, какими они были в файле при последней сверке (0.19.8, как cue_file_state и cue_file_cues Mac 1.1.18): без этого не
        -- отличить «сняли в плеере» от «поставили в Serato». Строки кнопки нет — была пуста; entry NULL — спор без снимка.
        CREATE TABLE IF NOT EXISTS win_cue_state (
            track_id INTEGER PRIMARY KEY REFERENCES tracks(id) ON DELETE CASCADE,
            timeline REAL
        );
        CREATE TABLE IF NOT EXISTS win_cue_snapshot (
            track_id INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
            kind     TEXT    NOT NULL,
            slot     INTEGER NOT NULL,
            entry    BLOB,
            shift    REAL    NOT NULL DEFAULT 0,
            PRIMARY KEY (track_id, kind, slot)
        );
        -- Сетки Serato, прочитанные до 0.19.8 без поправки на его шкалу (39 мс): перечитать из файла. Заполняется один раз.
        CREATE TABLE IF NOT EXISTS win_grid_reread (track_id INTEGER PRIMARY KEY REFERENCES tracks(id) ON DELETE CASCADE);
        """;

    public static int Latest => All.Max(m => m.Version);
}

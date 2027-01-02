using System.Globalization;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>
/// Папки, треки, история, настройки — запросы к медиатеке. Одно соединение: вызывать из одного потока
/// за раз (окно блокирует импорт и проверку папок, пока они идут в фоне).
/// </summary>
public sealed partial class LibraryRepository(LibraryDatabase db)
{
    private SqliteConnection C => db.Connection;
    /// <summary>База медиатеки (статистика и другие запросы только для чтения).</summary>
    public LibraryDatabase Database => db;

    public static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    // ── Папки ─────────────────────────────────────────────────────────────────

    /// <summary>Добавляет папку (или возвращает id существующей, снимая с неё исключение).</summary>
    public long AddFolder(string path)
    {
        path = FolderPath.Stored(path);
        Run("""
            INSERT INTO folders (path, date_added, scan_status, sort_index)
            VALUES ($path, $now, 'pending', COALESCE((SELECT MAX(sort_index) + 1 FROM folders), 0))
            ON CONFLICT(path) DO UPDATE SET is_excluded = 0
            """, ("$path", path), ("$now", Now()));
        return Convert.ToInt64(Scalar("SELECT id FROM folders WHERE path = $path", ("$path", path)), CultureInfo.InvariantCulture);
    }

    /// <summary>Папки медиатеки (без исключённых) в своём порядке.</summary>
    public IReadOnlyList<LibraryFolder> Folders()
    {
        using var cmd = Command("""
            SELECT id, path, date_added, date_scanned, scan_status, sort_index FROM folders
            WHERE is_excluded = 0 ORDER BY sort_index, path COLLATE NOCASE
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<LibraryFolder>();
        while (r.Read())
            list.Add(new LibraryFolder(r.GetInt64(0), r.GetString(1), r.GetDouble(2), Dbl(r, 3), r.GetString(4), (int)r.GetInt64(5)));
        return list;
    }

    public void MarkFolderScanned(long folderId, string status) =>
        Run("UPDATE folders SET date_scanned = $now, scan_status = $status WHERE id = $id",
            ("$now", Now()), ("$status", status), ("$id", folderId));

    public void ReorderFolders(IReadOnlyList<long> folderIds)
    {
        using var tx = C.BeginTransaction();
        for (var i = 0; i < folderIds.Count; i++)
            Run("UPDATE folders SET sort_index = $i WHERE id = $id", tx, ("$i", i), ("$id", folderIds[i]));
        tx.Commit();
    }

    /// <summary>
    /// «Упорядочить папки по имени» (Mac 1.1.15): по алфавиту, числа по значению. Возвращает прежний порядок;
    /// null — уже по имени, ничего не менялось (повторная сортировка не затирает настоящий прежний порядок).
    /// </summary>
    public IReadOnlyList<long>? SortFoldersByName()
    {
        var before = Folders().Select(f => f.Id).ToList();
        var sorted = Folders().OrderBy(f => f.Name, Library.NaturalComparer.Instance).Select(f => f.Id).ToList();
        if (sorted.SequenceEqual(before)) return null;
        ReorderFolders(sorted);
        return before;
    }

    /// <summary>
    /// Убирает папку из медиатеки (файлы на диске не трогаются). Треки, которые лежат и в другой
    /// папке медиатеки (вложенной или родительской), переходят к ней, остальные удаляются из базы.
    /// </summary>
    public int RemoveFolder(long folderId) => RemoveFolders([folderId]);

    /// <summary>
    /// Убирает несколько папок сразу (Mac 1.1.15: «Убрать выбранные папки», «Убрать все папки») одной транзакцией:
    /// треки, лежащие и в оставшейся папке, переходят к ней. Возвращает число удалённых треков.
    /// </summary>
    public int RemoveFolders(IReadOnlyCollection<long> folderIds)
    {
        var removing = folderIds.ToHashSet();
        if (removing.Count == 0) return 0;
        var others = Folders().Where(f => !removing.Contains(f.Id)).OrderByDescending(f => f.Path.Length).ToList();
        using var tx = C.BeginTransaction();
        var removed = 0;
        foreach (var folderId in removing)
        {
            var owned = new List<(long Id, string Path)>();
            using (var cmd = Command("SELECT id, file_path FROM tracks WHERE folder_id = $id", tx, ("$id", folderId)))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) owned.Add((r.GetInt64(0), r.GetString(1)));
            foreach (var (id, path) in owned)
            {
                if (FolderPath.Owner(others, f => f.Path, path) is { } keeper)
                    Run("UPDATE tracks SET folder_id = $f WHERE id = $id", tx, ("$f", keeper.Id), ("$id", id));
            }
            removed += Run("DELETE FROM tracks WHERE folder_id = $id", tx, ("$id", folderId));
            Run("DELETE FROM folders WHERE id = $id", tx, ("$id", folderId));
        }
        RenumberPlaylists(tx);
        tx.Commit();
        return removed;
    }

    // ── Исключения ────────────────────────────────────────────────────────────

    public IReadOnlyList<string> ExcludedPaths()
    {
        using var cmd = Command("SELECT path FROM folders WHERE is_excluded = 1 ORDER BY path COLLATE NOCASE");
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>Исключает подпапку: её треки убираются из медиатеки, проверка папок их не вернёт.</summary>
    public int Exclude(string path)
    {
        path = FolderPath.Stored(path);
        using var tx = C.BeginTransaction();
        Run("""
            INSERT INTO folders (path, date_added, scan_status, is_excluded) VALUES ($path, $now, 'pending', 1)
            ON CONFLICT(path) DO UPDATE SET is_excluded = 1
            """, tx, ("$path", path), ("$now", Now()));
        var ids = TrackIdsUnder(path, tx);
        foreach (var id in ids) Run("DELETE FROM tracks WHERE id = $id", tx, ("$id", id));
        RenumberPlaylists(tx);
        tx.Commit();
        return ids.Count;
    }

    public void RemoveExclusion(string path) =>
        Run("DELETE FROM folders WHERE path = $path AND is_excluded = 1", ("$path", FolderPath.Stored(path)));

    private List<long> TrackIdsUnder(string folder, SqliteTransaction? tx)
    {
        var all = new List<(long Id, string Path)>();
        using var cmd = Command("SELECT id, file_path FROM tracks", tx);
        using var r = cmd.ExecuteReader();
        while (r.Read()) all.Add((r.GetInt64(0), r.GetString(1)));
        return FolderPath.Inside(folder, all, t => t.Path).ConvertAll(t => t.Id);
    }

    // ── Треки ─────────────────────────────────────────────────────────────────

    /// <summary>Файл тот же (дата не менялась), а у трека CUE — и отрезок образа: итог проверки качества ещё верен.</summary>
    private const string SameAudio = "tracks.file_modified IS excluded.file_modified AND tracks.media_path IS excluded.media_path " +
        "AND tracks.cue_start IS excluded.cue_start AND tracks.cue_end IS excluded.cue_end";

    /// <summary>
    /// Вставляет трек или обновляет теги существующего (по пути). Избранное, рейтинг, счётчики, история
    /// и результаты анализа при обновлении не трогаются. Возвращает true, если трек новый.
    /// </summary>
    public bool UpsertTrack(Track t, SqliteTransaction? tx = null)
    {
        using var cmd = Command($"""
            INSERT INTO tracks (file_path, folder_id, title, artist, album, album_artist, genre, year,
                track_number, disc_number, duration, bitrate, sample_rate, channels, format, file_size,
                bpm, musical_key, camelot_key, date_added, file_modified,
                comment, composer, grouping, label, remixer, extra_tags_read_at,
                media_path, cue_path, cue_start, cue_end,
                rg_track_gain, rg_track_peak, rg_album_gain, rg_album_peak, replaygain_read_at, serato_bpm, serato_first_beat, isrc)
            VALUES ($file_path, $folder_id, $title, $artist, $album, $album_artist, $genre, $year,
                $track_number, $disc_number, $duration, $bitrate, $sample_rate, $channels, $format, $file_size,
                $bpm, $musical_key, $camelot_key, $date_added, $file_modified,
                $comment, $composer, $grouping, $label, $remixer, $date_added,
                $media_path, $cue_path, $cue_start, $cue_end,
                $rg_tg, $rg_tp, $rg_ag, $rg_ap, $date_added, $serato_bpm, $serato_first, $isrc)
            ON CONFLICT(file_path) DO UPDATE SET
                folder_id = excluded.folder_id, title = excluded.title, artist = excluded.artist,
                album = excluded.album, album_artist = excluded.album_artist, genre = excluded.genre,
                year = excluded.year, track_number = excluded.track_number, disc_number = excluded.disc_number,
                duration = excluded.duration, bitrate = excluded.bitrate, sample_rate = excluded.sample_rate,
                channels = excluded.channels, format = excluded.format, file_size = excluded.file_size,
                bpm = COALESCE(excluded.bpm, tracks.bpm), musical_key = COALESCE(excluded.musical_key, tracks.musical_key),
                camelot_key = COALESCE(excluded.camelot_key, tracks.camelot_key),
                file_modified = excluded.file_modified, comment = excluded.comment, composer = excluded.composer,
                grouping = excluded.grouping, label = excluded.label, remixer = excluded.remixer,
                extra_tags_read_at = excluded.extra_tags_read_at, media_path = excluded.media_path,
                cue_path = excluded.cue_path, cue_start = excluded.cue_start, cue_end = excluded.cue_end,
                rg_track_gain = excluded.rg_track_gain, rg_track_peak = excluded.rg_track_peak,
                rg_album_gain = excluded.rg_album_gain, rg_album_peak = excluded.rg_album_peak,
                replaygain_read_at = excluded.replaygain_read_at,
                serato_bpm = excluded.serato_bpm, serato_first_beat = excluded.serato_first_beat, isrc = excluded.isrc,
                rg_calc_track_gain = CASE WHEN tracks.file_modified IS excluded.file_modified THEN tracks.rg_calc_track_gain END,
                rg_calc_track_peak = CASE WHEN tracks.file_modified IS excluded.file_modified THEN tracks.rg_calc_track_peak END,
                rg_calc_album_gain = CASE WHEN tracks.file_modified IS excluded.file_modified THEN tracks.rg_calc_album_gain END,
                rg_calc_album_peak = CASE WHEN tracks.file_modified IS excluded.file_modified THEN tracks.rg_calc_album_peak END,
                rg_calc_error = CASE WHEN tracks.file_modified IS excluded.file_modified THEN tracks.rg_calc_error END,
                analyzed_at = CASE WHEN tracks.file_modified IS excluded.file_modified THEN tracks.analyzed_at END,
                analysis_failed_at = CASE WHEN tracks.file_modified IS excluded.file_modified THEN tracks.analysis_failed_at END,
                analysis_error = CASE WHEN tracks.file_modified IS excluded.file_modified THEN tracks.analysis_error END,
                quality_verdict = CASE WHEN {SameAudio} THEN tracks.quality_verdict END,
                quality_cutoff = CASE WHEN {SameAudio} THEN tracks.quality_cutoff END,
                quality_kbps = CASE WHEN {SameAudio} THEN tracks.quality_kbps END,
                quality_checked_at = CASE WHEN {SameAudio} THEN tracks.quality_checked_at END,
                is_missing = 0, date_modified = $date_added
            RETURNING (date_added = $date_added)
            """, tx);
        var p = cmd.Parameters;
        p.AddWithValue("$file_path", t.FilePath);
        p.AddWithValue("$folder_id", (object?)t.FolderId ?? DBNull.Value);
        p.AddWithValue("$title", t.Title);
        p.AddWithValue("$artist", (object?)t.Artist ?? DBNull.Value);
        p.AddWithValue("$album", (object?)t.Album ?? DBNull.Value);
        p.AddWithValue("$album_artist", (object?)t.AlbumArtist ?? DBNull.Value);
        p.AddWithValue("$genre", (object?)t.Genre ?? DBNull.Value);
        p.AddWithValue("$year", (object?)t.Year ?? DBNull.Value);
        p.AddWithValue("$track_number", (object?)t.TrackNumber ?? DBNull.Value);
        p.AddWithValue("$disc_number", (object?)t.DiscNumber ?? DBNull.Value);
        p.AddWithValue("$duration", t.Duration);
        p.AddWithValue("$bitrate", (object?)t.Bitrate ?? DBNull.Value);
        p.AddWithValue("$sample_rate", (object?)t.SampleRate ?? DBNull.Value);
        p.AddWithValue("$channels", (object?)t.Channels ?? DBNull.Value);
        p.AddWithValue("$format", t.Format);
        p.AddWithValue("$file_size", t.FileSize);
        p.AddWithValue("$bpm", (object?)t.Bpm ?? DBNull.Value);
        p.AddWithValue("$musical_key", (object?)t.MusicalKey ?? DBNull.Value);
        p.AddWithValue("$camelot_key", (object?)t.CamelotKey ?? DBNull.Value);
        p.AddWithValue("$date_added", t.DateAdded);
        p.AddWithValue("$file_modified", (object?)t.FileModified ?? DBNull.Value);
        p.AddWithValue("$comment", (object?)t.Comment ?? DBNull.Value);
        p.AddWithValue("$composer", (object?)t.Composer ?? DBNull.Value);
        p.AddWithValue("$grouping", (object?)t.Grouping ?? DBNull.Value);
        p.AddWithValue("$label", (object?)t.Label ?? DBNull.Value);
        p.AddWithValue("$remixer", (object?)t.Remixer ?? DBNull.Value);
        p.AddWithValue("$media_path", (object?)t.MediaPath ?? DBNull.Value);
        p.AddWithValue("$cue_path", (object?)t.CuePath ?? DBNull.Value);
        p.AddWithValue("$cue_start", (object?)t.CueStart ?? DBNull.Value);
        p.AddWithValue("$cue_end", (object?)t.CueEnd ?? DBNull.Value);
        p.AddWithValue("$rg_tg", (object?)t.RgTrackGain ?? DBNull.Value);
        p.AddWithValue("$rg_tp", (object?)t.RgTrackPeak ?? DBNull.Value);
        p.AddWithValue("$rg_ag", (object?)t.RgAlbumGain ?? DBNull.Value);
        p.AddWithValue("$rg_ap", (object?)t.RgAlbumPeak ?? DBNull.Value);
        p.AddWithValue("$serato_bpm", (object?)t.SeratoBpm ?? DBNull.Value);
        p.AddWithValue("$serato_first", (object?)t.SeratoFirstBeat ?? DBNull.Value);
        p.AddWithValue("$isrc", (object?)Isrc.Normalize(t.Isrc) ?? DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    private const string Columns = """
        t.id, t.file_path, t.folder_id, t.title, t.artist, t.album, t.album_artist, t.genre, t.year, t.track_number,
        t.disc_number, t.duration, t.bitrate, t.sample_rate, t.channels, t.format, t.file_size, t.bpm, t.musical_key,
        t.camelot_key, t.is_favorite, t.is_missing, t.date_added, t.file_modified, t.play_count, t.last_played,
        t.analyzed_bpm, t.analyzed_key, t.beat_offset, t.grid_confidence, t.date_modified, t.artwork_path,
        t.rating, t.comment, t.composer, t.grouping, t.label, t.remixer,
        t.media_path, t.cue_path, t.cue_start, t.cue_end,
        t.rg_track_gain, t.rg_track_peak, t.rg_album_gain, t.rg_album_peak,
        t.rg_calc_track_gain, t.rg_calc_track_peak, t.rg_calc_album_gain, t.rg_calc_album_peak, t.rg_calc_error,
        t.play_start, t.play_end,
        t.cue_in, t.cue_out, t.loudness, t.analyzed_at, t.analysis_failed_at, t.analysis_error,
        t.serato_bpm, t.serato_first_beat, t.mix_structure, t.isrc,
        t.quality_verdict, t.quality_cutoff, t.quality_kbps, t.quality_checked_at
        """;

    private static Track ReadTrack(SqliteDataReader r, int o = 0) => new()
    {
        Id = r.GetInt64(o + 0),
        FilePath = r.GetString(o + 1),
        FolderId = r.IsDBNull(o + 2) ? null : r.GetInt64(o + 2),
        Title = r.GetString(o + 3),
        Artist = Str(r, o + 4),
        Album = Str(r, o + 5),
        AlbumArtist = Str(r, o + 6),
        Genre = Str(r, o + 7),
        Year = Int(r, o + 8),
        TrackNumber = Int(r, o + 9),
        DiscNumber = Int(r, o + 10),
        Duration = r.GetDouble(o + 11),
        Bitrate = Int(r, o + 12),
        SampleRate = Int(r, o + 13),
        Channels = Int(r, o + 14),
        Format = r.GetString(o + 15),
        FileSize = r.GetInt64(o + 16),
        Bpm = Dbl(r, o + 17),
        MusicalKey = Str(r, o + 18),
        CamelotKey = Str(r, o + 19),
        IsFavorite = r.GetInt64(o + 20) != 0,
        IsMissing = r.GetInt64(o + 21) != 0,
        DateAdded = r.GetDouble(o + 22),
        FileModified = Dbl(r, o + 23),
        PlayCount = (int)r.GetInt64(o + 24),
        LastPlayed = Dbl(r, o + 25),
        AnalyzedBpm = Dbl(r, o + 26),
        AnalyzedKey = Str(r, o + 27),
        BeatOffset = Dbl(r, o + 28),
        GridConfidence = Dbl(r, o + 29),
        DateModified = Dbl(r, o + 30),
        ArtworkPath = Str(r, o + 31),
        Rating = Math.Clamp(Int(r, o + 32) ?? 0, 0, 5),
        Comment = Str(r, o + 33),
        Composer = Str(r, o + 34),
        Grouping = Str(r, o + 35),
        Label = Str(r, o + 36),
        Remixer = Str(r, o + 37),
        MediaPath = Str(r, o + 38),
        CuePath = Str(r, o + 39),
        CueStart = Dbl(r, o + 40),
        CueEnd = Dbl(r, o + 41),
        RgTrackGain = Dbl(r, o + 42),
        RgTrackPeak = Dbl(r, o + 43),
        RgAlbumGain = Dbl(r, o + 44),
        RgAlbumPeak = Dbl(r, o + 45),
        RgCalcTrackGain = Dbl(r, o + 46),
        RgCalcTrackPeak = Dbl(r, o + 47),
        RgCalcAlbumGain = Dbl(r, o + 48),
        RgCalcAlbumPeak = Dbl(r, o + 49),
        RgCalcError = Str(r, o + 50),
        PlayStart = Dbl(r, o + 51),
        PlayEnd = Dbl(r, o + 52),
        CueIn = Dbl(r, o + 53),
        CueOut = Dbl(r, o + 54),
        Loudness = Dbl(r, o + 55),
        AnalyzedAt = Dbl(r, o + 56),
        AnalysisFailedAt = Dbl(r, o + 57),
        AnalysisError = Str(r, o + 58),
        SeratoBpm = Dbl(r, o + 59),
        SeratoFirstBeat = Dbl(r, o + 60),
        MixStructure = Mixing.MixStructure.Parse(Str(r, o + 61)),
        Isrc = Str(r, o + 62),
        Quality = ReadQuality(r, o + 63),
        QualityCheckedAt = Dbl(r, o + 66),
    };

    /// <summary>Все треки медиатеки (в порядке добавления).</summary>
    public IReadOnlyList<Track> AllTracks()
    {
        using var cmd = Command($"SELECT {Columns} FROM tracks t ORDER BY t.id");
        using var r = cmd.ExecuteReader();
        var result = new List<Track>();
        while (r.Read()) result.Add(ReadTrack(r));
        return result;
    }

    /// <summary>Свежие данные нескольких треков (обновление строк после прослушивания и анализа без перечитывания всего).</summary>
    public IReadOnlyList<Track> TracksByIds(IReadOnlyCollection<long> ids)
    {
        var result = new List<Track>(ids.Count);
        foreach (var chunk in ids.Distinct().Chunk(500))
        {
            using var cmd = Command($"SELECT {Columns} FROM tracks t WHERE t.id IN ({string.Join(',', chunk)})");
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add(ReadTrack(r));
        }
        return result;
    }

    public long? TrackIdByPath(string path) =>
        Scalar(OperatingSystem.IsWindows() ? "SELECT id FROM tracks WHERE file_path = $p COLLATE NOCASE" : "SELECT id FROM tracks WHERE file_path = $p",
            null, ("$p", path)) is long id ? id : null; // на Windows путь без учёта регистра (аудит 01.12)

    public Track? TrackById(long id)
    {
        using var cmd = Command($"SELECT {Columns} FROM tracks t WHERE t.id = $id", null, ("$id", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadTrack(r) : null;
    }

    /// <summary>
    /// Строки для пункта боковой панели. «Все треки» и подобные выбираются из уже загруженного списка
    /// <paramref name="all"/> (быстро на 25 000+ треков); история и порядок папки — из базы.
    /// </summary>
    public IReadOnlyList<TrackRow> Rows(TrackSource source, IReadOnlyList<Track> all)
    {
        switch (source)
        {
            case TrackSource.AllTracks:
                return all.Select(t => new TrackRow(t)).ToList();
            case TrackSource.Favorites:
                return all.Where(t => t.IsFavorite).Select(t => new TrackRow(t)).ToList();
            case TrackSource.Missing:
                return all.Where(t => t.IsMissing).Select(t => new TrackRow(t)).ToList();
            case TrackSource.RecentlyAdded:
                return all.OrderByDescending(t => t.DateAdded).ThenByDescending(t => t.Id)
                    .Take(TrackSource.RecentLimit).Select(t => new TrackRow(t)).ToList();
            case TrackSource.RecentlyPlayed:
                return all.Where(t => t.LastPlayed != null).OrderByDescending(t => t.LastPlayed)
                    .Take(TrackSource.RecentLimit).Select(t => new TrackRow(t)).ToList();
            case TrackSource.Duplicates:
                return DuplicateFinder.Groups(all)
                    .SelectMany((group, i) => group.Select(t => new TrackRow(t, DuplicateGroup: i + 1))).ToList();
            case TrackSource.History:
            {
                var byId = all.ToDictionary(t => t.Id);
                var rows = new List<TrackRow>();
                using var cmd = Command("SELECT track_id, played_at FROM play_history ORDER BY played_at DESC LIMIT $n",
                    null, ("$n", TrackSource.HistoryLimit));
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    if (byId.TryGetValue(r.GetInt64(0), out var t)) rows.Add(new TrackRow(t, PlayedAt: r.GetDouble(1)));
                return rows;
            }
            case TrackSource.Folder(var folderId):
            {
                var folder = Folders().FirstOrDefault(f => f.Id == folderId);
                return folder == null ? [] : InFolderOrder(folderId, FolderPath.Inside(folder.Path, all, t => t.FilePath));
            }
            case TrackSource.Subfolder(var folderId, var path):
                return InFolderOrder(folderId, FolderPath.Inside(path, all, t => t.FilePath));
            case TrackSource.Playlist(var playlistId):
                return PlaylistRows(playlistId, all);
            case TrackSource.Album(var key, _, var within):
                return Rows(within, all).Where(r => !string.IsNullOrWhiteSpace(r.Track.Album) && Library.LibraryOverview.AlbumKey(r.Track) == key)
                    .DistinctBy(r => r.Track.Id)
                    .OrderBy(r => r.Track.DiscNumber ?? 0).ThenBy(r => r.Track.TrackNumber ?? 0).ThenBy(r => r.Track.FilePath, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new TrackRow(r.Track) { EntryId = r.EntryId }).ToList();
            default:
                return [];
        }
    }

    /// <summary>Свой порядок папки (перетаскиванием), затем остальные по пути — как на Mac.</summary>
    private List<TrackRow> InFolderOrder(long folderId, IEnumerable<Track> tracks)
    {
        var order = new Dictionary<long, int>();
        using (var cmd = Command("SELECT track_id, position FROM folder_track_order WHERE folder_id = $id", null, ("$id", folderId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) order[r.GetInt64(0)] = (int)r.GetInt64(1);
        return tracks
            .OrderBy(t => order.ContainsKey(t.Id) ? 0 : 1)
            .ThenBy(t => order.GetValueOrDefault(t.Id))
            .ThenBy(t => t.FilePath, StringComparer.Ordinal)
            .Select(t => new TrackRow(t)).ToList();
    }

    public void SetFavorite(IEnumerable<long> trackIds, bool favorite)
    {
        using var tx = C.BeginTransaction();
        foreach (var id in trackIds)
            Run("UPDATE tracks SET is_favorite = $v, date_modified = $now WHERE id = $id", tx,
                ("$v", favorite ? 1 : 0), ("$now", Now()), ("$id", id));
        tx.Commit();
    }

    public void SetRating(IEnumerable<long> trackIds, int rating)
    {
        object value = rating > 0 ? Math.Min(rating, 5) : DBNull.Value;
        using var tx = Begin();
        foreach (var id in trackIds)
            Run("UPDATE tracks SET rating = $v, date_modified = $now WHERE id = $id", tx,
                ("$v", value), ("$now", Now()), ("$id", id));
        tx.Commit();
    }

    /// <summary>
    /// Убирает треки из медиатеки (файлы на диске остаются). Путь запоминается в «убранных вручную» — проверка папок
    /// трек не возвращает (Mac 1.1.14); вернуть — явным добавлением файла или «Убраны вручную → Вернуть».
    /// </summary>
    public int RemoveTracks(IEnumerable<long> trackIds)
    {
        using var tx = C.BeginTransaction();
        var n = 0;
        var now = Now();
        foreach (var id in trackIds)
        {
            Run("INSERT OR REPLACE INTO hidden_tracks (path, hidden_at) SELECT file_path, $now FROM tracks WHERE id = $id", tx, ("$now", now), ("$id", id));
            n += Run("DELETE FROM tracks WHERE id = $id", tx, ("$id", id));
        }
        RenumberPlaylists(tx);
        tx.Commit();
        return n;
    }

    /// <summary>Убранные вручную: путь и когда (новые сверху).</summary>
    public IReadOnlyList<(string Path, double HiddenAt)> HiddenTracks()
    {
        var list = new List<(string, double)>();
        using var cmd = Command("SELECT path, hidden_at FROM hidden_tracks ORDER BY hidden_at DESC, path");
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetDouble(1)));
        return list;
    }

    public HashSet<string> HiddenPaths() => HiddenTracks().Select(h => h.Path).ToHashSet(FolderPath.Comparer);

    /// <summary>Вернуть: проверка папок снова добавит эти файлы.</summary>
    public int Unhide(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        var hidden = list.All(p => p.All(char.IsAscii)) ? [] : HiddenTracks();
        using var tx = C.BeginTransaction();
        var n = 0;
        foreach (var p in list)
        {
            var removed = Run(OperatingSystem.IsWindows() ? "DELETE FROM hidden_tracks WHERE path = $p COLLATE NOCASE" : "DELETE FROM hidden_tracks WHERE path = $p", tx, ("$p", p));
            // Убран под другой формой тех же букв, и такого файла нет, — это он же; соседний файл остаётся убранным.
            if (removed == 0 && !p.All(char.IsAscii)
                && hidden.Where(h => FolderPath.Same(h.Path, p)).ToList() is [var only] && FolderPath.SameEntry(only.Path, p))
                removed = Run("DELETE FROM hidden_tracks WHERE path = $p", tx, ("$p", only.Path));
            n += removed;
        }
        tx.Commit();
        return n;
    }

    /// <summary>Границы воспроизведения (null — с начала / до конца).</summary>
    public void SetPlaybackBounds(long trackId, double? start, double? end) =>
        Run("UPDATE tracks SET play_start = $s, play_end = $e, date_modified = $now WHERE id = $id",
            ("$s", (object?)start ?? DBNull.Value), ("$e", (object?)end ?? DBNull.Value), ("$now", Now()), ("$id", trackId));

    /// <summary>Треки, которым нужен расчёт громкости: без тегов ReplayGain, без расчёта и без прошлой ошибки.</summary>
    public IReadOnlyList<Track> TracksNeedingLoudness(IReadOnlyList<Track> all) =>
        all.Where(t => !t.IsMissing && t.RgTrackGain == null && t.RgAlbumGain == null && t.RgCalcTrackGain == null && t.RgCalcError == null).ToList();

    public void SetCalculatedReplayGain(long trackId, double? trackGain, double? trackPeak, double? albumGain, double? albumPeak, string? error) =>
        Run("""
            UPDATE tracks SET rg_calc_track_gain = $tg, rg_calc_track_peak = $tp, rg_calc_album_gain = $ag, rg_calc_album_peak = $ap,
                rg_calc_at = $now, rg_calc_error = $err WHERE id = $id
            """, ("$tg", (object?)trackGain ?? DBNull.Value), ("$tp", (object?)trackPeak ?? DBNull.Value),
            ("$ag", (object?)albumGain ?? DBNull.Value), ("$ap", (object?)albumPeak ?? DBNull.Value),
            ("$now", Now()), ("$err", (object?)error ?? DBNull.Value), ("$id", trackId));

    /// <summary>Теги только в медиатеке (трек CUE, форматы без записи тегов).</summary>
    public void UpdateTags(long trackId, IReadOnlyDictionary<Tags.TagField, string?> values)
    {
        foreach (var (field, raw) in values)
        {
            var value = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
            var (column, parsed) = field switch
            {
                Tags.TagField.Title => ("title", (object?)(value ?? "Без названия")),
                Tags.TagField.Artist => ("artist", value),
                Tags.TagField.Album => ("album", value),
                Tags.TagField.AlbumArtist => ("album_artist", value),
                Tags.TagField.Genre => ("genre", value),
                Tags.TagField.Year => ("year", value == null ? null : int.Parse(value, CultureInfo.InvariantCulture)),
                Tags.TagField.TrackNumber => ("track_number", value == null ? null : int.Parse(value, CultureInfo.InvariantCulture)),
                Tags.TagField.DiscNumber => ("disc_number", value == null ? null : int.Parse(value, CultureInfo.InvariantCulture)),
                Tags.TagField.Bpm => ("bpm", value == null ? null : double.Parse(value.Replace(',', '.'), CultureInfo.InvariantCulture)),
                Tags.TagField.Key => ("musical_key", value),
                Tags.TagField.Comment => ("comment", value),
                Tags.TagField.Composer => ("composer", value),
                Tags.TagField.Grouping => ("grouping", value),
                _ => throw new ArgumentOutOfRangeException(nameof(values)),
            };
            Run($"UPDATE tracks SET {column} = $v, date_modified = $now WHERE id = $id", ("$v", parsed ?? DBNull.Value), ("$now", Now()), ("$id", trackId));
            if (field == Tags.TagField.Key)
                Run("UPDATE tracks SET camelot_key = $c WHERE id = $id", ("$c", (object?)Camelot.FromKey(value) ?? DBNull.Value), ("$id", trackId));
        }
    }

    public void SetArtworkPath(long trackId, string? path) =>
        Run("UPDATE tracks SET artwork_path = $p WHERE id = $id", ("$p", (object?)path ?? DBNull.Value), ("$id", trackId));

    // ── Сверка с диском ───────────────────────────────────────────────────────

    /// <summary>Треки, сохранённые в базе, — только то, что нужно для сверки с диском.</summary>
    public IReadOnlyList<StoredFile> StoredFiles()
    {
        using var cmd = Command("SELECT id, file_path, folder_id, file_size, file_modified, is_missing FROM tracks");
        using var r = cmd.ExecuteReader();
        var list = new List<StoredFile>();
        while (r.Read())
            list.Add(new StoredFile(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt64(2),
                r.GetInt64(3), Dbl(r, 4), r.GetInt64(5) != 0));
        return list;
    }

    /// <summary>
    /// Файл переехал (та же запись, история и анализ сохраняются). У трека из CUE меняются и пути образа и листа —
    /// иначе после переноса папки он не играл бы (как на Mac 1.1.8).
    /// </summary>
    public void MoveTrack(long trackId, string newPath, long folderId, SqliteTransaction? tx = null, string? mediaPath = null, string? cuePath = null) =>
        Run("UPDATE tracks SET file_path = $p, folder_id = $f, is_missing = 0, date_modified = $now, " +
            "media_path = CASE WHEN media_path IS NULL THEN NULL ELSE COALESCE($m, media_path) END, " +
            "cue_path = CASE WHEN cue_path IS NULL THEN NULL ELSE COALESCE($c, cue_path) END WHERE id = $id", tx,
            ("$p", newPath), ("$f", folderId), ("$now", Now()), ("$id", trackId),
            ("$m", (object?)mediaPath ?? DBNull.Value), ("$c", (object?)cuePath ?? DBNull.Value));

    /// <summary>Переписать только дату сверки (запись старой версии, файл не менялся): анализ и теги не трогаются.</summary>
    public void SetFileModified(long trackId, double? modified, SqliteTransaction? tx = null)
    {
        using var cmd = Command("UPDATE tracks SET file_modified = $m WHERE id = $id", tx);
        cmd.Parameters.AddWithValue("$m", (object?)modified ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", trackId);
        cmd.ExecuteNonQuery();
    }

    public void SetMissing(long trackId, bool missing, SqliteTransaction? tx = null) =>
        Run("UPDATE tracks SET is_missing = $m WHERE id = $id", tx, ("$m", missing ? 1 : 0), ("$id", trackId));

    /// <summary>Убирает из медиатеки все треки с пометкой «отсутствует».</summary>
    public int RemoveMissing()
    {
        using var tx = C.BeginTransaction();
        var n = Run("DELETE FROM tracks WHERE is_missing = 1", tx);
        RenumberPlaylists(tx);
        tx.Commit();
        return n;
    }

    public void RecordScan(long? folderId, double startedAt, int found, int added, int updated, int failed, string status) =>
        Run("""
            INSERT INTO scan_history (folder_id, started_at, finished_at, files_found, files_added, files_updated, files_failed, status)
            VALUES ($f, $s, $e, $found, $added, $updated, $failed, $status)
            """, ("$f", (object?)folderId ?? DBNull.Value), ("$s", startedAt), ("$e", Now()), ("$found", found),
            ("$added", added), ("$updated", updated), ("$failed", failed), ("$status", status));

    public SqliteTransaction BeginTransaction() => C.BeginTransaction();

    // ── История ───────────────────────────────────────────────────────────────

    /// <summary>Отметка воспроизведения: счётчик, время, запись в историю (как в macOS-версии).</summary>
    /// <summary>Засчитанное прослушивание (как <c>recordPlayback</c> на Mac): счётчик, дата, запись истории. Возвращает id записи.</summary>
    /// <param name="origin">Откуда трек зазвучал: manual, queue, automix.</param>
    /// <param name="mixMode">Режим перехода (beatmatch, gapless…), если трек вступил переходом.</param>
    /// <returns>Номер записи истории; null — трека в медиатеке уже нет (его убрали, пока он играл).</returns>
    public long? RecordPlay(long trackId, string origin = "manual", string? mixMode = null, double listened = 0)
    {
        using var tx = C.BeginTransaction();
        var now = Now();
        if (Run("UPDATE tracks SET play_count = play_count + 1, last_played = $now WHERE id = $id", tx, ("$now", now), ("$id", trackId)) == 0) return null;
        Run("INSERT INTO play_history (track_id, played_at, listened_seconds, origin, mix_mode) VALUES ($id, $now, $l, $origin, $mode)", tx,
            ("$now", now), ("$id", trackId), ("$l", Math.Max(listened, 0)), ("$origin", origin), ("$mode", (object?)mixMode ?? DBNull.Value));
        using var last = Command("SELECT last_insert_rowid()", tx);
        var id = Convert.ToInt64(last.ExecuteScalar(), CultureInfo.InvariantCulture);
        tx.Commit();
        return id;
    }

    /// <summary>Сколько секунд трек слушали (после засчитывания прослушивание продолжается).</summary>
    public void UpdateListened(long historyId, double seconds) =>
        Run("UPDATE play_history SET listened_seconds = $s WHERE id = $id", ("$s", Math.Max(seconds, 0)), ("$id", historyId));

    /// <summary>Очистить историю (и переходы); счётчики треков — только если <paramref name="resetCounters"/>.</summary>
    public void ClearHistory(bool resetCounters)
    {
        using var tx = C.BeginTransaction();
        Run("DELETE FROM play_history", tx);
        Run("DELETE FROM playback_transitions", tx);
        if (resetCounters) Run("UPDATE tracks SET play_count = 0, last_played = NULL", tx);
        tx.Commit();
    }

    /// <summary>История переходов автосведения (таблица playback_transitions, как на Mac).</summary>
    public void RecordTransition(long? fromTrackId, long toTrackId, string mode) =>
        Run("INSERT INTO playback_transitions (played_at, from_track_id, to_track_id, mode) VALUES ($now, $from, $to, $mode)",
            ("$now", Now()), ("$from", (object?)fromTrackId ?? DBNull.Value), ("$to", toTrackId), ("$mode", mode));

    // ── Настройки ─────────────────────────────────────────────────────────────

    public string? Setting(string key) =>
        Scalar("SELECT value FROM settings WHERE key = $k", ("$k", key)) as string;

    public void SetSetting(string key, string value) =>
        Run("INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ("$k", key), ("$v", value));

    // ── Служебное ─────────────────────────────────────────────────────────────

    /// <summary>Позиции в плейлистах без дыр после удаления треков (как <c>renumberAllPlaylists</c> на Mac).</summary>
    private void RenumberPlaylists(SqliteTransaction tx) =>
        // Один проход, а не подсчёт для каждой строки: на плейлисте в 25 000 треков прежний запрос шёл 14 с, а Корзина
        // вызывает его после каждого файла (ревью W13).
        Run("""
            UPDATE playlist_tracks SET position = n.place
            FROM (SELECT id, ROW_NUMBER() OVER (PARTITION BY playlist_id ORDER BY position, id) - 1 AS place FROM playlist_tracks) AS n
            WHERE n.id = playlist_tracks.id AND playlist_tracks.position <> n.place
            """, tx);

    private SqliteCommand Command(string sql, SqliteTransaction? tx = null, params (string Name, object Value)[] args)
    {
        var cmd = C.CreateCommand(); // идущую транзакцию соединения команда берёт сама (см. Atomically)
        if (tx != null) cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    /// <summary>
    /// Проверка при открытии (как Mac <c>openVerifiedConnection</c>): <c>PRAGMA quick_check</c> читает все страницы
    /// (аудит 08.12: <c>COUNT(*)</c> считал по самому маленькому индексу, и повреждённые строки треков не замечались).
    /// Замечания — сначала пересборка индексов на месте (испорченный индекс не стоит всей медиатеки); не помогло —
    /// исключение SQLITE_CORRUPT, дальше спасение данных. Временные ошибки (занята, диск, нет доступа) — как есть.
    /// </summary>
    public void CheckReadable()
    {
        var details = QuickCheck();
        if (details == null) return;
        try { Run("REINDEX"); }
        catch (SqliteException ex) when (ex.SqliteErrorCode is not (3 or 5 or 6 or 8 or 10 or 13 or 14))
        {
            // REINDEX откатился (например, дубли под сломанным уникальным индексом) — повторной проверке не верим.
            throw new SqliteException($"Медиатека повреждена ({details}); пересборка индексов не удалась: {ex.Message}", 11);
        }
        if (QuickCheck() is { } still) throw new SqliteException($"Медиатека повреждена: {still}", 11);
        AppLog.Warn($"Медиатека: замечания проверки ({details}) устранены пересборкой индексов");
    }

    /// <summary>null — «ok»; иначе первые замечания проверки.</summary>
    private string? QuickCheck()
    {
        using var cmd = Command("PRAGMA quick_check(5)");
        using var reader = cmd.ExecuteReader();
        var lines = new List<string>();
        while (reader.Read()) lines.Add(reader.GetString(0));
        return lines is ["ok"] ? null : string.Join("; ", lines);
    }

    private int Run(string sql, params (string Name, object Value)[] args) => Run(sql, null, args);

    private int Run(string sql, SqliteTransaction? tx, params (string Name, object Value)[] args)
    {
        using var cmd = Command(sql, tx, args);
        return cmd.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params (string Name, object Value)[] args)
    {
        using var cmd = Command(sql, null, args);
        return cmd.ExecuteScalar();
    }

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static int? Int(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : (int)r.GetInt64(i);
    private static double? Dbl(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
}

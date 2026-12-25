using System.Globalization;
using Donskikh.Core.Models;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>
/// Списки (0.22.0, как на Mac): свой порядок папки, перенос записей между плейлистами, плейлист «Отбор»,
/// нечитаемые файлы.
/// </summary>
public sealed partial class LibraryRepository
{
    // ── Свой порядок папки ────────────────────────────────────────────────────

    /// <summary>
    /// Свой порядок треков папки (перетаскиванием в списке папки); пустой список — «Вернуть порядок по имени файла».
    /// Файлы на диске не трогаются.
    /// </summary>
    public void SetFolderOrder(long folderId, IReadOnlyList<long> trackIds)
    {
        using var tx = C.BeginTransaction();
        Run("DELETE FROM folder_track_order WHERE folder_id = $f", tx, ("$f", folderId));
        var position = 0;
        foreach (var id in trackIds.Distinct())
            Run("INSERT OR IGNORE INTO folder_track_order (folder_id, track_id, position) SELECT $f, id, $p FROM tracks WHERE id = $t", tx,
                ("$f", folderId), ("$t", id), ("$p", position++));
        tx.Commit();
    }

    /// <summary>Есть ли у папки свой порядок.</summary>
    public bool HasFolderOrder(long folderId) =>
        Convert.ToInt64(Scalar("SELECT COUNT(*) FROM folder_track_order WHERE folder_id = $f", ("$f", folderId)), CultureInfo.InvariantCulture) > 0;

    /// <summary>
    /// Порядок показан для подпапки: места, которые её треки занимают в общем порядке папки, заполняются ими
    /// в новом порядке — остальные треки папки не сдвигаются (как <c>merge(subOrder:into:)</c> на Mac).
    /// </summary>
    public static List<long> MergeSubOrder(IReadOnlyList<long> subOrder, IReadOnlyList<long> whole)
    {
        var members = subOrder.ToHashSet();
        using var next = subOrder.GetEnumerator();
        return whole.Select(id => members.Contains(id) ? (next.MoveNext() ? next.Current : id) : id).ToList();
    }

    /// <summary>Треки папки или её подпапки в показанном порядке (для «папка на плейлист»).</summary>
    public IReadOnlyList<long> FolderTrackIds(long folderId, string? subPath, IReadOnlyList<Track> all) =>
        Rows(subPath == null ? new TrackSource.Folder(folderId) : new TrackSource.Subfolder(folderId, subPath), all)
            .Select(r => r.Track.Id).ToList();

    // ── Плейлисты ─────────────────────────────────────────────────────────────

    /// <summary>
    /// «Перенести в плейлист»: записи уходят из <paramref name="fromPlaylist"/> в конец <paramref name="toPlaylist"/>
    /// (в их порядке). Записи чужих плейлистов (вложенных) не трогаются. Возвращает, сколько перенесено.
    /// </summary>
    public int TransferPlaylistEntries(IReadOnlyCollection<long> entryIds, long fromPlaylist, long toPlaylist)
    {
        if (fromPlaylist == toPlaylist || entryIds.Count == 0) return 0;
        using var tx = C.BeginTransaction();
        var wanted = entryIds.ToHashSet();
        var moving = new List<(long Entry, long Track)>();
        using (var cmd = Command("SELECT id, track_id FROM playlist_tracks WHERE playlist_id = $p ORDER BY position, id", tx, ("$p", fromPlaylist)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (wanted.Contains(r.GetInt64(0))) moving.Add((r.GetInt64(0), r.GetInt64(1)));
        if (moving.Count == 0) return 0;
        var next = Convert.ToInt64(Scalar("SELECT COALESCE(MAX(position), -1) + 1 FROM playlist_tracks WHERE playlist_id = $p", tx, ("$p", toPlaylist)),
            CultureInfo.InvariantCulture);
        foreach (var (entry, _) in moving)
            Run("UPDATE playlist_tracks SET playlist_id = $to, position = $pos WHERE id = $e", tx, ("$to", toPlaylist), ("$pos", next++), ("$e", entry));
        Renumber(fromPlaylist, tx);
        var now = Now();
        Run("UPDATE playlists SET modified_at = $now WHERE id IN ($a, $b)", tx, ("$now", now), ("$a", fromPlaylist), ("$b", toPlaylist));
        tx.Commit();
        return moving.Count;
    }

    /// <summary>
    /// Плейлист «Отбор» (вид «Отбор», клавиша S): запомненный номер, иначе обычный верхнего уровня с этим именем;
    /// нет — создаётся (если <paramref name="create"/>). Номер хранится в настройках — после смены языка тот же плейлист.
    /// </summary>
    public long? SelectionPlaylistId(string name, bool create)
    {
        const string Key = "win.selectionPlaylist";
        if (long.TryParse(Setting(Key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stored)
            && Scalar("SELECT id FROM playlists WHERE id = $id AND smart_rules_json IS NULL", ("$id", stored)) is long) return stored;
        if (Scalar("SELECT id FROM playlists WHERE name = $n AND parent_id IS NULL AND smart_rules_json IS NULL ORDER BY id LIMIT 1", ("$n", name)) is long existing)
        {
            SetSetting(Key, existing.ToString(CultureInfo.InvariantCulture));
            return existing;
        }
        if (!create) return null;
        var id = CreatePlaylist(name);
        SetSetting(Key, id.ToString(CultureInfo.InvariantCulture));
        return id;
    }

    /// <summary>Треки плейлиста (свои записи, без вложенных).</summary>
    public HashSet<long> PlaylistTrackIdSet(long playlistId) => PlaylistOwnTrackIds(playlistId).ToHashSet();

    /// <summary>Положить трек в плейлист или убрать все его записи оттуда. Возвращает, лежит ли он там теперь.</summary>
    public bool TogglePlaylistTrack(long playlistId, long trackId)
    {
        var entries = new List<long>();
        using (var cmd = Command("SELECT id FROM playlist_tracks WHERE playlist_id = $p AND track_id = $t", null, ("$p", playlistId), ("$t", trackId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) entries.Add(r.GetInt64(0));
        if (entries.Count == 0)
        {
            AppendToPlaylist(playlistId, [trackId]);
            return true;
        }
        RemovePlaylistEntries(entries);
        return false;
    }

    // ── Нечитаемые файлы ──────────────────────────────────────────────────────

    public sealed record UnreadableFile(string Path, string Reason, bool NoAudio, double NotedAt);

    /// <summary>Файлы, которые плеер не смог прочитать (повреждены, недокачаны, нет доступа) — новые сверху.</summary>
    public IReadOnlyList<UnreadableFile> UnreadableFiles()
    {
        var list = new List<UnreadableFile>();
        using var cmd = Command("SELECT path, reason, no_audio, noted_at FROM unreadable_files ORDER BY noted_at DESC, path");
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new UnreadableFile(r.GetString(0), r.GetString(1), r.GetInt64(2) != 0, r.GetDouble(3)));
        return list;
    }

    /// <summary>Запомнить нечитаемый файл (размер и время изменения — чтобы узнать, когда его заменят).</summary>
    public void NoteUnreadable(string path, long size, double? modified, string reason, SqliteTransaction? tx = null) =>
        Run("""
            INSERT INTO unreadable_files (path, file_size, file_modified, reason, no_audio, noted_at) VALUES ($p, $s, $m, $r, 0, $now)
            ON CONFLICT(path) DO UPDATE SET file_size = excluded.file_size, file_modified = excluded.file_modified,
                reason = excluded.reason, noted_at = excluded.noted_at
            """, tx, ("$p", path), ("$s", size), ("$m", (object?)modified ?? DBNull.Value), ("$r", reason), ("$now", Now()));

    /// <summary>Файл прочитался (исправили или заменили) — из списка нечитаемых он уходит.</summary>
    public void ForgetUnreadable(string path, SqliteTransaction? tx = null) =>
        Run("DELETE FROM unreadable_files WHERE path = $p", tx, ("$p", path));

    /// <summary>Записи о файлах, которых больше нет на диске, — убрать (список не копит удалённое).</summary>
    public int ForgetVanishedUnreadable()
    {
        var gone = UnreadableFiles().Where(f => !File.Exists(f.Path)).Select(f => f.Path).ToList();
        foreach (var p in gone) ForgetUnreadable(p);
        return gone.Count;
    }
}

using System.Globalization;
using Donskikh.Core.Library;

namespace Donskikh.Core.Database;

/// <summary>«Найти треки…»: плейлист из найденного и дочитанные коды ISRC.</summary>
public sealed partial class LibraryRepository
{
    /// <summary>Созданный плейлист и сколько треков в него не попало: их уже нет в медиатеке.</summary>
    public sealed record FilledPlaylist(long Id, string Name, int Added, int Skipped);

    /// <summary>
    /// Плейлист сразу с треками — одной транзакцией, чтобы при ошибке не оставался пустой (Codex §119).
    /// null — ни одного из треков в медиатеке уже нет, плейлист не создан.
    /// </summary>
    public FilledPlaylist? CreateFilledPlaylist(string name, IReadOnlyList<long> trackIds)
    {
        name = name.Trim();
        using var tx = C.BeginTransaction();
        var now = Now();
        Run("""
            INSERT INTO playlists (name, created_at, modified_at, sort_index)
            VALUES ($name, $now, $now, (SELECT COALESCE(MAX(sort_index), 0) + 1 FROM playlists))
            """, tx, ("$name", name), ("$now", now));
        var id = Convert.ToInt64(Scalar("SELECT last_insert_rowid()", tx), CultureInfo.InvariantCulture);
        var added = 0;
        foreach (var track in trackIds)
            added += Run("INSERT INTO playlist_tracks (playlist_id, track_id, position) SELECT $p, id, $pos FROM tracks WHERE id = $t", tx,
                ("$p", id), ("$t", track), ("$pos", added));
        if (added == 0) return null; // транзакция откатится сама
        tx.Commit();
        return new FilledPlaylist(id, name, added, trackIds.Count - added);
    }

    /// <summary>
    /// Записывает дочитанные ISRC: только пустые и только если за время чтения строку не обновила проверка папок.
    /// Остальные поля не трогаются. Возвращает записанное.
    /// </summary>
    public IReadOnlyDictionary<long, string> SaveIsrc(IReadOnlyList<IsrcBackfill.Found> found)
    {
        var saved = new Dictionary<long, string>();
        using var tx = C.BeginTransaction();
        foreach (var f in found)
            if (Run("UPDATE tracks SET isrc = $c WHERE id = $id AND isrc IS NULL AND file_modified IS $m AND file_size = $s", tx,
                    ("$c", f.Isrc), ("$id", f.TrackId), ("$m", (object?)f.FileModified ?? DBNull.Value), ("$s", f.FileSize)) > 0)
                saved[f.TrackId] = f.Isrc;
        tx.Commit();
        return saved;
    }

    private const string GridRereadKey = "win.seratoGridTimeline";

    /// <summary>Треки, чью сетку Serato надо перечитать (см. <c>win_grid_reread</c>). Первый вызов составляет список.</summary>
    public IReadOnlyList<(long Id, string Path)> SeratoGridsToReread()
    {
        if (Setting(GridRereadKey) == null)
        {
            using var tx = C.BeginTransaction();
            Run("INSERT OR IGNORE INTO win_grid_reread SELECT id FROM tracks WHERE serato_first_beat IS NOT NULL AND media_path IS NULL AND lower(file_path) LIKE '%.mp3'", tx);
            Run("INSERT OR REPLACE INTO settings (key, value) VALUES ($k, '1')", tx, ("$k", GridRereadKey));
            tx.Commit();
        }
        using var cmd = Command("SELECT t.id, t.file_path FROM win_grid_reread g JOIN tracks t ON t.id = g.track_id");
        using var r = cmd.ExecuteReader();
        var list = new List<(long, string)>();
        while (r.Read()) list.Add((r.GetInt64(0), r.GetString(1)));
        return list;
    }

    /// <summary>Сетки прочитаны заново; ненайденный файл в списке остаётся — до следующего запуска.</summary>
    public void SaveSeratoGrids(IReadOnlyList<(long Id, DJ.SeratoTags.Grid? Grid)> grids)
    {
        using var tx = C.BeginTransaction();
        foreach (var (id, grid) in grids)
        {
            Run("UPDATE tracks SET serato_bpm = $b, serato_first_beat = $f WHERE id = $id", tx,
                ("$b", (object?)grid?.Bpm ?? DBNull.Value), ("$f", (object?)grid?.FirstBeat ?? DBNull.Value), ("$id", id));
            Run("DELETE FROM win_grid_reread WHERE track_id = $id", tx, ("$id", id));
        }
        tx.Commit();
    }
}

using System.Globalization;
using Donskikh.Core.Models;
using Donskikh.Core.Playlists;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>Плейлисты — как <c>PlaylistRepository.swift</c>: обычные, умные, вложенные; позиции без дыр.</summary>
public sealed partial class LibraryRepository
{
    public IReadOnlyList<Playlist> Playlists()
    {
        var list = new List<Playlist>();
        using (var cmd = Command("""
            SELECT p.id, p.name, p.created_at, p.modified_at, p.sort_index, p.parent_id, p.smart_rules_json,
                   (SELECT COUNT(*) FROM playlist_tracks pt WHERE pt.playlist_id = p.id)
            FROM playlists p ORDER BY p.sort_index, p.name COLLATE NOCASE
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                list.Add(new Playlist(r.GetInt64(0), r.GetString(1), r.GetDouble(2), r.GetDouble(3), (int)r.GetInt64(4),
                    r.IsDBNull(5) ? null : r.GetInt64(5), Str(r, 6), (int)r.GetInt64(7)));
        }
        // У умного плейлиста число — сколько треков подходит под правила сейчас.
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].SmartRulesJson is not { } json) continue;
            try { list[i] = list[i] with { TrackCount = SmartTrackIds(SmartPlaylistDefinition.FromJson(json)).Count }; }
            catch (Exception ex) when (ex is SmartPlaylistSql.InvalidRuleException or System.Text.Json.JsonException or SqliteException)
            {
                list[i] = list[i] with { TrackCount = 0 };
            }
        }
        return list;
    }

    public long CreatePlaylist(string name, long? parentId = null, SmartPlaylistDefinition? smart = null)
    {
        var now = Now();
        Run("""
            INSERT INTO playlists (name, created_at, modified_at, sort_index, parent_id, smart_rules_json)
            VALUES ($name, $now, $now, (SELECT COALESCE(MAX(sort_index), 0) + 1 FROM playlists), $parent, $smart)
            """, ("$name", name.Trim()), ("$now", now), ("$parent", (object?)parentId ?? DBNull.Value),
            ("$smart", (object?)smart?.ToJson() ?? DBNull.Value));
        return Convert.ToInt64(Scalar("SELECT last_insert_rowid()"), CultureInfo.InvariantCulture);
    }

    public void RenamePlaylist(long id, string name) =>
        Run("UPDATE playlists SET name = $n, modified_at = $now WHERE id = $id", ("$n", name.Trim()), ("$now", Now()), ("$id", id));

    public SmartPlaylistDefinition? SmartDefinition(long id) =>
        Scalar("SELECT smart_rules_json FROM playlists WHERE id = $id", ("$id", id)) is string json
            ? SmartPlaylistDefinition.FromJson(json) : null;

    public void SetSmartDefinition(long id, SmartPlaylistDefinition? definition) =>
        Run("UPDATE playlists SET smart_rules_json = $j, modified_at = $now WHERE id = $id",
            ("$j", (object?)definition?.ToJson() ?? DBNull.Value), ("$now", Now()), ("$id", id));

    /// <summary>Убрать подпапку: её записи — в конец <paramref name="into"/>, вложенные подпапки — на уровень выше.</summary>
    public void DissolvePlaylist(long id, long into)
    {
        IReadOnlyList<long> entries;
        using (var tx = Begin()) { entries = EntryIds(id, tx).ToList(); tx.Commit(); }
        MoveEntriesTo(into, entries, null);
        DeletePlaylist(id);
    }

    /// <summary>Удаляет плейлист; вложенные поднимаются на его уровень (как на Mac).</summary>
    public void DeletePlaylist(long id)
    {
        using var tx = Begin();
        Run("UPDATE playlists SET parent_id = (SELECT parent_id FROM playlists WHERE id = $id) WHERE parent_id = $id", tx, ("$id", id));
        Run("DELETE FROM sidebar_pins WHERE kind = 'playlist' AND ref = $ref", tx, ("$ref", id.ToString(CultureInfo.InvariantCulture)));
        Run("DELETE FROM playlists WHERE id = $id", tx, ("$id", id));
        tx.Commit();
    }

    /// <summary>
    /// Удаляет плейлист вместе со всеми вложенными (Mac 1.1.13: раньше вложенные поднимались в корень и папка
    /// «не удалялась»). Треки остаются в медиатеке. Возвращает, сколько плейлистов удалено.
    /// </summary>
    public int DeletePlaylistWithNested(long id)
    {
        var all = Subtree(id).ToList();
        using var tx = Begin();
        foreach (var p in all)
        {
            Run("DELETE FROM sidebar_pins WHERE kind = 'playlist' AND ref = $ref", tx, ("$ref", p.ToString(CultureInfo.InvariantCulture)));
            Run("DELETE FROM playlist_tracks WHERE playlist_id = $id", tx, ("$id", p));
        }
        // Связи с родителем снимаются заранее — порядок удаления внутри поддерева не важен.
        foreach (var p in all) Run("UPDATE playlists SET parent_id = NULL WHERE id = $id", tx, ("$id", p));
        foreach (var p in all) Run("DELETE FROM playlists WHERE id = $id", tx, ("$id", p));
        tx.Commit();
        return all.Count;
    }

    /// <summary>Переносит плейлист внутрь другого (null — на верхний уровень). Внутрь самого себя или потомка — нельзя.</summary>
    public bool SetPlaylistParent(long id, long? parentId)
    {
        if (parentId is { } p && Subtree(id).Contains(p)) return false;
        Run("UPDATE playlists SET parent_id = $p, sort_index = (SELECT COALESCE(MAX(sort_index), 0) + 1 FROM playlists) WHERE id = $id",
            ("$p", (object?)parentId ?? DBNull.Value), ("$id", id));
        return true;
    }

    public void ReorderPlaylists(IReadOnlyList<long> ids)
    {
        using var tx = Begin();
        for (var i = 0; i < ids.Count; i++) Run("UPDATE playlists SET sort_index = $i WHERE id = $id", tx, ("$i", i), ("$id", ids[i]));
        tx.Commit();
    }

    /// <summary>
    /// «Упорядочить плейлисты по имени» (Mac 1.1.15): все уровни по алфавиту (числа по значению), одной транзакцией.
    /// Возвращает прежний порядок — для «Вернуть прежний порядок плейлистов»; null — уже по имени, ничего не менялось
    /// (как Mac: повторная сортировка не затирает настоящий прежний порядок). Одинаковые имена — в прежнем порядке.
    /// </summary>
    public IReadOnlyList<long>? SortPlaylistsByName()
    {
        var playlists = Playlists();
        var before = playlists.Select(p => p.Id).ToList();
        var sorted = playlists.OrderBy(p => p.Name, Library.NaturalComparer.Instance).Select(p => p.Id).ToList();
        // Порядок важен внутри каждого уровня; уже по имени везде — ничего не делаем.
        if (playlists.GroupBy(p => p.ParentId).All(g => g.Select(p => p.Id).SequenceEqual(
                g.OrderBy(p => p.Name, Library.NaturalComparer.Instance).Select(p => p.Id)))) return null;
        ReorderPlaylists(sorted);
        return before;
    }

    /// <summary>Итог записи в плейлист «Открытые из Проводника».</summary>
    public sealed record OpenedResult(long PlaylistId, bool Created, IReadOnlyList<long> Entries, bool WasEditedByUser);

    /// <summary>
    /// «Открытые из Проводника» — перенос <c>recordFinderOpen</c> Mac 1.1.12 (одна транзакция): плейлист по сохранённому
    /// номеру (обычный), иначе новый; в начале запуска (<paramref name="startsSession"/>) очищается, только если его не
    /// правили вручную; новые треки дописываются в конец без повторов, ручные добавления и порядок не трогаются; треки,
    /// которых уже нет в медиатеке, пропускаются. Плеер в Windows всегда один, поэтому сеанс — это запуск программы.
    /// </summary>
    public OpenedResult RecordOpened(IReadOnlyList<long> trackIds, string name, bool startsSession)
    {
        using var tx = Begin();
        string? Get(string key) => Scalar("SELECT value FROM settings WHERE key = $k", tx, ("$k", key)) as string;
        void Put(string key, string value) => Run("INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", tx, ("$k", key), ("$v", value));
        long? stored = long.TryParse(Get("win.opened.id"), out var sid) ? sid : null;
        List<long>? lastWritten = null;
        try { if (Get("win.opened.last") is { } last) lastWritten = System.Text.Json.JsonSerializer.Deserialize<List<long>>(last); }
        catch (System.Text.Json.JsonException) { } // повреждённая настройка — как будто записи не было
        var previouslyEdited = Get("win.opened.edited") == "1";
        long? id = stored is { } st && Convert.ToInt64(Scalar("SELECT COUNT(*) FROM playlists WHERE id = $id AND smart_rules_json IS NULL", tx, ("$id", st)), CultureInfo.InvariantCulture) > 0 ? st : null;
        var created = false;
        if (id == null)
        {
            var now = Now();
            Run("""
                INSERT INTO playlists (name, created_at, modified_at, sort_index, parent_id)
                VALUES ($name, $now, $now, (SELECT COALESCE(MAX(sort_index), 0) + 1 FROM playlists), NULL)
                """, tx, ("$name", name), ("$now", now));
            id = Convert.ToInt64(Scalar("SELECT last_insert_rowid()", tx), CultureInfo.InvariantCulture);
            created = true;
        }
        var pid = id.Value;
        List<long> Entries()
        {
            var list = new List<long>();
            using var cmd = Command("SELECT track_id FROM playlist_tracks WHERE playlist_id = $p ORDER BY position, id", tx, ("$p", pid));
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetInt64(0));
            return list;
        }
        HashSet<long> Existing(IEnumerable<long> ids)
        {
            var known = new HashSet<long>();
            foreach (var t in ids.Distinct())
                if (Scalar("SELECT 1 FROM tracks WHERE id = $t", tx, ("$t", t)) != null) known.Add(t);
            return known;
        }
        var current = Entries();
        // Записи удалённых из медиатеки треков уходят каскадом — это не ручная правка (аудит Claude 1.1.12, А5).
        List<long>? expected = stored == null || lastWritten == null ? null : lastWritten.Where(Existing(lastWritten).Contains).ToList();
        var edited = !created && (previouslyEdited || (expected != null ? !expected.SequenceEqual(current) : current.Count > 0));
        if (startsSession && !created && !edited && current.Count > 0)
        {
            Run("DELETE FROM playlist_tracks WHERE playlist_id = $p", tx, ("$p", pid));
            current = [];
        }
        var known = Existing(trackIds);
        var present = new HashSet<long>(current);
        var added = trackIds.Where(t => known.Contains(t) && present.Add(t)).ToList();
        if (added.Count > 0)
        {
            var next = Convert.ToInt64(Scalar("SELECT COALESCE(MAX(position), -1) + 1 FROM playlist_tracks WHERE playlist_id = $p", tx, ("$p", pid)), CultureInfo.InvariantCulture);
            foreach (var t in added)
                Run("INSERT INTO playlist_tracks (playlist_id, track_id, position) VALUES ($p, $t, $pos)", tx, ("$p", pid), ("$t", t), ("$pos", next++));
            Run("UPDATE playlists SET modified_at = $now WHERE id = $p", tx, ("$now", Now()), ("$p", pid));
        }
        var final = Entries();
        var wasEdited = edited && current.Count > 0;
        Put("win.opened.id", pid.ToString(CultureInfo.InvariantCulture));
        Put("win.opened.last", System.Text.Json.JsonSerializer.Serialize(final));
        Put("win.opened.edited", wasEdited ? "1" : "0");
        tx.Commit();
        return new OpenedResult(pid, created, final, wasEdited);
    }

    /// <summary>Добавляет треки в конец плейлиста. Возвращает, сколько добавлено.</summary>
    public int AppendToPlaylist(long playlistId, IReadOnlyList<long> trackIds)
    {
        if (trackIds.Count == 0) return 0;
        using var tx = Begin();
        var next = Convert.ToInt64(Scalar("SELECT COALESCE(MAX(position), -1) + 1 FROM playlist_tracks WHERE playlist_id = $p", tx, ("$p", playlistId)),
            CultureInfo.InvariantCulture);
        foreach (var id in trackIds)
            Run("INSERT INTO playlist_tracks (playlist_id, track_id, position) VALUES ($p, $t, $pos)", tx,
                ("$p", playlistId), ("$t", id), ("$pos", next++));
        Run("UPDATE playlists SET modified_at = $now WHERE id = $p", tx, ("$now", Now()), ("$p", playlistId));
        tx.Commit();
        return trackIds.Count;
    }

    /// <summary>
    /// Вставляет треки перед записью <paramref name="beforeEntry"/>; её нет или она из вложенного плейлиста — в конец.
    /// Возвращает номера новых записей.
    /// </summary>
    public IReadOnlyList<long> InsertIntoPlaylist(long playlistId, IReadOnlyList<long> trackIds, long? beforeEntry)
    {
        if (trackIds.Count == 0) return [];
        using var tx = Begin();
        var entries = EntryIds(playlistId, tx).ToList();
        var at = beforeEntry is { } before ? entries.IndexOf(before) : -1;
        if (at < 0) at = entries.Count;
        var added = new List<long>(trackIds.Count);
        foreach (var id in trackIds)
        {
            Run("INSERT INTO playlist_tracks (playlist_id, track_id, position) VALUES ($p, $t, $pos)", tx,
                ("$p", playlistId), ("$t", id), ("$pos", entries.Count + added.Count));
            added.Add(Convert.ToInt64(Scalar("SELECT last_insert_rowid()", tx), CultureInfo.InvariantCulture));
        }
        entries.InsertRange(at, added);
        for (var i = at; i < entries.Count; i++) Run("UPDATE playlist_tracks SET position = $i WHERE id = $e", tx, ("$i", i), ("$e", entries[i]));
        Run("UPDATE playlists SET modified_at = $now WHERE id = $p", tx, ("$now", Now()), ("$p", playlistId));
        tx.Commit();
        return added;
    }

    /// <summary>Собственные записи плейлиста по порядку (без вложенных; повторы сохраняются) — для выгрузки в DJ-программы.</summary>
    public IReadOnlyList<long> PlaylistOwnTrackIds(long playlistId)
    {
        using var cmd = Command("SELECT track_id FROM playlist_tracks WHERE playlist_id = $p ORDER BY position, id", null, ("$p", playlistId));
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    /// <summary>Заменяет содержимое плейлиста (импорт M3U в существующий, «Сохранить очередь»).</summary>
    public void ReplacePlaylistEntries(long playlistId, IReadOnlyList<long> trackIds)
    {
        using var tx = Begin();
        Run("DELETE FROM playlist_tracks WHERE playlist_id = $p", tx, ("$p", playlistId));
        for (var i = 0; i < trackIds.Count; i++)
            Run("INSERT INTO playlist_tracks (playlist_id, track_id, position) VALUES ($p, $t, $pos)", tx,
                ("$p", playlistId), ("$t", trackIds[i]), ("$pos", i));
        Run("UPDATE playlists SET modified_at = $now WHERE id = $p", tx, ("$now", Now()), ("$p", playlistId));
        tx.Commit();
    }

    /// <summary>Убирает записи (строки) плейлиста; треки в медиатеке остаются.</summary>
    public void RemovePlaylistEntries(IReadOnlyCollection<long> entryIds)
    {
        using var tx = Begin();
        var touched = new HashSet<long>();
        foreach (var e in entryIds)
        {
            if (Scalar("SELECT playlist_id FROM playlist_tracks WHERE id = $e", tx, ("$e", e)) is long p) touched.Add(p);
            Run("DELETE FROM playlist_tracks WHERE id = $e", tx, ("$e", e));
        }
        foreach (var p in touched) Renumber(p, tx);
        tx.Commit();
    }

    /// <summary>Переставляет записи внутри плейлиста: <paramref name="entryIds"/> встают перед позицией <paramref name="offset"/>.</summary>
    public void MovePlaylistEntries(long playlistId, IReadOnlyList<long> entryIds, int offset)
    {
        using var tx = Begin();
        var entries = EntryIds(playlistId, tx);
        var moving = entries.Where(entryIds.Contains).ToList();
        var insertAt = offset - entries.Take(Math.Clamp(offset, 0, entries.Count)).Count(entryIds.Contains);
        var rest = entries.Where(e => !entryIds.Contains(e)).ToList();
        rest.InsertRange(Math.Clamp(insertAt, 0, rest.Count), moving);
        for (var i = 0; i < rest.Count; i++) Run("UPDATE playlist_tracks SET position = $i WHERE id = $e", tx, ("$i", i), ("$e", rest[i]));
        tx.Commit();
    }

    /// <summary>
    /// Ставит свои записи плейлиста в порядок <paramref name="order"/>. Состав стал другим или порядок уже не
    /// <paramref name="expected"/> (правили, пока шёл расчёт) — ничего не меняется, false.
    /// </summary>
    public bool SetPlaylistOrder(long playlistId, IReadOnlyList<long> order, IReadOnlyList<long>? expected = null)
    {
        using var tx = Begin();
        var entries = EntryIds(playlistId, tx);
        if (expected != null && !entries.SequenceEqual(expected) || !entries.Order().SequenceEqual(order.Order())) return false;
        for (var i = 0; i < order.Count; i++) Run("UPDATE playlist_tracks SET position = $i WHERE id = $e", tx, ("$i", i), ("$e", order[i]));
        Run("UPDATE playlists SET modified_at = $now WHERE id = $p", tx, ("$now", Now()), ("$p", playlistId));
        tx.Commit();
        return true;
    }

    /// <summary>
    /// Перекладывает записи в другой плейлист (подпапку и обратно) или на другое место в нём: в данном порядке, перед записью
    /// <paramref name="beforeEntry"/>; её нет — в конец.
    /// </summary>
    public void MoveEntriesTo(long playlistId, IReadOnlyList<long> entryIds, long? beforeEntry)
    {
        using var tx = Begin();
        var from = new HashSet<long>();
        var moving = new List<long>();
        foreach (var e in entryIds.Distinct())
            if (Scalar("SELECT playlist_id FROM playlist_tracks WHERE id = $e", tx, ("$e", e)) is long p) { from.Add(p); moving.Add(e); }
        if (moving.Count == 0) return;
        var entries = EntryIds(playlistId, tx).ToList();
        var set = moving.ToHashSet();
        // Бросили на одну из переносимых — место за ней.
        var at = beforeEntry is { } before ? entries.IndexOf(before) : -1;
        at = at < 0 ? entries.Count(e => !set.Contains(e)) : entries.Take(at).Count(e => !set.Contains(e));
        var order = entries.Where(e => !set.Contains(e)).ToList();
        order.InsertRange(at, moving);
        for (var i = 0; i < order.Count; i++)
            Run("UPDATE playlist_tracks SET playlist_id = $p, position = $i WHERE id = $e", tx, ("$p", playlistId), ("$i", i), ("$e", order[i]));
        from.Remove(playlistId);
        foreach (var p in from) Renumber(p, tx);
        from.Add(playlistId);
        foreach (var p in from) Run("UPDATE playlists SET modified_at = $now WHERE id = $p", tx, ("$now", Now()), ("$p", p));
        tx.Commit();
    }

    /// <summary>Строки плейлиста: свои записи, затем записи вложенных (в порядке панели) — как крет в Serato.</summary>
    public IReadOnlyList<TrackRow> PlaylistRows(long playlistId, IReadOnlyList<Track> all)
    {
        var byId = all.ToDictionary(t => t.Id);
        if (SmartDefinition(playlistId) is { } smart)
            return SmartTrackIds(smart).Where(byId.ContainsKey).Select(id => new TrackRow(byId[id])).ToList();
        var rows = new List<TrackRow>();
        using var cmd = Command("""
            WITH RECURSIVE tree(id, depth) AS (
                SELECT $p, 0 UNION SELECT p.id, tree.depth + 1 FROM playlists p JOIN tree ON p.parent_id = tree.id
            )
            SELECT pt.id, pt.position, pt.track_id, pt.playlist_id FROM playlist_tracks pt
            JOIN tree ON tree.id = pt.playlist_id
            JOIN playlists pl ON pl.id = pt.playlist_id
            ORDER BY tree.depth > 0, pl.sort_index, pt.playlist_id, pt.position
            """, null, ("$p", playlistId));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (byId.TryGetValue(r.GetInt64(2), out var t))
                rows.Add(new TrackRow(t, EntryId: r.GetInt64(0), Position: (int)r.GetInt64(1)) { PlaylistId = r.GetInt64(3) });
        return rows;
    }

    /// <summary>Треки, подходящие под правила умного плейлиста (с его сортировкой и пределом).</summary>
    public IReadOnlyList<long> SmartTrackIds(SmartPlaylistDefinition definition)
    {
        var compiled = SmartPlaylistSql.Compile(definition);
        var sql = $"SELECT t.id FROM tracks t WHERE {compiled.Predicate}";
        sql += compiled.OrderBy != null ? $" ORDER BY {compiled.OrderBy}" : " ORDER BY t.id";
        if (compiled.Limit is { } limit) sql += $" LIMIT {limit}";
        // Параметры компилятора — «?»; Microsoft.Data.Sqlite связывает по именам — нумеруем.
        var index = 0;
        var named = new System.Text.StringBuilder();
        foreach (var ch in sql) named.Append(ch == '?' ? $"$p{index++}" : ch.ToString());
        using var cmd = Command(named.ToString());
        for (var i = 0; i < compiled.Parameters.Count; i++) cmd.Parameters.AddWithValue($"$p{i}", compiled.Parameters[i]);
        using var r = cmd.ExecuteReader();
        var ids = new List<long>();
        while (r.Read()) ids.Add(r.GetInt64(0));
        return ids;
    }

    private HashSet<long> Subtree(long id)
    {
        var set = new HashSet<long>();
        using var cmd = Command("""
            WITH RECURSIVE tree(id) AS (SELECT $id UNION SELECT p.id FROM playlists p JOIN tree ON p.parent_id = tree.id)
            SELECT id FROM tree
            """, null, ("$id", id));
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetInt64(0));
        return set;
    }

    private List<long> EntryIds(long playlistId, SqliteTransaction? tx)
    {
        var list = new List<long>();
        using var cmd = Command("SELECT id FROM playlist_tracks WHERE playlist_id = $p ORDER BY position, id", tx, ("$p", playlistId));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    private void Renumber(long playlistId, SqliteTransaction tx)
    {
        var entries = EntryIds(playlistId, tx);
        for (var i = 0; i < entries.Count; i++) Run("UPDATE playlist_tracks SET position = $i WHERE id = $e", tx, ("$i", i), ("$e", entries[i]));
    }

    private object? Scalar(string sql, SqliteTransaction? tx, params (string Name, object Value)[] args)
    {
        using var cmd = Command(sql, tx, args);
        return cmd.ExecuteScalar();
    }
}

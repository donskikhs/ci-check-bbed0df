using Donskikh.Core.DJ;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>Hot cue и сохранённые петли (<c>cue_points</c>) — как <c>CuePointRepository.swift</c>.</summary>
public sealed partial class LibraryRepository
{
    /// <summary>Секунды от 1 января 2001 (так Mac хранит дату файла в <c>cue_imports</c>).</summary>
    private static double ReferenceSeconds(DateTime utc) => (utc - new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

    public IReadOnlyList<CuePoint> Cues(long trackId) => Cues(trackId, null);

    private List<CuePoint> Cues(long trackId, SqliteTransaction? tx)
    {
        using var cmd = Command("SELECT id, track_id, kind, slot, start, end_time, name, color, origin FROM cue_points WHERE track_id = $id ORDER BY kind, slot",
            tx, ("$id", trackId));
        using var r = cmd.ExecuteReader();
        var list = new List<CuePoint>();
        while (r.Read())
        {
            if (CuePoint.ParseKind(r.GetString(2)) is not { } kind) continue;
            list.Add(new CuePoint
            {
                Id = r.GetInt64(0), TrackId = r.GetInt64(1), Kind = kind, Slot = (int)r.GetInt64(3), Start = r.GetDouble(4),
                End = Dbl(r, 5), Name = Str(r, 6), Color = Str(r, 7), Origin = Str(r, 8) == "serato" ? CueOrigin.Serato : CueOrigin.User,
            });
        }
        return list;
    }

    /// <summary>Метки нескольких треков (экспорт).</summary>
    public Dictionary<long, IReadOnlyList<CuePoint>> Cues(IEnumerable<long> trackIds)
    {
        var result = new Dictionary<long, IReadOnlyList<CuePoint>>();
        foreach (var id in trackIds.Distinct())
        {
            var cues = Cues(id);
            if (cues.Count > 0) result[id] = cues;
        }
        return result;
    }

    /// <summary>Ставит или заменяет метку в ячейке. Неверная (время вне трека, пустая петля) не сохраняется.</summary>
    /// <param name="writeTags">Метки пишутся в теги файла: файл отстаёт от медиатеки, пока запись не подтверждена.</param>
    public CuePoint SaveCue(CuePoint cue, double duration, bool writeTags = false)
    {
        if (!cue.IsValid(duration)) throw new ArgumentException("метка вне трека");
        using var tx = C.BeginTransaction();
        RememberRemoved(tx, cue.TrackId, "kind = $k AND slot = $s", ("$k", CuePoint.KindText(cue.Kind)), ("$s", cue.Slot));
        Run("""
            INSERT INTO cue_points (track_id, kind, slot, start, end_time, name, color, origin, modified_at)
            VALUES ($t, $k, $s, $start, $end, $name, $color, $origin, $now)
            ON CONFLICT (track_id, kind, slot) DO UPDATE SET
                start = excluded.start, end_time = excluded.end_time, name = excluded.name,
                color = excluded.color, origin = excluded.origin, modified_at = excluded.modified_at
            """, tx, CueArgs(cue));
        ForgetRemoved(tx, cue);
        if (writeTags) MarkTagsBehind(tx, cue.TrackId);
        var id = Convert.ToInt64(Scalar("SELECT id FROM cue_points WHERE track_id = $t AND kind = $k AND slot = $s", tx,
            ("$t", cue.TrackId), ("$k", CuePoint.KindText(cue.Kind)), ("$s", cue.Slot)));
        tx.Commit();
        return cue with { Id = id };
    }

    /// <summary>
    /// «Сохранить» в «Границах и метках» (Mac 1.1.14): границы и hot cue одной транзакцией; петли не трогаются.
    /// Метка вне трека не сохраняется — вся запись отменяется.
    /// </summary>
    /// <param name="structure">Строение с поправленными частями трека (или сброшенными); null — строение не менялось.</param>
    /// <param name="known">
    /// Метки, с которыми окно открылось: кнопки, которых в окне не трогали, остаются как в медиатеке сейчас (Serato, контроллер).
    /// null — заменить всё.
    /// </param>
    public void SaveBoundsAndHotCues(long trackId, double? start, double? end, IReadOnlyList<CuePoint> hotCues, double duration,
        Mixing.MixStructure? structure = null, IReadOnlyList<CuePoint>? known = null, bool writeTags = false)
    {
        if (hotCues.Any(c => c.Kind != CueKind.Hot || !c.IsValid(duration))) throw new ArgumentException("метка вне трека");
        var current = Cues(trackId).Where(c => c.Kind == CueKind.Hot).ToList();
        // Кнопку, которую в окне не трогали, решает медиатека: пока окно было открыто, метку могли подвинуть или снять в Serato.
        List<CuePoint> result = [];
        List<int> bothChanged = [];
        for (var slot = 0; slot < CuePoint.SlotCount; slot++)
        {
            CuePoint? edited = hotCues.LastOrDefault(c => c.Slot == slot), now = current.Find(c => c.Slot == slot);
            if (known != null)
            {
                var opened = known.FirstOrDefault(c => c.Kind == CueKind.Hot && c.Slot == slot);
                if (SameCue(edited, opened)) edited = now;
                else if (!SameCue(now, opened) && !SameCue(now, edited)) bothChanged.Add(slot);
            }
            if (edited != null) result.Add(edited with { TrackId = trackId });
        }
        using var tx = C.BeginTransaction();
        Run("UPDATE tracks SET play_start = $s, play_end = $e, date_modified = $now WHERE id = $id", tx,
            ("$s", (object?)start ?? DBNull.Value), ("$e", (object?)end ?? DBNull.Value), ("$now", Now()), ("$id", trackId));
        if (structure != null)
            Run("UPDATE tracks SET mix_structure = $s WHERE id = $id", tx, ("$s", structure.Encoded), ("$id", trackId));
        RememberRemoved(tx, trackId, "kind = 'hot'");
        Run("DELETE FROM cue_points WHERE track_id = $t AND kind = 'hot'", tx, ("$t", trackId));
        foreach (var cue in result)
        {
            Run("""
                INSERT INTO cue_points (track_id, kind, slot, start, end_time, name, color, origin, modified_at)
                VALUES ($t, $k, $s, $start, $end, $name, $color, $origin, $now)
                """, tx, CueArgs(cue));
            ForgetRemoved(tx, cue);
        }
        // Поменяли и здесь, и в Serato: правка окна остаётся в медиатеке, а файл без вопроса не переписывается.
        foreach (var slot in bothChanged)
            Run("UPDATE win_cue_snapshot SET entry = NULL WHERE track_id = $t AND kind = 'hot' AND slot = $s", tx, ("$t", trackId), ("$s", slot));
        if (writeTags && !SeratoTags.SameCues(current, result)) MarkTagsBehind(tx, trackId);
        tx.Commit();
    }

    private static bool SameCue(CuePoint? a, CuePoint? b) =>
        a == null || b == null ? a == b : SamePlace(a, b) && (a.Name ?? "") == (b.Name ?? "") && string.Equals(a.Color, b.Color, StringComparison.OrdinalIgnoreCase);

    public void DeleteCue(long trackId, CueKind kind, int slot, bool writeTags = false)
    {
        using var tx = C.BeginTransaction();
        (string, object)[] cell = [("$k", CuePoint.KindText(kind)), ("$s", slot)];
        RememberRemoved(tx, trackId, "kind = $k AND slot = $s", cell);
        Run("DELETE FROM cue_points WHERE track_id = $t AND kind = $k AND slot = $s", tx, [("$t", trackId), .. cell]);
        if (writeTags) MarkTagsBehind(tx, trackId);
        tx.Commit();
    }

    /// <summary>
    /// Метки — только в свободные ячейки: поставленное в плеере не перезаписывается. Прочитанная из файла
    /// (<see cref="CueOrigin.Serato"/>) не возвращается, если её в плеере удалили или передвинули.
    /// </summary>
    public int ImportCues(IEnumerable<CuePoint> cues, long trackId, double duration, bool writeTags = false)
    {
        using var tx = C.BeginTransaction();
        var added = Insert(tx, cues, trackId, duration);
        if (writeTags && added > 0) MarkTagsBehind(tx, trackId);
        tx.Commit();
        return added;
    }

    private int Insert(SqliteTransaction tx, IEnumerable<CuePoint> cues, long trackId, double duration)
    {
        var removed = RemovedCues(trackId, tx);
        var added = 0;
        foreach (var cue in cues.Where(c => c.IsValid(duration)).Select(c => c with { TrackId = trackId }))
        {
            if (cue.Origin == CueOrigin.Serato && removed.Any(d => SamePlace(d, cue))) continue;
            if (Run("""
                INSERT OR IGNORE INTO cue_points (track_id, kind, slot, start, end_time, name, color, origin, modified_at)
                VALUES ($t, $k, $s, $start, $end, $name, $color, $origin, $now)
                """, tx, CueArgs(cue)) == 0) continue;
            ForgetRemoved(tx, cue);
            added++;
        }
        return added;
    }

    // ── Сверка с файлом ──────────────────────────────────────────────────────

    private enum Verdict { Player, File, Conflict }

    /// <summary>Кнопка в файле при прошлой сверке; <c>null</c> внутри — спор, начатый без снимка: сам не решается.</summary>
    private readonly record struct Base(FileCue? Cue);

    /// <summary>
    /// Трёхстороннее сравнение каждой кнопки: какой она была в файле при прошлой сверке, какая в файле сейчас и какая в плеере
    /// (перенос <c>CuePointRepository.merge</c> Mac 1.1.18 с поправкой Codex §135). Менялась одна сторона — берётся она; обе
    /// по-разному — спор: ни там, ни там не трогается. Разметки в файле нет вовсе — метки плеера остаются.
    /// Всё — одной транзакцией с отметкой «эта версия файла прочитана».
    /// </summary>
    public CueMerge MergeFileCues(long trackId, SeratoMarkup markup, Tags.FileStamp version, double duration, CueAnswer? answer = null)
    {
        // Этот же файл прочитала версия, которая не запоминала удаления: чего нет в медиатеке — то, возможно, убрали.
        var unseenRemovals = !NeedsSeratoImport(trackId, version.ModifiedUtc) && !HasFileRow(trackId);
        var sameFile = !NeedsSeratoImport(trackId, version) && HasFileRow(trackId);
        using var tx = C.BeginTransaction();
        var result = new CueMerge();
        var stored = Cues(trackId, tx).ToDictionary(c => new CueCell(c.Kind, c.Slot));
        var known = false;
        double? timeline = null;
        using (var cmd = Command("SELECT timeline FROM win_cue_state WHERE track_id = $t", tx, ("$t", trackId)))
        using (var r = cmd.ExecuteReader())
            if (r.Read()) { known = true; timeline = Dbl(r, 0); }
        var bases = Snapshot(trackId, tx);
        var removed = RemovedCues(trackId, tx, guessed: false);
        var guessed = RemovedCues(trackId, tx, guessed: true);
        // MP3 пересобрали (служебный кадр появился или пропал): тот же момент музыки теперь на другом времени.
        var moved = markup.IsPresent && timeline is { } was && Math.Abs(was - markup.Timeline) > 0.0005;
        // Разметка опустела разом: сняли все метки в Serato или файл перекачали — не узнать.
        var emptied = markup.Cells.Count == 0;
        var dispute = new CueDispute { Timeline = markup.Timeline };

        void Put(CueCell cell, CuePoint? cue)
        {
            if (cue == null)
                Run("DELETE FROM cue_points WHERE track_id = $t AND kind = $k AND slot = $s", tx, ("$t", trackId), ("$k", CuePoint.KindText(cell.Kind)), ("$s", cell.Slot));
            else
            {
                cue = cue with { TrackId = trackId, Origin = CueOrigin.Serato };
                Run("""
                    INSERT INTO cue_points (track_id, kind, slot, start, end_time, name, color, origin, modified_at)
                    VALUES ($t, $k, $s, $start, $end, $name, $color, $origin, $now)
                    ON CONFLICT (track_id, kind, slot) DO UPDATE SET
                        start = excluded.start, end_time = excluded.end_time, name = excluded.name,
                        color = excluded.color, origin = excluded.origin, modified_at = excluded.modified_at
                    """, tx, CueArgs(cue));
                ForgetRemoved(tx, cue);
            }
            result.Changed++;
        }

        foreach (var cell in markup.IsPresent ? CueCell.All : [])
        {
            var mine = stored.GetValueOrDefault(cell);
            var file = markup.Cells.GetValueOrDefault(cell);
            var hasBase = bases.TryGetValue(cell, out var before);
            var old = before.Cue;
            var wasRemoved = file != null && removed.Any(d => SamePlace(d, file.Cue) || SamePlace(d, file.Raw));
            // Снимков ещё не было, а удаление записано: верим, только если файл с тех пор не менялся (петлю могли закрепить, §135).
            // После первой сверки такого вывода нет: на месте снятой метки могли поставить новую в Serato — спросить.
            var removedHere = file != null && !hasBase && wasRemoved && !known && sameFile;
            // До 0.19.8 прочитанное из Serato лежит в медиатеке без поправки на его шкалу. Место поправляется, даже если в плеере
            // сменили имя или цвет: иначе ответ «из плеера» увёз бы метку ещё на 39 мс.
            if (!known && mine is { Origin: CueOrigin.Serato } && file is { Shift: > 0 } && file.Cue.IsValid(duration)
                && FileCue.SamePlace(file.Raw, mine) && !FileCue.SamePlace(file.Cue, mine))
            {
                mine = mine with { Start = file.Cue.Start, End = file.Cue.End };
                Put(cell, mine);
            }

            if (file != null && mine == null && !hasBase && !removedHere)
            {
                var unseen = guessed.Any(d => SamePlace(d, file.Cue) || SamePlace(d, file.Raw));
                if (!unseen && !known && unseenRemovals && file.Cue.IsValid(duration)) { Remember(tx, trackId, file.Cue); unseen = true; }
                if (unseen) { Keep(cell, file); continue; } // удаления никто не видел: в плеер не возвращается, из файла не стирается
            }
            if (file != null && !file.Cue.IsValid(duration) && !removedHere)
            {
                // Плеер эту метку знает (дека знает длину точнее базы): она обычная — снимок нужен, чтобы удаление дошло до файла.
                if (mine == null ? wasRemoved && old != null && file.SameEntry(old) : file.Holds(mine)) { bases[cell] = new Base(file); continue; }
                // За концом трека: плеер показать не может. Кнопка пуста — метка остаётся в файле; занята — выбирает человек.
                if (mine != null && !file.Holds(mine))
                {
                    if (old != null && file.SameEntry(old)) continue; // уже выбрали метку плеера
                    var now = new CueDispute.Versions(mine, file.Entry, file.Cue, IsBeyondEnd: true);
                    if (answer?.Dispute.Covers(cell, now, markup) != true) dispute.Cells[cell] = now;
                    else if (answer.KeepPlayer) { bases[cell] = new Base(file); continue; }
                    else Put(cell, null);
                }
                bases.Remove(cell);
                Keep(cell, file);
                continue;
            }

            var agrees = file == null ? mine == null : mine != null && file.Holds(mine);
            var taken = file?.Cue;
            Verdict verdict;
            if (old != null && file != null && file.SameEntry(old)) // в файле не меняли — решает плеер
            {
                if (!moved || mine == null || !old.Holds(mine)) continue;
                verdict = agrees ? Verdict.Player : Verdict.File;
            }
            else if (agrees || removedHere) verdict = Verdict.Player;
            else if (hasBase && old == null) verdict = Verdict.Conflict;
            else if (old != null)
            {
                verdict = mine != null && old.Holds(mine) && !(file == null && emptied) ? Verdict.File : Verdict.Conflict; // в плеере не меняли — решает файл
                // Сняли в плеере, а в Serato на эту кнопку поставили другое место — это новая метка. То же место, другой вид — вопрос (§135).
                if (mine == null && file != null && !FileCue.SamePlace(file.Raw, old.Raw)) verdict = Verdict.File;
                // В Serato сменили только имя или цвет — место прежнее, какая бы шкала ни стала.
                if (verdict == Verdict.File && !moved && file != null && FileCue.SamePlace(file.Raw, old.Raw)) taken = file.Cue with { Start = mine!.Start, End = mine.End };
            }
            else if (file == null)
            {
                // Метка есть только в плеере. Прочитанная когда-то из файла и пропавшая там — её сняли в Serato или она не дописалась.
                if (known || mine!.Origin != CueOrigin.Serato || !sameFile && NeverRead(trackId, tx)) continue;
                verdict = Verdict.Conflict;
            }
            else if (mine == null) verdict = wasRemoved ? Verdict.Conflict : Verdict.File; // новая из Serato
            else if (!known && wasRemoved && sameFile) verdict = Verdict.Player; // передвинули в плеере
            // Записано плеером до 0.19.8 без поправки на шкалу Serato: в плеере место верное.
            else if (file.HoldsRaw(mine)) verdict = Verdict.Player;
            else verdict = Verdict.Conflict;

            if (verdict == Verdict.Conflict)
            {
                var now = new CueDispute.Versions(mine, file?.Entry, file?.Cue, IsBeyondEnd: false);
                if (answer?.Dispute.Covers(cell, now, markup) == true) verdict = answer.KeepPlayer ? Verdict.Player : Verdict.File;
                else
                {
                    dispute.Cells[cell] = now;
                    if (file != null) result.Reserved.Add(file.Cue);
                    if (!hasBase && !known) bases[cell] = new Base(null);
                    continue;
                }
            }
            if (verdict == Verdict.File) Put(cell, taken);
            if (file == null) bases.Remove(cell); else bases[cell] = new Base(file);
        }

        void Keep(CueCell cell, FileCue file) { result.Kept.Add(cell); result.Reserved.Add(file.Cue); }

        foreach (var gone in RemovedCues(trackId, tx).Where(d => !markup.Cells.Values.Any(c => SamePlace(c.Cue, d) || SamePlace(c.Raw, d)))) ForgetRemoved(tx, gone);
        SaveSnapshot(tx, trackId, bases, markup.IsPresent ? markup.Timeline : timeline);
        if (dispute.Cells.Count > 0)
        {
            result.Dispute = dispute;
            // Спор не решён — файл прочитанным не считается: после перезапуска о нём скажет значок.
            Run("DELETE FROM cue_imports WHERE track_id = $t", tx, ("$t", trackId));
        }
        else MarkRead(tx, trackId, version);
        result.Cues = Cues(trackId, tx);
        tx.Commit();
        return result;
    }

    private bool NeverRead(long trackId, SqliteTransaction tx) => Scalar("SELECT 1 FROM cue_imports WHERE track_id = $t", tx, ("$t", trackId)) == null;

    /// <summary>Файл записан: в нём теперь <paramref name="written"/>. Метки, которых плеер не показывает, в снимок не входят.</summary>
    public void FileCuesWritten(long trackId, SeratoMarkup written, IReadOnlySet<CueCell> kept)
    {
        using var tx = C.BeginTransaction();
        SaveSnapshot(tx, trackId, written.Cells.Where(c => !kept.Contains(c.Key)).ToDictionary(c => c.Key, c => new Base(c.Value)), written.Timeline);
        tx.Commit();
    }

    /// <summary>Ответ «метки плеера» принят, а файл не записался: спор остаётся, иначе о метках файла больше никто не напомнит.</summary>
    public void ReopenDispute(long trackId, CueDispute dispute)
    {
        using var tx = C.BeginTransaction();
        var bases = Snapshot(trackId, tx);
        foreach (var cell in dispute.Cells.Keys) bases[cell] = new Base(null);
        SaveSnapshot(tx, trackId, bases, dispute.Timeline);
        Run("DELETE FROM cue_imports WHERE track_id = $t", tx, ("$t", trackId));
        tx.Commit();
    }

    /// <summary>Сверка с этой версией программы уже была.</summary>
    public bool HasCueSnapshot(long trackId) => Scalar("SELECT 1 FROM win_cue_state WHERE track_id = $t", ("$t", trackId)) != null;

    private Dictionary<CueCell, Base> Snapshot(long trackId, SqliteTransaction tx)
    {
        using var cmd = Command("SELECT kind, slot, entry, shift FROM win_cue_snapshot WHERE track_id = $t", tx, ("$t", trackId));
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<CueCell, Base>();
        while (r.Read())
            if (CuePoint.ParseKind(r.GetString(0)) is { } kind)
                result[new CueCell(kind, (int)r.GetInt64(1))] = new Base(r.IsDBNull(2) ? null
                    : SeratoMarkup.FileCueOf(new SeratoTags.Entry(kind == CueKind.Hot ? "CUE" : "LOOP", (byte[])r.GetValue(2)), r.GetDouble(3), trackId));
        return result;
    }

    private void SaveSnapshot(SqliteTransaction tx, long trackId, Dictionary<CueCell, Base> bases, double? timeline)
    {
        Run("INSERT OR REPLACE INTO win_cue_state (track_id, timeline) VALUES ($t, $l)", tx, ("$t", trackId), ("$l", (object?)timeline ?? DBNull.Value));
        Run("DELETE FROM win_cue_snapshot WHERE track_id = $t", tx, ("$t", trackId));
        foreach (var (cell, b) in bases)
            Run("INSERT INTO win_cue_snapshot (track_id, kind, slot, entry, shift) VALUES ($t, $k, $s, $e, $h)", tx, ("$t", trackId),
                ("$k", CuePoint.KindText(cell.Kind)), ("$s", cell.Slot), ("$e", (object?)b.Cue?.Entry.Data ?? DBNull.Value),
                ("$h", b.Cue is { } c ? c.Shift : 0.0));
    }

    private void MarkRead(SqliteTransaction tx, long trackId, Tags.FileStamp version)
    {
        Mark(tx, trackId, version.ModifiedUtc);
        Run("INSERT OR REPLACE INTO win_cue_files (track_id, file_modified, file_size, recheck) VALUES ($t, $m, $s, $r)", tx,
            ("$t", trackId), ("$m", ReferenceSeconds(version.ModifiedUtc)), ("$s", version.Size), ("$r", version.MayHideChange(DateTime.UtcNow) ? 1 : 0));
    }

    // ── Удалённые метки ──────────────────────────────────────────────────────

    /// <summary>Та же метка: ячейка и место (в файле — миллисекунды). Имя и цвет не в счёт — Serato переписывает цвета сам.</summary>
    private static bool SamePlace(CuePoint a, CuePoint b) =>
        a.Kind == b.Kind && a.Slot == b.Slot && Math.Abs(a.Start - b.Start) < 0.002 && Math.Abs((a.End ?? 0) - (b.End ?? 0)) < 0.002;

    /// <summary>Метки, удалённые или передвинутые в плеере, которые ещё могут быть в тегах файла.</summary>
    public IReadOnlyList<CuePoint> RemovedCues(long trackId) => RemovedCues(trackId, null);

    private List<CuePoint> RemovedCues(long trackId, SqliteTransaction? tx, bool? guessed = null)
    {
        using var cmd = Command("SELECT kind, slot, start, end_time FROM win_deleted_cues WHERE track_id = $t"
                                + (guessed is { } g ? $" AND guessed = {(g ? 1 : 0)}" : ""), tx, ("$t", trackId));
        using var r = cmd.ExecuteReader();
        var list = new List<CuePoint>();
        while (r.Read())
            if (CuePoint.ParseKind(r.GetString(0)) is { } kind)
                list.Add(new CuePoint { TrackId = trackId, Kind = kind, Slot = (int)r.GetInt64(1), Start = r.GetDouble(2), End = kind == CueKind.Loop ? r.GetDouble(3) : null });
        return list;
    }

    /// <summary>Перед любой правкой <c>cue_points</c>: прежние метки ячеек, которые сейчас изменятся или исчезнут.</summary>
    private void RememberRemoved(SqliteTransaction tx, long trackId, string cells, params (string, object)[] args) =>
        Run($"""
            INSERT OR REPLACE INTO win_deleted_cues (track_id, kind, slot, start, end_time, deleted_at)
            SELECT track_id, kind, slot, start, COALESCE(end_time, 0), $now FROM cue_points WHERE track_id = $t AND {cells}
            """, tx, [("$t", trackId), ("$now", Now()), .. args]);

    /// <summary>Предположительно убранная (см. guessed в схеме).</summary>
    private void Remember(SqliteTransaction tx, long trackId, CuePoint cue) =>
        Run("INSERT OR IGNORE INTO win_deleted_cues (track_id, kind, slot, start, end_time, deleted_at, guessed) VALUES ($t, $k, $s, $start, $end, $now, 1)", tx,
            ("$t", trackId), ("$k", CuePoint.KindText(cue.Kind)), ("$s", cue.Slot), ("$start", cue.Start), ("$end", cue.End ?? 0), ("$now", Now()));

    /// <summary>Метка снова стоит (или её нет и в файле) — запись об удалении не нужна.</summary>
    private void ForgetRemoved(SqliteTransaction tx, CuePoint cue) =>
        Run("""
            DELETE FROM win_deleted_cues WHERE track_id = $t AND kind = $k AND slot = $s
                AND ABS(start - $start) < 0.002 AND ABS(end_time - $end) < 0.002
            """, tx, ("$t", cue.TrackId), ("$k", CuePoint.KindText(cue.Kind)), ("$s", cue.Slot), ("$start", cue.Start), ("$end", cue.End ?? 0));

    // ── Теги файла отстают от медиатеки ──────────────────────────────────────

    private void MarkTagsBehind(SqliteTransaction tx, long trackId) =>
        Run("INSERT OR IGNORE INTO win_cue_writes (track_id, since) VALUES ($t, $now)", tx, ("$t", trackId), ("$now", Now()));

    public bool AreTagsBehind(long trackId) => Scalar("SELECT 1 FROM win_cue_writes WHERE track_id = $t", ("$t", trackId)) != null;

    /// <summary>Треки, чьи метки ещё не записаны в файл (выход посреди записи, файл был занят) — от старых к новым.</summary>
    public IReadOnlyList<long> TracksWithTagsBehind()
    {
        using var cmd = Command("SELECT track_id FROM win_cue_writes ORDER BY since");
        using var r = cmd.ExecuteReader();
        var ids = new List<long>();
        while (r.Read()) ids.Add(r.GetInt64(0));
        return ids;
    }

    /// <summary>Файл записан и прочитан обратно, в нём то же, что в медиатеке: он больше не отстаёт.</summary>
    public void ConfirmTags(long trackId) => Run("DELETE FROM win_cue_writes WHERE track_id = $t", ("$t", trackId));

    // ── Какая версия файла прочитана ─────────────────────────────────────────

    /// <summary>Нужно ли читать метки Serato из файла: ещё не читали или файл изменён после чтения.</summary>
    public bool NeedsSeratoImport(long trackId, DateTime fileModifiedUtc, long? fileSize = null)
    {
        // Время хранится точно (секунды с долями), допуск — только на округление REAL: прежние 0,5 с прятали чужую правку.
        var stored = Scalar("SELECT file_modified FROM cue_imports WHERE track_id = $t", ("$t", trackId));
        if (stored is not double d || Math.Abs(d - ReferenceSeconds(fileModifiedUtc)) > StampTolerance) return true;
        if (fileSize is not { } size) return false;
        using var cmd = Command($"SELECT file_size, recheck FROM win_cue_files WHERE track_id = $t AND ABS(file_modified - $m) <= {Tolerance}", null,
            ("$t", trackId), ("$m", d));
        using var r = cmd.ExecuteReader();
        return r.Read() && (r.GetInt64(0) != size || r.GetInt64(1) != 0);
    }

    public bool NeedsSeratoImport(long trackId, Tags.FileStamp version) => NeedsSeratoImport(trackId, version.ModifiedUtc, version.Size);

    private const double StampTolerance = 0.0001;
    private const string Tolerance = "0.0001";

    /// <summary>Чтение отмечено этой версией программы: удаления с тех пор записаны, и всё остальное в файле — новое.</summary>
    public bool HasFileRow(long trackId) => Scalar($"""
        SELECT 1 FROM win_cue_files w JOIN cue_imports i ON i.track_id = w.track_id
        WHERE w.track_id = $t AND ABS(w.file_modified - i.file_modified) <= {Tolerance}
        """, ("$t", trackId)) != null;

    public void MarkSeratoImported(long trackId, DateTime fileModifiedUtc) => Mark(null, trackId, fileModifiedUtc);

    private void Mark(SqliteTransaction? tx, long trackId, DateTime fileModifiedUtc) =>
        Run("INSERT OR REPLACE INTO cue_imports (track_id, file_modified) VALUES ($t, $m)", tx, ("$t", trackId), ("$m", ReferenceSeconds(fileModifiedUtc)));

    /// <summary>
    /// Файл переписали мы сами, метки в нём те же: если версия <paramref name="from"/> была прочитана, прочитана и новая —
    /// перечитывание не нужно. Не была — метки по-прежнему ждут чтения.
    /// </summary>
    public void MoveSeratoStamp(long trackId, Tags.FileStamp from, Tags.FileStamp to)
    {
        if (NeedsSeratoImport(trackId, from)) return;
        var row = HasFileRow(trackId);
        using var tx = C.BeginTransaction();
        Mark(tx, trackId, to.ModifiedUtc);
        if (row)
            Run("UPDATE win_cue_files SET file_modified = $m, file_size = $s, recheck = $r WHERE track_id = $t", tx, ("$t", trackId),
                ("$m", ReferenceSeconds(to.ModifiedUtc)), ("$s", to.Size), ("$r", to.MayHideChange(DateTime.UtcNow) ? 1 : 0));
        tx.Commit();
    }

    /// <summary>
    /// Файл трека изменили мы сами (записали метки): дата и размер в медиатеке — новые, чтобы проверка папок не сочла
    /// трек изменённым (и не запустила анализ заново).
    /// </summary>
    public void SetFileStamp(long trackId, double fileModified, long size) =>
        Run("UPDATE tracks SET file_modified = $m, file_size = $s WHERE id = $id", ("$m", fileModified), ("$s", size), ("$id", trackId));

    private static (string, object)[] CueArgs(CuePoint cue) =>
    [
        ("$t", cue.TrackId), ("$k", CuePoint.KindText(cue.Kind)), ("$s", cue.Slot), ("$start", cue.Start),
        ("$end", (object?)cue.End ?? DBNull.Value), ("$name", (object?)cue.Name ?? DBNull.Value),
        ("$color", (object?)cue.Color ?? DBNull.Value), ("$origin", cue.Origin == CueOrigin.Serato ? "serato" : "user"), ("$now", Now()),
    ];
}

using Donskikh.Core.Models;

namespace Donskikh.Core.Library;

/// <summary>
/// «Переместить в Корзину…» — перенос <c>TrackTrash.swift</c> (Mac 1.1.17). Образ CUE — один файл на весь альбом: уходит,
/// только если выбраны все его треки в медиатеке и во всех листах на диске. Обычный файл, который служит образом листа, —
/// по тому же правилу. Перед каждым файлом всё сверяется с диском ещё раз.
/// </summary>
public static class TrackTrash
{
    /// <summary>Листы, от которых зависит решение: известные медиатеке и называющие эти файлы с диска (<see cref="SheetScan.Naming"/>).</summary>
    public static Dictionary<string, SheetCheck> SheetChecks(IEnumerable<string> files, IEnumerable<string> known, SheetScan scan)
    {
        var canon = new PathCanon();
        var folders = new FolderListings();
        var result = new Dictionary<string, SheetCheck>();
        var seen = new HashSet<string>();
        SheetCheck Read(string sheet) => CueSheetLinks.Read(sheet, canon, folders) is { Kind: not SheetCheck.State.Unreadable } answer ? answer
            : SheetCheck.UnreadableNaming(PathCanon.IsRemote(sheet) ? [] : scan.References(sheet, canon, folders));
        foreach (var sheet in known.Distinct())
        {
            seen.Add(canon.Key(sheet));
            result[sheet] = Read(sheet);
        }
        foreach (var folder in scan.UnreadableFolders) result[folder] = SheetCheck.UnreadableNaming(null);
        foreach (var file in files.Distinct().Where(f => !PathCanon.IsRemote(f)))
        {
            // Свою папку не перечислить — есть ли рядом лист, неизвестно; держит только этот файл.
            if (Path.GetDirectoryName(canon.Physical(file)) is { } own && folders[own] == null)
                result[file] = SheetCheck.UnreadableNaming([CueSheetLinks.Bare(canon.Key(file))]);
            foreach (var sheet in scan.Naming(file, canon, folders))
                if (seen.Add(canon.Key(sheet))) result[sheet] = Read(sheet);
        }
        return result;
    }

    /// <param name="selected">Выбранные треки (повтор строки плейлиста — один раз).</param>
    /// <param name="related">Все записи медиатеки за теми же файлами и листами (<see cref="TrashRowIndex"/>).</param>
    /// <param name="sheets">Листы на диске (<see cref="SheetChecks"/>).</param>
    /// <param name="check">Препятствие, известное заранее (<see cref="ITrash.Check"/>).</param>
    public static TrashPlan Plan(IReadOnlyList<Track> selected, IReadOnlyCollection<TrashRow> related,
        IReadOnlyDictionary<string, SheetCheck>? sheets = null, Func<string, (TrashReason, string?)?>? check = null,
        Func<string, FileIdentity?>? identity = null)
    {
        identity ??= FileIdentity.Read;
        var tracks = selected.DistinctBy(t => t.Id).ToList();
        var chosen = tracks.Select(t => t.Id).ToHashSet();
        var plan = new TrashPlan { SelectedIds = tracks.Select(t => t.Id).ToList() };
        void Refuse(IEnumerable<Track> members, TrashReason reason, string? detail = null) =>
            plan.Refused.AddRange(members.Select(t => new TrashFailure(t.FilePath, 1, reason, detail)));

        var canon = new PathCanon();
        var coverage = new CueCoverage(tracks.Select(TrashRow.Of), canon);
        var onDisk = new Dictionary<string, (SheetCheck Check, string Path)>();
        foreach (var (path, answer) in sheets ?? new Dictionary<string, SheetCheck>())
        {
            var key = canon.Key(path);
            onDisk[key] = onDisk.TryGetValue(key, out var known) ? (known.Check.Merge(answer), known.Path) : (answer, path);
        }

        // Группы по файлу на диске: образ CUE или файл обычного трека.
        var groups = new List<(string Key, List<Track> Members)>();
        var groupAt = new Dictionary<string, int>();
        foreach (var track in tracks)
        {
            // Трек CUE без образа (старая запись): файла «образ#cueNN» на диске нет.
            if (track.MediaPath == null && (track.CuePath != null || CueImport.IsVirtualPath(track.FilePath))) { Refuse([track], TrashReason.CueSingleTrack); continue; }
            if (PathCanon.IsRemote(track.AudioPath)) { Refuse([track], TrashReason.Network); continue; }
            var key = canon.Key(track.AudioPath);
            if (groupAt.TryAdd(key, groups.Count)) groups.Add((key, []));
            groups[groupAt[key]].Members.Add(track);
        }
        var byFile = related.ToLookup(r => canon.Key(r.SoundPath));
        var bySheet = related.Where(r => r.CuePath != null).ToLookup(r => canon.Key(r.CuePath!));

        var leaving = new Dictionary<string, string>(); // ключ ушедшего образа → путь элемента
        foreach (var (key, members) in groups)
        {
            // Из записей на ссылку и на сам файл в Корзину идёт файл: иначе запись о нём пропала бы, а он остался.
            var path = (members.FirstOrDefault(m => canon.Key(m.AudioPath, following: false) == key) ?? members[0]).AudioPath;
            var disk = canon.Physical(path, following: false);
            if (identity(disk) is not { } self) { Refuse(members, TrashReason.NotFound); continue; }

            var rows = members.Select(TrashRow.Of).Concat(byFile[key]).Distinct().OrderBy(r => r.Id).ToList();
            var linked = rows.Where(r => r.CuePath != null).Select(r => canon.Key(r.CuePath!)).ToHashSet();
            bool named = false, covered = true, unreadable = false;
            string? foreign = null; // не прочитан лист (или папка), о связи с которым медиатека не знает, — назвать его
            var guards = new List<string>();
            foreach (var (sheet, (answer, sheetPath)) in onDisk)
            {
                var isLinked = linked.Contains(sheet);
                switch (answer.Kind)
                {
                    case SheetCheck.State.Tracks when answer.Map.TryGetValue(key, out var segments):
                        named = true;
                        covered &= coverage.Covers(segments, sheet);
                        guards.Add(sheetPath);
                        break;
                    case SheetCheck.State.Tracks: // лист, с которым файл связан в медиатеке, его не называет — связь не разрешена
                    case SheetCheck.State.Unreadable:
                        if (isLinked || answer.Blocks(key))
                        {
                            unreadable = true;
                            if (!isLinked) foreign ??= sheetPath;
                        }
                        break;
                    case SheetCheck.State.Missing when isLinked:
                        guards.Add(sheetPath);
                        break;
                }
            }
            if (!rows.All(r => chosen.Contains(r.Id))) { Refuse(members, TrashReason.CueSingleTrack); continue; }
            if (unreadable) { Refuse(members, TrashReason.CueSheetUnreadable, foreign); continue; }
            if (!covered) { Refuse(members, TrashReason.CueSheetIncomplete); continue; }
            if (check?.Invoke(disk) is var (reason, detail)) { Refuse(members, reason, detail); continue; }

            var isImage = named || rows.Any(r => r.MediaPath != null);
            plan.Items.Add(new TrashItem
            {
                Path = path, DiskPath = disk, Kind = isImage ? TrashItemKind.CueImage : TrashItemKind.File, Size = self.Size,
                TrackIds = rows.Select(r => r.Id).Distinct().ToList(), Rows = rows,
                Guards = [new TrashGuard(disk, self), .. guards.Order(StringComparer.Ordinal).Select(g => Guard(g, canon, identity))],
            });
            if (isImage) leaving[key] = path;
        }

        // Листы .cue: все треки листа выбраны, все его образы уходят.
        foreach (var group in tracks.Where(t => t.CuePath != null && !PathCanon.IsRemote(t.CuePath)).GroupBy(t => canon.Key(t.CuePath!)))
        {
            var rows = group.Select(TrashRow.Of).Concat(bySheet[group.Key]).Distinct().OrderBy(r => r.Id).ToList();
            var images = rows.Where(r => r.MediaPath != null).Select(r => canon.Key(r.MediaPath!)).ToHashSet();
            if (images.Count == 0 || !images.All(leaving.ContainsKey) || !rows.All(r => chosen.Contains(r.Id))) continue;
            // Лист не прочитан или даёт треки сверх выбранных — остаётся; на диске его нет — уносить нечего.
            if (!onDisk.TryGetValue(group.Key, out var answer) || answer.Check.Kind != SheetCheck.State.Tracks) continue;
            if (!answer.Check.Map.All(m => leaving.ContainsKey(m.Key) && coverage.Covers(m.Value, group.Key))) continue;
            var path = group.First().CuePath!;
            var guard = Guard(path, canon, identity);
            if (guard.Identity is not { } self || check?.Invoke(guard.Path) != null) continue;
            plan.Items.Add(new TrashItem
            {
                Path = path, DiskPath = guard.Path, Kind = TrashItemKind.CueSheet, Size = self.Size, TrackIds = [], Rows = rows,
                RequiresImages = images.Select(i => leaving[i]).Order(StringComparer.Ordinal).ToList(), Guards = [guard],
            });
        }
        return plan;
    }

    private static TrashGuard Guard(string path, PathCanon canon, Func<string, FileIdentity?> identity)
    {
        var disk = canon.Physical(path, following: false);
        return new TrashGuard(disk, identity(disk));
    }

    /// <summary>
    /// Нужен ли файл листу CUE, который лежит на диске сейчас, — в том числе появившемуся после подтверждения. null — нет.
    /// </summary>
    /// <param name="leaving">
    /// Листы, которые уходят этим же планом (ключ → подтверждённый отпечаток). Когда из «01.flac» и «01.mp3» ушёл первый,
    /// лист указывает уже на второй — это не новая зависимость.
    /// </param>
    public static TrashObstacle? DiskDependency(TrashItem item, SheetScan scan, IReadOnlyDictionary<string, FileIdentity> leaving)
    {
        if (item.Kind == TrashItemKind.CueSheet) return null;
        var canon = new PathCanon();
        var folders = new FolderListings();
        var key = canon.Key(item.Path);
        if (scan.UnreadableFolders is [var unread, ..]) return new(TrashReason.CueSheetUnreadable, unread);
        if (Path.GetDirectoryName(canon.Physical(item.Path)) is { } own && folders[own] == null) return new(TrashReason.CueSheetUnreadable, own);
        var coverage = new CueCoverage(item.Rows, canon);
        foreach (var sheet in scan.Naming(item.Path, canon, folders))
        {
            var sheetKey = canon.Key(sheet);
            if (leaving.TryGetValue(sheetKey, out var confirmed) && FileIdentity.Read(sheet) == confirmed) continue;
            var answer = CueSheetLinks.Read(sheet, canon, folders);
            if (answer.Map.TryGetValue(key, out var segments) && !coverage.Covers(segments, sheetKey)) return new(TrashReason.CueSheetIncomplete);
            if (answer.Kind == SheetCheck.State.Unreadable) return new(TrashReason.CueSheetUnreadable, sheet);
        }
        return null;
    }

    /// <summary>Что делается вокруг каждого файла.</summary>
    public sealed class Hooks
    {
        /// <summary>Записи медиатеки за файлом те же, что подтверждены.</summary>
        public Func<TrashItem, Task<bool>> Verify { get; init; } = _ => Task.FromResult(true);
        /// <summary>Отпустить файл: играет, подготовлен к сведению, прослушивается.</summary>
        public Func<TrashItem, Task> Release { get; init; } = _ => Task.CompletedTask;
        /// <summary>Файл ушёл (true) или остался (false). Вызывается всегда, если вызывался <see cref="Release"/>.</summary>
        public Func<TrashItem, bool, Task> Done { get; init; } = (_, _) => Task.CompletedTask;
        /// <summary>Записать, что файл сейчас уйдёт (<c>win_trash_journal</c>). Не null — причина, по которой начинать нельзя.</summary>
        public Func<TrashItem, Task<string?>> Begin { get; init; } = _ => Task.FromResult<string?>(null);
        /// <summary>Подтверждённый файл в Корзине (true — убрать его записи) или нет (false). Ответ false — медиатека не пишется, дальше не идти.</summary>
        public Func<TrashItem, bool, Task<bool>> Settle { get; init; } = (_, _) => Task.FromResult(true);
    }

    /// <summary>
    /// Переносит файлы плана. Не вышло — файл остаётся, причина — в итоге. Отпечатки и листы CUE сверяются до того, как
    /// отпустить файл (музыка зря не прерывается), и ещё раз, с обновлением указателя листов, — самой Корзиной перед переносом.
    /// Отмена действует до начала переноса; уже начатый заканчивается вместе со своими записями.
    /// </summary>
    public static async Task<TrashOutcome> ExecuteAsync(TrashPlan plan, ITrash trash, SheetScan scan, Hooks? hooks = null, CancellationToken ct = default)
    {
        hooks ??= new Hooks();
        var outcome = new TrashOutcome();
        outcome.Failures.AddRange(plan.Refused);
        var canon = new PathCanon();
        var leaving = plan.Items.Where(i => i.Kind == TrashItemKind.CueSheet && i.Guards[0].Identity != null)
            .ToDictionary(i => canon.Key(i.Path), i => i.Guards[0].Identity!.Value);
        var stopped = false;
        foreach (var item in plan.Items.OrderBy(i => i.Kind == TrashItemKind.CueSheet)) // листы — после своих образов
        {
            void Fail(TrashReason reason, string? detail = null)
            {
                outcome.Failures.Add(new TrashFailure(item.Path, item.TrackIds.Count, reason, detail));
                if (reason == TrashReason.Changed) outcome.ChangedTrackIds.AddRange(item.TrackIds);
            }
            TrashObstacle? Obstacle()
            {
                if (ct.IsCancellationRequested) return new(TrashReason.Cancelled);
                if (DiskDependency(item, scan, leaving) is { } needed && Unchanged()) return needed;
                return Unchanged() ? null : new(TrashReason.Changed); // отпечатки — последними: листы читаются дольше
            }
            bool Unchanged() => item.Guards.All(g => FileIdentity.Read(g.Path) == g.Identity);

            if (stopped || ct.IsCancellationRequested) { Fail(TrashReason.Cancelled); continue; }
            if (!item.RequiresImages.All(outcome.TrashedFiles.ContainsKey)) { Fail(TrashReason.CueSheetKept); continue; }
            if (item.Guards[0].Identity is not { } expected) { Fail(TrashReason.Changed); continue; }
            // Сбой на одном файле не должен потерять итог уже ушедших: файл остаётся, дальше не идём.
            void Break(Exception ex)
            {
                AppLog.Error($"Корзина: перенос остановлен на «{item.Path}»", ex);
                stopped = true;
            }
            try
            {
                if (!await hooks.Verify(item).ConfigureAwait(false)) { Fail(TrashReason.Changed); continue; }
                if (await Task.Run(Obstacle, CancellationToken.None).ConfigureAwait(false) is { } early) { Fail(early.Reason, early.Detail); continue; }
                if (await hooks.Begin(item).ConfigureAwait(false) is { } unwritten) { Fail(TrashReason.Other, unwritten); stopped = true; continue; }
            }
            catch (Exception ex) { Break(ex); Fail(TrashReason.Other, ex.Message); continue; }
            bool gone = false, ours = false;
            try
            {
                // Окно может быть занято выходом (ждёт этот перенос) и не ответить: после отмены его не ждём.
                try { await hooks.Release(item).WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                var move = await Task.Run(() =>
                {
                    if (Obstacle() is { } kept) return new TrashMove(false, Reason: kept.Reason, Detail: kept.Detail);
                    var answer = trash.Move(item.DiskPath, expected, () =>
                    {
                        if (ct.IsCancellationRequested) return new(TrashReason.Cancelled);
                        if (item.Kind != TrashItemKind.CueSheet) scan.Refresh();
                        return Obstacle();
                    });
                    // Ответу не верим на слово: смотрим, есть ли файл на прежнем месте и тот ли лежит в Корзине.
                    gone = !File.Exists(item.DiskPath) && FileIdentity.Read(item.DiskPath) == null;
                    if (!answer.Moved || !gone || answer.Location is not { } location) return answer;
                    return FileIdentity.Read(location) is not { } there ? answer with { Moved = false, Reason = TrashReason.Unconfirmed }
                        : there.SameContent(expected) ? answer : new TrashMove(false, location, TrashReason.OtherFile);
                }, CancellationToken.None).ConfigureAwait(false);
                ours = move.Moved && gone;
                if (ours)
                {
                    outcome.TrashedFiles[item.Path] = move.Location;
                    outcome.TrashedTrackIds.AddRange(item.TrackIds);
                }
                else if (move.Reason == TrashReason.OtherFile) Fail(TrashReason.OtherFile, move.Location);
                else if (gone) Fail(TrashReason.Unconfirmed);
                else Fail(move.Moved ? TrashReason.Other : move.Reason, move.Detail);
            }
            catch (Exception ex)
            {
                Break(ex);
                gone = !File.Exists(item.DiskPath);
                if (gone) Fail(TrashReason.Unconfirmed); else Fail(TrashReason.Other, ex.Message);
            }
            stopped |= !await hooks.Settle(item, ours).ConfigureAwait(false);
            try { await hooks.Done(item, gone).WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Break(ex); }
        }
        return outcome;
    }
}

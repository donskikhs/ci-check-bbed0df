using Donskikh.Core.Database;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Library;

/// <summary>Очередь обращений к медиатеке (<c>LibraryService</c>): Корзина чередует базу и диск и не держит базу, пока ждёт диск.</summary>
public interface ILibraryRunner
{
    Task<T> Run<T>(Func<LibraryRepository, T> work);
}

/// <summary>
/// Вся операция Корзины: план → подтверждение в окне → новый обход папок за листами CUE, сверка с диском и базой →
/// защитная копия медиатеки → по одному файлу: журнал, перенос, удаление его записей.
/// </summary>
public sealed class TrashMover(ILibraryRunner library, ITrash trash)
{
    private TrashRowIndex? _rows;
    private SheetScan? _scan;
    /// <summary>Записи, удалённые этим переносом: лист CUE уходит после образа, когда их уже нет.</summary>
    private List<long> _removed = [];

    private async Task<List<TrashRow>> RowsAsync(IEnumerable<string> files, IEnumerable<string> sheets)
    {
        var known = _rows;
        var index = _rows = await library.Run(r => r.TrashRows(known)).ConfigureAwait(false);
        return await Task.Run(() => index.Rows(files, sheets)).ConfigureAwait(false);
    }

    /// <summary>Что уйдёт и что нет — для окна подтверждения.</summary>
    public async Task<TrashPlan> PlanAsync(IReadOnlyCollection<long> trackIds, string? notice = null, CancellationToken ct = default)
    {
        var found = (await library.Run(r => r.TracksByIds(trackIds)).ConfigureAwait(false)).ToDictionary(t => t.Id);
        var tracks = trackIds.Distinct().Where(found.ContainsKey).Select(id => found[id]).ToList();
        var files = tracks.Select(t => t.AudioPath).Where(p => !PathCanon.IsRemote(p)).Distinct().ToList();
        var sheets = tracks.Where(t => t.CuePath != null).Select(t => t.CuePath!).Distinct().ToList();
        var related = await RowsAsync(files, sheets).ConfigureAwait(false);
        if (_scan is { } known) await Task.Run(known.Refresh, ct).ConfigureAwait(false);
        else
        {
            var (roots, excluded) = await library.Run(r => (r.Folders().Select(f => f.Path).ToList(), r.ExcludedPaths())).ConfigureAwait(false);
            _scan = await Task.Run(() => new SheetScan(CueSheetIndex.Build(roots, excluded, ct), roots), ct).ConfigureAwait(false);
        }
        var scan = _scan;
        var plan = await Task.Run(() => TrackTrash.Plan(tracks, related,
            TrackTrash.SheetChecks(files, sheets.Concat(related.Where(r => r.CuePath != null).Select(r => r.CuePath!)), scan), trash.Check), ct).ConfigureAwait(false);
        return new TrashPlan { Items = plan.Items, Refused = plan.Refused, SelectedIds = trackIds.Distinct().ToList(), Notice = notice };
    }

    /// <summary>
    /// Выполнить подтверждённое. Запись удаляется сразу за своим файлом, у образа CUE — все его записи одной транзакцией:
    /// если компьютер выключат, расходится не больше одного файла, и его закончит
    /// <see cref="LibraryRepository.RecoverTrash"/>. Выход из программы ждёт конца переноса (<see cref="CriticalWork"/>);
    /// попросить закончить раньше — отменить <paramref name="ct"/>: уже начатый файл завершается. Старое подтверждение к изменившимся файлам, записям и листам не применяется: они остаются,
    /// а <c>Again</c> — свежий план для них, его показывают на новое подтверждение.
    /// </summary>
    /// <param name="last">Файл, который лучше переносить последним: он играет.</param>
    public async Task<(TrashOutcome Outcome, TrashPlan? Again)> MoveAsync(TrashPlan confirmed, TrackTrash.Hooks? hooks = null,
        Func<TrashItem, bool>? last = null, CancellationToken ct = default)
    {
        _removed = [];
        _scan = null; // пока окно ждало ответа, листы CUE могли появиться где угодно
        var current = await PlanAsync(confirmed.SelectedIds, ct: ct).ConfigureAwait(false);
        var (plan, stale) = confirmed.VerifiedAgainst(current);
        var outcome = new TrashOutcome();
        if (plan.Items.Count > 0)
        {
            using var work = CriticalWork.Begin("перенос в Корзину");
            // Копия — до первого файла: потом записи, рейтинги и история ушедших треков были бы только в ней.
            try { await library.Run(r => LibraryBackup.Create(r.Database, LibraryBackup.ProtectiveKind)).ConfigureAwait(false); }
            catch (LibraryBackup.BackupException ex) { outcome.BackupError = ex.Message; return (outcome, null); }
            var ordered = new TrashPlan { Items = plan.Items.OrderBy(i => last?.Invoke(i) == true).ToList(), Refused = plan.Refused };
            var recordChanged = new List<TrashFailure>();
            string? databaseError = null;
            outcome = await TrackTrash.ExecuteAsync(ordered, trash, _scan!, new TrackTrash.Hooks
            {
                Verify = StillMatchesAsync,
                Release = hooks?.Release ?? (_ => Task.CompletedTask),
                Done = hooks?.Done ?? ((_, _) => Task.CompletedTask),
                Begin = async item =>
                {
                    try { return await library.Run(r => { r.BeginTrash(item, _rows); return (string?)null; }).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
                    {
                        AppLog.Error("Корзина: журнал не записан, файл не тронут", ex);
                        return ex.Message;
                    }
                },
                Settle = async (item, ours) =>
                {
                    try
                    {
                        var rows = ours && item.Kind != TrashItemKind.CueSheet ? item.Rows : [];
                        var ids = await library.Run(r => r.FinishTrash(item.DiskPath, rows, _rows)).ConfigureAwait(false);
                        _removed.AddRange(ids);
                        if (rows.Count > 0 && item.TrackIds.Count(id => !ids.Contains(id)) is > 0 and var kept)
                            recordChanged.Add(new TrashFailure(item.Path, kept, TrashReason.RecordChanged));
                        return true;
                    }
                    catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
                    {
                        // Откат транзакции: записи этого файла на месте, строка журнала тоже — закончит следующий запуск.
                        databaseError = ex.Message;
                        AppLog.Error("Корзина: файл ушёл, записи не удалены", ex);
                        return false;
                    }
                },
            }, ct).ConfigureAwait(false);
            outcome.RemovedTrackIds = _removed;
            outcome.DatabaseError = databaseError;
            outcome.Failures.AddRange(recordChanged);
        }
        else outcome.Failures.AddRange(plan.Refused);
        foreach (var item in stale)
        {
            outcome.Failures.Add(new TrashFailure(item.Path, item.TrackIds.Count, TrashReason.Changed));
            outcome.ChangedTrackIds.AddRange(item.TrackIds);
        }

        AppLog.Info($"Корзина: файлов {outcome.TrashedFiles.Count}, треков {outcome.TrashedTrackIds.Count}, записей удалено {outcome.RemovedTrackIds.Count}, " +
                    $"изменилось {outcome.ChangedTrackIds.Count}, не удалось {outcome.Failures.Count}");
        foreach (var f in outcome.Failures.Take(20)) AppLog.Info($"Корзина, остался: {f.Path}: {f.Reason} {f.Detail}");

        if (outcome.DatabaseError != null || outcome.ChangedTrackIds.Count == 0 || ct.IsCancellationRequested) return (outcome, null);
        var notice = Localizer.T("Список изменился — подтвердите заново.");
        var others = outcome.Failures.Where(f => f.Reason != TrashReason.Changed).ToList();
        if (others.Count > 0) notice += "\n\n" + TrashOutcome.Reasons(others);
        try
        {
            var again = await PlanAsync(outcome.ChangedTrackIds, notice, ct).ConfigureAwait(false);
            return (outcome, again.IsEmpty ? null : again);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            AppLog.Error("Корзина: новый план не построен", ex); // итог уже ушедших файлов важнее
            return (outcome, null);
        }
    }

    private async Task<bool> StillMatchesAsync(TrashItem item)
    {
        var sheet = item.Kind == TrashItemKind.CueSheet;
        var rows = await RowsAsync(sheet ? [] : [item.Path], sheet ? [item.Path] : []).ConfigureAwait(false);
        return rows.ToHashSet().SetEquals(item.Rows.Where(r => !_removed.Contains(r.Id)));
    }
}

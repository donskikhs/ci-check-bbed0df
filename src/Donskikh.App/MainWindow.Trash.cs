using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// «Переместить в Корзину…» (Mac 1.1.17): только из меню, без сочетаний клавиш, всегда с подтверждением. Правила —
/// <see cref="TrackTrash"/>, сама операция — <see cref="TrashMover"/>.
/// </summary>
public partial class MainWindow
{
    /// <summary>Корзина системы; в тестах подменяется.</summary>
    internal ITrash Trash { get; set; } = SystemTrash.Create();

    private bool _trashing, _closeAfterTrash;
    private CancellationTokenSource? _trashMoving;
    private DateTime? _closeHeldSince;

    /// <summary>
    /// Файлы уходят в Корзину, а окно закрывают: сначала заканчивается текущий файл и удаляются записи ушедших (остальные
    /// остаются на месте), потом окно закрывается само. Иначе ушедшие остались бы в медиатеке «без файла».
    /// </summary>
    private bool HoldCloseForTrash()
    {
        if (_trashMoving == null) return false;
        _closeHeldSince ??= DateTime.UtcNow;
        if (DateTime.UtcNow - _closeHeldSince > ExitPatience)
        {
            // Корзина Windows не отвечает: второе закрытие — без неё. Журнал переноса сверит файл при следующем запуске.
            AppLog.Warn("Выход: Корзина не отвечает — закрываюсь, не дождавшись её");
            return false;
        }
        _closeAfterTrash = true;
        StopTrashSoon();
        AppLog.Info("Выход: сначала заканчиваю перенос в Корзину");
        return true;
    }

    /// <summary>
    /// Закончить перенос после текущего файла; остальные остаются на месте. Сразу возвращается. Дождаться —
    /// <see cref="CriticalWork.WaitAll"/>, в том числе в потоке окна: после отмены перенос окно уже не спрашивает.
    /// </summary>
    internal void StopTrashSoon() => _trashMoving?.Cancel();

    internal async Task MoveToTrashAsync(IReadOnlyList<Track> tracks)
    {
        if (_library == null || _trashing || tracks.Count == 0) return;
        _trashing = true;
        var busy = L.T("Проверяю файлы перед переносом в Корзину…");
        try
        {
            var mover = new TrashMover(_library, Trash);
            StatusText.Text = busy;
            await WaitScanAsync();
            var plan = await mover.PlanAsync(tracks.Select(t => t.Id).ToList(), ct: _closeScans.Token);
            while (true)
            {
                if (StatusText.Text == busy) StatusText.Text = "";
                if (plan.IsEmpty)
                {
                    if (plan.Refused.Count > 0) await MessageWindow.Show(this, L.T("Нельзя переместить в Корзину"), TrashOutcome.Reasons(plan.Refused));
                    return;
                }
                if (!await MessageWindow.Show(this, L.T("Переместить в Корзину"), TrashMessage(plan),
                        primary: L.T("Переместить в Корзину"), secondary: L.T("Отмена"), cancelIsDefault: true)) return;
                StatusText.Text = busy = L.T("Перемещаю файлы в Корзину…");
                var (outcome, again) = await ExecuteTrashAsync(mover, plan);
                if (_closeAfterTrash) return;
                if (again != null) { plan = again; continue; }
                if (StatusText.Text == busy) StatusText.Text = outcome.TrashedTrackIds.Count > 0 ? outcome.Summary : "";
                await ShowTrashOutcomeAsync(outcome);
                return;
            }
        }
        catch (OperationCanceledException) { } // окно закрывается
        catch (Exception ex) when (!_closing)
        {
            AppLog.Error("Корзина", ex);
            await MessageWindow.Show(this, L.T("Файлы не перемещены в Корзину"), ex.Message);
        }
        catch (Exception ex) { AppLog.Error("Корзина: окно закрылось раньше", ex); }
        finally
        {
            _trashing = false;
            if (_closeAfterTrash && !_closing) Dispatcher.UIThread.Post(Close);
        }
    }

    private async Task<(TrashOutcome Outcome, TrashPlan? Again)> ExecuteTrashAsync(TrashMover mover, TrashPlan plan)
    {
        await WaitScanAsync();
        var analysis = _analysis != null && await _analysis.PauseAsync(); // анализ держит свои файлы открытыми
        var auto = _autoAnalyze;
        using var moving = _trashMoving = CancellationTokenSource.CreateLinkedTokenSource(_closeScans.Token);
        try
        {
            // Играющий файл — последним: музыка не прерывается раньше времени и переходит к треку, который остаётся.
            var playing = plan.Items.Where(i => _player?.HasLoaded(i) == true).Select(i => i.Path).ToHashSet();
            var result = await mover.MoveAsync(plan, new TrackTrash.Hooks
            {
                Release = item => Dispatcher.UIThread.InvokeAsync(() => _player?.ReleaseFileAsync(item) ?? Task.CompletedTask),
                Done = (_, gone) => Dispatcher.UIThread.InvokeAsync(() => _player?.FileReleased(gone)).GetTask(),
            }, last: i => playing.Contains(i.Path), ct: moving.Token);
            if (_closing) return result;
            _player?.TrashFinished(result.Outcome.RemovedTrackIds.ToHashSet());
            if (result.Outcome.TrashedFiles.Count > 0) await ReloadAsync();
            return result;
        }
        finally
        {
            _trashMoving = null;
            if (analysis && !_closing && !_closeAfterTrash && (_autoAnalyze || !auto)) _analysis?.AnalyzePending(); // выключили, пока файлы уходили в Корзину — не начинать
        }
    }

    /// <summary>Текст окна подтверждения: сколько и что уйдёт, образы CUE, что останется.</summary>
    internal static string TrashMessage(TrashPlan plan)
    {
        const int shown = 8;
        var lines = new List<string>();
        if (plan.Notice != null) lines.Add(plan.Notice);
        lines.Add(L.F("Переместить {0} в Корзину?", Plural(plan.TrackCount, "трек", "трека", "треков")));
        var names = string.Join('\n', plan.Items.Take(shown).Select(i => Path.GetFileName(i.Path)));
        if (plan.Items.Count > shown) names += L.F("\n…и ещё {0}", plan.Items.Count - shown);
        lines.Add(names);
        lines.Add(L.F("Файлы ({0}, всего {1}) будут перемещены в Корзину, записи — удалены из медиатеки и плейлистов. Вернуть файлы можно из Корзины Windows.",
            plan.Items.Count, SizeText(plan.TotalSize)));
        if (plan.CueImageCount > 0)
            lines.Add(L.F("Образы CUE целиком: {0} — выбраны все их треки. Лист .cue уходит вместе с образом, только если выбраны все треки этого листа.", plan.CueImageCount));
        if (plan.Refused.Count > 0) lines.Add(L.F("Не будут перемещены: {0}", plan.Refused.Count) + "\n" + TrashOutcome.Reasons(plan.Refused, 4));
        return string.Join("\n\n", lines);
    }

    private static string SizeText(long bytes) =>
        bytes >= 1L << 30 ? L.F("{0:0.0} ГБ", bytes / (double)(1L << 30)) : L.F("{0:0.0} МБ", bytes / (double)(1L << 20));

    /// <summary>Одно окно на весь перенос: ошибка базы и итог по файлам вместе.</summary>
    private async Task ShowTrashOutcomeAsync(TrashOutcome outcome)
    {
        if (_closing) return;
        if (outcome.BackupError is { } backup)
        {
            await MessageWindow.Show(this, L.T("Удаление отменено"), backup + "\n\n" + L.T("Медиатека не изменилась."));
            return;
        }
        if (outcome.DatabaseError == null && outcome.Failures.Count == 0) return;
        var title = outcome.DatabaseError != null ? L.T("Файлы в Корзине, но записи не удалены из медиатеки")
            : outcome.Failures.All(f => f.Reason == TrashReason.Changed) ? L.T("Список изменился — подтвердите заново")
            : outcome.TrashedTrackIds.Count == 0 ? L.T("Файлы не перемещены в Корзину") : L.T("Не все файлы перемещены в Корзину");
        var parts = new List<string>();
        if (outcome.DatabaseError != null) parts.Add(outcome.DatabaseError);
        if (outcome.Failures.Count > 0) parts.Add(outcome.Summary + "\n\n" + TrashOutcome.Reasons(outcome.Failures));
        var left = outcome.Failures.Select(f => f.Path).FirstOrDefault(p => !PathCanon.IsRemote(p) && File.Exists(p));
        var reveal = left == null ? null : OperatingSystem.IsWindows() ? L.T("Показать в Проводнике") : L.T("Показать в Finder");
        if (reveal == null) await MessageWindow.Show(this, title, string.Join("\n\n", parts));
        else if (await MessageWindow.Show(this, title, string.Join("\n\n", parts), primary: reveal, secondary: L.T("Закрыть"), cancelIsDefault: true)) Reveal(left!);
    }
}

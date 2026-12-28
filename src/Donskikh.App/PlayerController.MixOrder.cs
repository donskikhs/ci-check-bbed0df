using Donskikh.Core.Mixing;
using Donskikh.Core.Models;
using Donskikh.Core.Player;
using Donskikh.Core;

namespace Donskikh.App;

public enum ArrangeOutcome
{
    /// <summary>Порядок изменён.</summary>
    Arranged,
    /// <summary>Нынешний порядок не хуже найденного.</summary>
    AlreadyBest,
    /// <summary>Меньше двух треков с известным темпом или тональностью.</summary>
    NotAnalysed,
    /// <summary>Перемешивание: порядок очереди не действует.</summary>
    Shuffled,
    /// <summary>Список изменился, пока шёл расчёт.</summary>
    Changed,
    /// <summary>Переставлять нечего.</summary>
    Nothing,
}

/// <summary>Чем кончилось «Выстроить для сведения»: сколько треков выстроено и сколько среди них без анализа.</summary>
public readonly record struct ArrangeResult(ArrangeOutcome Outcome, int Count = 0, int Unanalysed = 0);

/// <summary>
/// «Выстроить очередь для сведения» (Mac 1.1.5): треки после играющего переставляются так, чтобы переходы между
/// соседями были удачнее (темп, тональность, энергия, строение). Играющий трек и все записи (с повторами) сохраняются.
/// Один расчёт за раз; если очередь за время расчёта изменилась — результат не применяется.
/// </summary>
public sealed partial class PlayerController
{
    private bool _arranging;

    public bool IsArrangingQueue => _arranging;

    /// <summary>Есть что выстраивать: после играющего хотя бы два трека, и расчёт не идёт.</summary>
    public bool CanArrangeQueue => !_arranging && _queue.Tracks.Count - ((_queue.CurrentIndex ?? -1) + 1) > 1;

    /// <summary>Выстроить треки после играющего. Почему порядок не изменился — в ответе: раньше кнопка молчала (отзыв 28.12.2026).</summary>
    public async Task<ArrangeResult> ArrangeQueueForMixAsync()
    {
        if (!CanArrangeQueue) return new(ArrangeOutcome.Nothing);
        if (_queue.IsShuffleEnabled) return new(ArrangeOutcome.Shuffled);
        var snapshot = _queue.Tracks.Select(t => t.Id).ToList();
        var currentIndex = _queue.CurrentIndex;
        var start = (currentIndex ?? -1) + 1;
        var pinned = currentIndex is { } ci && ci < _queue.Tracks.Count;
        var source = _queue.Tracks.Skip(pinned ? start - 1 : start).ToList();
        _arranging = true;
        Changed?.Invoke();
        try
        {
            var (order, outcome, unknown) = await OrderForMixAsync(source, pinned);
            if (order == null) return new(outcome, Unanalysed: unknown);
            // Очередь изменилась за время расчёта — устаревший порядок не применяется.
            if (_queue.IsShuffleEnabled || _queue.CurrentIndex != currentIndex || !_queue.Tracks.Select(t => t.Id).SequenceEqual(snapshot))
            {
                AppLog.Info("Выстраивание очереди отменено: очередь изменилась");
                return new(ArrangeOutcome.Changed);
            }
            var upcoming = pinned ? order.Skip(1).Select(i => i - 1).ToList() : order.ToList();
            _queue.ReorderUpcoming(upcoming);
            CancelPreparedMixIfStale();
            PrepareNext();
            return new(ArrangeOutcome.Arranged, upcoming.Count, unknown);
        }
        finally
        {
            _arranging = false;
            Changed?.Invoke();
        }
    }

    /// <summary>Порядок треков лучше нынешнего (первый — на месте, если <paramref name="pinned"/>); null — почему его нет.</summary>
    internal async Task<(int[]? Order, ArrangeOutcome Outcome, int Unanalysed)> OrderForMixAsync(IReadOnlyList<Track> tracks, bool pinned)
    {
        var items = tracks.Select(t => MixOrder.Item.From(WithStructure(t))).ToList();
        var unknown = items.Count(i => i.Bpm == null && i.Camelot == null);
        if (items.Count - unknown < 2) return (null, ArrangeOutcome.NotAnalysed, unknown);
        var maxTempo = _automix.MaxTempoChange;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var order = await Task.Run(() => MixOrder.Better(items, pinned ? 0 : null, maxTempo));
        AppLog.Info($"Порядок для сведения: {items.Count} треков, без анализа {unknown}, за {watch.Elapsed.TotalSeconds:0.00} с{(order == null ? ", нынешний не хуже" : "")}");
        return (order, order == null ? ArrangeOutcome.AlreadyBest : ArrangeOutcome.Arranged, unknown);
    }

    /// <summary>При перемешивании порядок строк ни на что не влияет — сортировать нечего.</summary>
    public bool CanSortQueue(IReadOnlyCollection<int> selected) =>
        !_arranging && !_queue.IsShuffleEnabled && QueueSort.Places(_queue.Tracks.Count, _queue.CurrentIndex, selected).Count > 1;

    /// <summary>Отсортировать следующие треки (выделенные или все). Играющий не прерывается. Возвращает, изменился ли порядок.</summary>
    public async Task<bool> SortQueueAsync(QueueSortKey key, IReadOnlyCollection<int> selected)
    {
        if (!CanSortQueue(selected)) return false;
        var (tracks, current) = (_queue.Tracks.ToList(), _queue.CurrentIndex);
        _arranging = true;
        try
        {
            // В очереди бывает вся медиатека: сравнение десятков тысяч названий окно не держит.
            if (await Task.Run(() => QueueSort.Order(tracks, current, selected, key)) is not { } order) return false;
            if (_queue.CurrentIndex != current || !_queue.Tracks.Select(t => t.Id).SequenceEqual(tracks.Select(t => t.Id))) return false;
            _queue.ReorderUpcoming(order);
        }
        finally { _arranging = false; }
        CancelPreparedMixIfStale();
        AppLog.Info($"Очередь отсортирована: {key}");
        QueueChanged();
        return true;
    }

    /// <summary>
    /// Следующий трек сменился — подготовленный автоматический переход устарел. Уже звучащий переход не обрывается, а
    /// сдвиг того же трека на другое место (добавили выше) ничего не меняет: по окончании он ищется по номеру трека.
    /// </summary>
    private void CancelPreparedMixIfStale()
    {
        if (_prepared is { IsManual: false } p && _service.TransitionProgress == null && NextTrackId != p.Track.Id) CancelPreparedMix();
    }
}

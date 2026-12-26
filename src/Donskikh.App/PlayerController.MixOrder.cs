using Donskikh.Core;
using Donskikh.Core.Mixing;

namespace Donskikh.App;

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

    /// <summary>Выстроить; возвращает, сколько треков переставлено (0 — нечего или очередь изменилась).</summary>
    public async Task<int> ArrangeQueueForMixAsync()
    {
        if (!CanArrangeQueue) return 0;
        var snapshot = _queue.Tracks.Select(t => t.Id).ToList();
        var currentIndex = _queue.CurrentIndex;
        var start = (currentIndex ?? -1) + 1;
        var current = currentIndex is { } ci && ci < _queue.Tracks.Count ? _queue.Tracks[ci] : null;
        var source = (current != null ? new[] { current } : []).Concat(_queue.Tracks.Skip(start)).ToList();
        var items = source.Select(t => MixOrder.Item.From(WithStructure(t))).ToList();
        var pinned = current != null;
        var maxTempo = _automix.MaxTempoChange;
        _arranging = true;
        Changed?.Invoke();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var order = await Task.Run(() => MixOrder.Order(items, pinned ? 0 : null, maxTempo));
            if (order == null) return 0;
            // Очередь изменилась за время расчёта — устаревший порядок не применяется.
            if (_queue.CurrentIndex != currentIndex || !_queue.Tracks.Select(t => t.Id).SequenceEqual(snapshot))
            {
                AppLog.Info("Выстраивание очереди отменено: очередь изменилась");
                return 0;
            }
            var upcoming = pinned ? order.Skip(1).Select(i => i - 1).ToList() : order.ToList();
            _queue.ReorderUpcoming(upcoming);
            CancelPreparedMixIfStale();
            PrepareNext();
            AppLog.Info($"Очередь выстроена для сведения: {upcoming.Count} треков за {watch.Elapsed.TotalSeconds:0.00} с");
            return upcoming.Count;
        }
        finally
        {
            _arranging = false;
            Changed?.Invoke();
        }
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

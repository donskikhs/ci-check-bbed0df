using Donskikh.Core;
using Donskikh.Core.Player;

namespace Donskikh.App;

/// <summary>Итог попытки повести очередь за перестановкой списка.</summary>
public enum QueueFollowResult
{
    /// <summary>Очередь переставлена.</summary>
    Followed,
    /// <summary>Очередь уже другая или правлена вручную — связи больше нет.</summary>
    NotLinked,
    /// <summary>Состав списка изменился (добавили или убрали треки) — очередь не трогается.</summary>
    Different,
}

/// <summary>Очередь идёт за перестановкой в списке (Mac 1.1.13) — см. <c>MainWindow.QueueFollow.cs</c>.</summary>
public sealed partial class PlayerController
{
    /// <summary>Номер текущей очереди (растёт при каждой замене).</summary>
    public int QueueEpoch => _queue.Epoch;

    /// <summary>
    /// Переставить очередь под новый порядок списка. <paramref name="epoch"/> и <paramref name="linkedIds"/> — очередь в момент
    /// связи: если её с тех пор заменили или правили вручную, ничего не меняется. Играющий трек не прерывается.
    /// </summary>
    public QueueFollowResult FollowSourceOrder(int epoch, IReadOnlyList<long> linkedIds, IReadOnlyList<long> newIds)
    {
        if (_queue.Epoch != epoch || _queue.IsDetachedFromSource
            || !_queue.Tracks.Select(t => t.Id).SequenceEqual(linkedIds)) return QueueFollowResult.NotLinked;
        if (PlaybackQueue.FollowPositions(linkedIds, newIds) is not { } positions) return QueueFollowResult.Different;
        if (!_queue.Reorder(positions)) return QueueFollowResult.Followed;
        // Следующий трек мог смениться — подготовленный автоматический переход устарел.
        CancelPreparedMixIfStale();
        SaveSnapshot();
        Changed?.Invoke();
        return QueueFollowResult.Followed;
    }
}

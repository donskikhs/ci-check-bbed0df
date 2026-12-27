using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.App;

/// <summary>Итог попытки повести очередь за перестановкой списка.</summary>
public enum QueueFollowResult
{
    /// <summary>Очередь стала такой же, как список.</summary>
    Followed,
    /// <summary>Очередь и так идёт как список.</summary>
    Unchanged,
    /// <summary>Очередь уже другая или правлена вручную — связи больше нет.</summary>
    NotLinked,
    /// <summary>Состав папки или умного плейлиста изменился, или список опустел — очередь не трогается.</summary>
    Different,
}

/// <summary>Очередь идёт за перестановкой в списке (Mac 1.1.13) — см. <c>MainWindow.QueueFollow.cs</c>.</summary>
public sealed partial class PlayerController
{
    /// <summary>Номер текущей очереди (растёт при каждой замене).</summary>
    public int QueueEpoch => _queue.Epoch;

    /// <summary>Плейлист, из которого запущена очередь (<see cref="PlaybackQueue.PlaylistId"/>).</summary>
    public long? QueuePlaylistId => _queue.PlaylistId;

    /// <summary>Очередь собирали руками — с плейлистом её сама программа не связывает.</summary>
    public bool QueueIsEditedByHand => _queue.IsEditedByHand;

    /// <summary>
    /// Повести очередь за списком. <paramref name="epoch"/> — номер очереди в момент связи: если её с тех пор заменили или
    /// правили вручную, ничего не меняется. Играющий трек не прерывается.
    /// </summary>
    /// <param name="composition">Идти и за добавленными и убранными треками (обычный плейлист), а не только за порядком.</param>
    public QueueFollowResult FollowSourceOrder(int epoch, IReadOnlyList<Track> list, bool composition)
    {
        if (_queue.Epoch != epoch || _queue.IsDetachedFromSource || _queue.CurrentIndex is not { } current) return QueueFollowResult.NotLinked;
        if (QueueFromList.Follow(list, _queue.Tracks, current) is not { } next) return QueueFollowResult.Different;
        if (!composition && PlaybackQueue.FollowPositions(_queue.Tracks.Select(t => t.Id).ToList(), next.Tracks.Select(t => t.Id).ToList()) is null)
            return QueueFollowResult.Different;
        var before = NextTrackId;
        if (!_queue.FollowSource(next.Tracks, next.Index)) return QueueFollowResult.Unchanged;
        // Следующий трек мог смениться — подготовленный автоматический переход устарел.
        CancelPreparedMixIfStale();
        SaveSnapshot();
        // Без автосведения следующий файл уже открыт декой: без этого после текущего зазвучал бы прежний, убранный из списка.
        if (NextTrackId != before) QueueChanged(); else Changed?.Invoke();
        return QueueFollowResult.Followed;
    }

    /// <summary>Файл, который дека уже открыла следующим (для проверок).</summary>
    internal long? OpenedNextId => _service.NextTag is (int _, long id) ? id : null;

    private long? NextTrackId => _queue.PeekNextIndex() is { } i && i < _queue.Tracks.Count ? _queue.Tracks[i].Id : null;

    /// <summary>Очередь в точности равна этому списку — дальше идёт за ним (см. <see cref="PlaybackQueue.Attach"/>).</summary>
    public bool AttachQueue(IReadOnlyList<Track> list, long playlistId) =>
        QueueFromList.IsFrom(list, _queue.Tracks) && _queue.Attach(_queue.Tracks.Select(t => t.Id).ToList(), playlistId);

    /// <summary>
    /// После какой строки очереди ставить «следующий». Пока звучит переход, играющим считается ещё уходящий трек, но место под ним
    /// уже занято: вступающий останется за ним, а всё, что между ними, не прозвучит. Поэтому — после вступающего.
    /// </summary>
    public int? NextAnchorIndex
    {
        get
        {
            if (_queue.CurrentIndex is not { } current) return null;
            if (_service.TransitionProgress == null || _prepared is not { } p) return current;
            if (p.Index < _queue.Tracks.Count && _queue.Tracks[p.Index].Id == p.Track.Id) return p.Index;
            var at = _queue.Tracks.ToList().FindIndex(t => t.Id == p.Track.Id);
            return at >= 0 ? at : current;
        }
    }
}

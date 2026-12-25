using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.App;

/// <summary>
/// Очередь идёт за перестановкой в списке (Mac 1.1.13, просьба автора 30.11; <c>AppModel.followSourceOrder</c>):
/// перетащили песню в играющем плейлисте или в своём порядке папки («В начало/конец», «Упорядочить по имени») —
/// очередь сразу переставляется, играющий трек не прерывается, следующим звучит то, что теперь за ним в списке.
/// Связь заводится, только если список запущен своим порядком целиком (без поиска, фильтров и сортировки) и
/// живёт, пока очередь та же (<see cref="PlaybackQueue.Epoch"/>) и её не правили вручную
/// (<see cref="PlaybackQueue.IsDetachedFromSource"/>: «Играть следующим», удаление, «Выстроить» и т. п.).
/// </summary>
public partial class MainWindow
{
    /// <summary>Связь очереди со списком: источник, номер очереди и треки очереди в момент связи.</summary>
    internal sealed record QueueFollowLink(TrackSource Source, int Epoch, IReadOnlyList<long> TrackIds, (long, long?)? Start = null);

    internal QueueFollowLink? FollowLink { get; private set; }

    /// <summary>Список можно «вести»: плейлист или папка, показан своим порядком и целиком.</summary>
    private bool CanFollow(TrackSource source) =>
        source is TrackSource.Playlist or TrackSource.Folder or TrackSource.Subfolder
        && ShowsOwnOrder && _visible.Count == _rows.Count;

    /// <summary>Запуск из таблицы: если очередь — ровно этот список своим порядком, заводится связь.</summary>
    private void LinkQueueToSource(IReadOnlyList<Track> queued, TrackRow? start = null)
    {
        FollowLink = null;
        if (_player == null || !CanFollow(_source)) return;
        var ids = queued.Select(t => t.Id).ToList();
        (long, long?)? key = start == null ? null : RowKey(start);
        if (!ids.SequenceEqual(SourceOrderIds(_rows, key))) return;
        FollowLink = new QueueFollowLink(_source, _player.QueueEpoch, ids, key);
    }

    /// <summary>Треки списка своим порядком, каждый один раз — так же, как очередь строится в <see cref="PlayFromList"/>.</summary>
    private static List<long> SourceOrderIds(IReadOnlyList<TrackRow> rows, (long, long?)? start)
    {
        // У повторов в очереди остаётся тот, что ближе вниз от строки запуска, — порядок считается от неё же.
        var at = start is { } key ? rows.ToList().FindIndex(r => RowKey(r) == key) : 0;
        return rows.Count == 0 ? [] : QueueFromList.Build(rows.Select(r => r.Track).ToList(), Math.Max(0, at)).Tracks.Select(t => t.Id).ToList();
    }

    /// <summary>Плейлист запущен из среднего плеера целиком и своим порядком — очередь пойдёт за перестановкой и там.</summary>
    internal void LinkQueueToPanel(TrackSource source, IReadOnlyList<TrackRow> rows, TrackRow start)
    {
        FollowLink = null;
        if (_player == null || source is not TrackSource.Playlist(var id) || IsSmartPlaylist(id)) return;
        var ids = _player.QueueTracks.Select(t => t.Id).ToList();
        if (ids.SequenceEqual(SourceOrderIds(rows, RowKey(start)))) FollowLink = new QueueFollowLink(source, _player.QueueEpoch, ids, RowKey(start));
    }

    internal void FollowPanelOrder(TrackSource source, IReadOnlyList<TrackRow> rows) => FollowSourceOrder(source, rows);

    /// <summary>Список перечитан: если он связан с очередью и в нём тот же набор в другом порядке — очередь идёт за ним.</summary>
    private void FollowSourceOrder(TrackSource source, IReadOnlyList<TrackRow> rows)
    {
        if (FollowLink is not { } link || _player == null || !Equals(link.Source, source)) return;
        var newIds = SourceOrderIds(rows, link.Start);
        if (newIds.SequenceEqual(link.TrackIds)) return;
        switch (_player.FollowSourceOrder(link.Epoch, link.TrackIds, newIds))
        {
            case QueueFollowResult.Followed:
                FollowLink = link with { Epoch = _player.QueueEpoch, TrackIds = newIds };
                AppLog.Info($"Очередь пошла за новым порядком списка: {newIds.Count} треков");
                break;
            case QueueFollowResult.NotLinked:
                FollowLink = null;
                break;
            case QueueFollowResult.Different:
                AppLog.Info("Состав списка изменился — очередь оставлена как есть");
                FollowLink = null;
                break;
        }
    }
}

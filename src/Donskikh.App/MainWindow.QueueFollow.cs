using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.App;

/// <summary>
/// Очередь идёт за перестановкой в списке (Mac 1.1.13, просьба автора 30.11; <c>AppModel.followSourceOrder</c>):
/// перетащили песню в играющем плейлисте или в своём порядке папки («В начало/конец», «Упорядочить по имени») —
/// очередь сразу переставляется, играющий трек не прерывается, следующим звучит то, что теперь за ним в списке.
/// С 0.19.12 (отчёт 1d7b35) обычный плейлист ведёт очередь и при добавлении и удалении треков: раньше первое же добавление
/// рвало связь, и новые треки пропускались.
/// Связь заводится, только если список запущен своим порядком целиком (без поиска, фильтров и сортировки) и
/// живёт, пока очередь та же (<see cref="PlaybackQueue.Epoch"/>) и её не правили вручную
/// (<see cref="PlaybackQueue.IsDetachedFromSource"/>: «Играть следующим», удаление, «Выстроить» и т. п.).
/// </summary>
public partial class MainWindow
{
    /// <summary>Связь очереди со списком: источник, номер очереди и строки списка, за которыми она уже пошла.</summary>
    internal sealed record QueueFollowLink(TrackSource Source, int Epoch, IReadOnlyList<long> ListIds);

    internal QueueFollowLink? FollowLink { get; private set; }

    /// <summary>Список можно «вести»: плейлист или папка, показан своим порядком и целиком.</summary>
    private bool CanFollow(TrackSource source) =>
        source is TrackSource.Playlist or TrackSource.Folder or TrackSource.Subfolder
        && ShowsOwnOrder && _visible.Count == _rows.Count;

    /// <summary>Запуск из таблицы: если очередь — ровно этот список своим порядком, заводится связь.</summary>
    private void LinkQueueToSource(IReadOnlyList<Track> queued, TrackRow? start = null)
    {
        FollowLink = null;
        if (_player == null || _rowsSource is not { } source || !CanFollow(source)) return;
        var ids = queued.Select(t => t.Id).ToList();
        (long, long?)? key = start == null ? null : RowKey(start);
        if (!ids.SequenceEqual(SourceOrderIds(_rows, key))) return;
        FollowLink = new QueueFollowLink(source, _player.QueueEpoch, ListIds(_rows));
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
        // Пропавшие на диске в очередь не попали — и сравнивать без них.
        if (ids.SequenceEqual(SourceOrderIds(rows.Where(r => !r.Track.IsMissing).ToList(), RowKey(start)))) FollowLink = new QueueFollowLink(source, _player.QueueEpoch, ListIds(rows));
    }

    internal void FollowPanelOrder(TrackSource source, IReadOnlyList<TrackRow> rows) => FollowSourceOrder(source, rows);

    private static List<long> ListIds(IReadOnlyList<TrackRow> rows) => rows.Select(r => r.Track.Id).ToList();

    /// <summary>
    /// Связи нет, но очередь — ровно этот плейлист (плеер перезапустили посреди сета): дальше она идёт за ним.
    /// Спрашивается и перед правкой плейлиста: после неё сравнивать уже не с чем.
    /// </summary>
    private void LinkIfSameList(TrackSource source, IReadOnlyList<TrackRow> rows)
    {
        // Связь прежней очереди (с тех пор запустили другой список) новой не мешает.
        if (FollowLink is { } old && _player != null && old.Epoch != _player.QueueEpoch) FollowLink = null;
        if (FollowLink != null || _player == null || source is not TrackSource.Playlist(var id) || IsSmartPlaylist(id)) return;
        // Играет другой плейлист с теми же треками (копия на другой вечер) — очередь не его.
        if (_player.QueuePlaylistId is { } own && own != id) return;
        if (rows.Count < _player.QueueTracks.Count || !_player.AttachQueue(rows.Select(r => r.Track).ToList(), id)) return;
        FollowLink = new QueueFollowLink(source, _player.QueueEpoch, ListIds(rows));
    }

    private int _linkTried = -1;

    /// <summary>
    /// То же для играющего плейлиста, который не открыт (плеер перезапустили, открыто «Все треки»): связь заводится до правки.
    /// Один раз на очередь — перечитывать плейлист при каждой правке незачем.
    /// </summary>
    private async Task LinkClosedPlaylistAsync()
    {
        if (_player is not { QueuePlaylistId: { } id, QueueIsEditedByHand: false } player || FollowLink?.Epoch == player.QueueEpoch
            || _linkTried == player.QueueEpoch || IsSmartPlaylist(id)) return;
        _linkTried = player.QueueEpoch;
        var source = new TrackSource.Playlist(id);
        LinkIfSameList(source, await RowsForPanelAsync(source));
    }

    /// <summary>Плейлист, из которого играет очередь, сейчас не открыт, а правку в нём сделали (бросили трек на его имя).</summary>
    private async Task FollowClosedPlaylistAsync()
    {
        if (FollowLink is not { Source: TrackSource.Playlist(var id) } link || Equals(link.Source, _source)) return;
        if (_playlists.All(p => p.Id != id)) { FollowLink = null; return; }
        var rows = await RowsForPanelAsync(link.Source);
        FollowSourceOrder(link.Source, rows);
    }

    /// <summary>Список перечитан: если он связан с очередью и изменился — очередь идёт за ним.</summary>
    private void FollowSourceOrder(TrackSource source, IReadOnlyList<TrackRow> rows)
    {
        LinkIfSameList(source, rows);
        if (FollowLink is not { } link || _player == null || !Equals(link.Source, source)) return;
        var ids = ListIds(rows);
        if (ids.SequenceEqual(link.ListIds)) return;
        // Умный плейлист и папка меняются сами (прослушивание, проверка диска) — за их составом очередь не идёт.
        var composition = source is TrackSource.Playlist(var id) && !IsSmartPlaylist(id);
        switch (_player.FollowSourceOrder(link.Epoch, rows.Select(r => r.Track).ToList(), composition))
        {
            case QueueFollowResult.Followed:
                FollowLink = link with { ListIds = ids };
                AppLog.Info($"Очередь пошла за списком: {_player.QueueTracks.Count} треков");
                break;
            case QueueFollowResult.Unchanged:
                FollowLink = link with { ListIds = ids };
                break;
            case QueueFollowResult.NotLinked:
                AppLog.Info("Очередь меняли вручную — за списком не идёт");
                FollowLink = null;
                break;
            case QueueFollowResult.Different:
                AppLog.Info("Состав списка изменился — очередь оставлена как есть");
                FollowLink = null;
                break;
        }
    }
}

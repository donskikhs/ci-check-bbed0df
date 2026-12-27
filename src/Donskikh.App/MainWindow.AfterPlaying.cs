using Avalonia.Controls;
using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.App;

/// <summary>
/// «Поставить после играющего» (просьба тестера 27.12): трек из любого места встаёт в играющий плейлист сразу под играющим
/// треком и звучит следующим. «Играть следующим» меняет только очередь, и с плейлистом она после этого расходится.
/// </summary>
public partial class MainWindow
{
    /// <summary>Обычный плейлист, из которого сейчас играет очередь.</summary>
    internal Playlist? PlayingPlaylist =>
        _player is { CurrentTrack: not null, QueuePlaylistId: { } id } && _playlists.FirstOrDefault(p => p.Id == id) is { IsSmart: false } p ? p : null;

    /// <summary>Пункт меню; играет не плейлист — серый: видно, что такое есть. Плейлист — тот, что назван в пункте.</summary>
    internal void AddAfterPlayingItem(ItemsControl menu, bool enabled, Func<long, Task> action)
    {
        var target = PlayingPlaylist;
        AddItem(menu, target == null ? L.T("Поставить после играющего в плейлист") : L.F("Поставить после играющего в «{0}»", target.Name),
            () => _ = GuardAsync(() => action(target!.Id)), enabled && target != null);
    }

    /// <summary>
    /// Треки — в играющий плейлист под играющий, в данном порядке. Уже стоящие в нём (в той же подпапке) переезжают, а не
    /// двоятся. Играющий трек себя за собой не ставит. Ответ — что получилось, словами.
    /// </summary>
    /// <param name="into">Плейлист, который был назван в меню: пока файлы добавлялись, могли включить другой.</param>
    internal async Task<string?> PlaceAfterPlayingAsync(IReadOnlyList<long> trackIds, long? into = null)
    {
        if (_library == null || _player is not { } player) return null;
        into ??= PlayingPlaylist?.Id;
        if (into is not { } targetId) return null;
        var source = new TrackSource.Playlist(targetId);
        var rows = await RowsForPanelAsync(source);
        if (PlayingPlaylist is not { } target || target.Id != targetId || player.QueueIndex is not { } current || player.NextAnchorIndex is not { } anchor)
            return StatusText.Text = L.T("Включили другой список — треки не поставлены.");
        var epoch = player.QueueEpoch;
        var playing = player.QueueTracks[anchor];
        var ids = trackIds.Where(id => id != playing.Id && id != player.QueueTracks[current].Id).Distinct().ToList();
        if (ids.Count == 0) return StatusText.Text = L.T("Этот трек уже играет.");
        LinkIfSameList(source, rows);

        var (playingRow, after) = QueueFromList.PlaceOfPlaying(rows.Select(r => r.Track).ToList(), player.QueueTracks, anchor);
        var home = (after > 0 ? rows[after - 1].PlaylistId : rows.Count > 0 ? rows[0].PlaylistId : null) ?? targetId;
        // Из повторов переезжает ближайший ниже играющего, а если ниже нет — ближайший сверху.
        var wanted = ids.ToHashSet();
        var existing = new Dictionary<long, long>();
        foreach (var i in Enumerable.Range(after, rows.Count - after).Concat(Enumerable.Range(0, after).Reverse()))
            if (i != playingRow && rows[i] is { EntryId: { } entry } row && row.PlaylistId == home && wanted.Contains(row.Track.Id))
                existing.TryAdd(row.Track.Id, entry);
        var moving = existing.Values.ToHashSet();
        var before = rows.Skip(after).FirstOrDefault(r => r.PlaylistId == home && r.EntryId is { } e && !moving.Contains(e))?.EntryId;
        var fresh = ids.Where(id => !existing.ContainsKey(id)).ToList();
        await ChangePlaylistsAsync(r =>
        {
            var added = r.InsertIntoPlaylist(home, fresh, before);
            for (var i = 0; i < added.Count; i++) existing[fresh[i]] = added[i];
            if (moving.Count > 0) r.MoveEntriesTo(home, ids.Select(id => existing[id]).ToList(), before);
        });

        var now = await RowsForPanelAsync(source);
        if (player.QueueEpoch == epoch) // пока записывали, могли включить другой список — его очередь не трогать
        {
            FollowPanelOrder(source, now); // сначала очередь идёт за плейлистом: MakeNext первым отцепил бы её
            // Трек сменился: очередь, идущая за плейлистом, уже стоит верно.
            if (FollowLink == null || player.NextAnchorIndex is { } at && player.QueueTracks[at].Id == playing.Id)
            {
                var byId = now.Select(r => r.Track).DistinctBy(t => t.Id).ToDictionary(t => t.Id);
                player.MakeNext(ids.Where(byId.ContainsKey).Select(id => byId[id]).Where(t => !t.IsMissing).ToList());
            }
        }
        AppLog.Info($"После играющего в плейлист: треков {ids.Count}, из них переставлено {moving.Count}");
        return StatusText.Text = L.F("В «{0}» после играющего: {1}.", target.Name, Plural(ids.Count, "трек", "трека", "треков"));
    }

    /// <summary>«Сортировка» очереди — в среднем плеере и в списке «Далее в очереди».</summary>
    internal MenuItem QueueSortMenu(IReadOnlyList<int> selected)
    {
        var menu = new MenuItem { Header = L.T("Сортировка"), IsEnabled = _player?.CanSortQueue(selected) == true };
        AddItem(menu, L.T("По BPM"), () => _ = _player?.SortQueueAsync(QueueSortKey.Bpm, selected));
        AddItem(menu, L.T("По тональности"), () => _ = _player?.SortQueueAsync(QueueSortKey.Key, selected));
        AddItem(menu, L.T("По названию"), () => _ = _player?.SortQueueAsync(QueueSortKey.Title, selected));
        AddItem(menu, L.T("По исполнителю"), () => _ = _player?.SortQueueAsync(QueueSortKey.Artist, selected));
        return menu;
    }
}

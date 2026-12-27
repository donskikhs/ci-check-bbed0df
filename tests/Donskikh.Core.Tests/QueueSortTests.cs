using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.Core.Tests;

public class QueueSortTests
{
    private static Track T(long id, double? bpm = null, string? key = null) =>
        new() { Id = id, FilePath = $"/m/{id}.mp3", Title = $"T{id}", Format = "MP3", Bpm = bpm, CamelotKey = key };

    private static long[] Sort(List<Track> tracks, int current, int[] selected, QueueSortKey key)
    {
        var q = new PlaybackQueue();
        q.Replace(tracks, current);
        if (QueueSort.Order(q.Tracks, q.CurrentIndex, selected, key) is { } order) q.ReorderUpcoming(order);
        Assert.Equal(tracks[current].Id, q.CurrentTrack!.Id);
        return q.Tracks.Select(t => t.Id).ToArray();
    }

    private static readonly List<Track> Five = [T(1, 140), T(2, 128), T(3, 130), T(4), T(5, 90), T(6, 120)];

    [Fact]
    public void SortsOnlyWhatIsAfterThePlayingTrack() =>
        Assert.Equal([1, 2, 5, 6, 3, 4], Sort(Five, 1, [], QueueSortKey.Bpm)); // без темпа — в конце

    [Fact]
    public void SelectedRowsAreSortedOnTheirOwnPlaces()
    {
        Assert.Equal([1, 2, 5, 4, 3, 6], Sort(Five, 1, [2, 4], QueueSortKey.Bpm));
        Assert.Equal([1, 2, 5, 6, 3, 4], Sort(Five, 1, [0, 1, 2, 3, 4, 5], QueueSortKey.Bpm)); // выделено всё, вместе со сыгранным
        Assert.Equal([1, 2, 5, 6, 3, 4], Sort(Five, 1, [3], QueueSortKey.Bpm)); // одна строка — все следующие
    }

    [Fact]
    public void KeysFollowTheCamelotWheel()
    {
        List<Track> t = [T(1), T(2, key: "10A"), T(3, key: "2B"), T(4), T(5, key: "2A"), T(6, key: "1B")];
        Assert.Equal([1, 6, 5, 3, 2, 4], Sort(t, 0, [], QueueSortKey.Key));
    }

    [Fact]
    public void SortedQueueIsLeftAlone()
    {
        Assert.Null(QueueSort.Order(Five, 5, [], QueueSortKey.Bpm));
        Assert.Null(QueueSort.Order([T(1, 100), T(2, 110), T(3, 110)], 0, [], QueueSortKey.Bpm));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlaylistIsRememberedAfterRestart(bool byHand)
    {
        var t = Five;
        var q = new PlaybackQueue();
        q.Replace(t, 0, 12);
        if (byHand) q.PlayNext([T(7)]);
        var text = q.Snapshot(1).Serialize();
        Assert.True(text.Split(';').Length is 3 or 4); // прежние версии читают три или четыре поля
        var again = new PlaybackQueue();
        again.Restore(PlaybackSnapshot.Parse(text)!, t.Append(T(7)).ToDictionary(x => x.Id));
        Assert.Equal(12, again.PlaylistId);
        Assert.Equal(byHand, again.IsEditedByHand);
        again.Replace(t, 0);
        Assert.Null(again.PlaylistId);
        Assert.True(PlaybackSnapshot.Parse("1,2;0;3;h") is { EditedByHand: true, PlaylistId: null });
    }

    [Fact]
    public void QueueOfAnOlderVersionGetsItsPlaylist()
    {
        var q = new PlaybackQueue();
        q.Restore(PlaybackSnapshot.Parse("1,2,3;1;0")!, Five.ToDictionary(x => x.Id));
        Assert.Null(q.PlaylistId);
        Assert.True(q.Attach([1, 2, 3], 7));
        Assert.Equal(7, q.PlaylistId);
        Assert.True(q.Attach([1, 2, 3], 8));
        Assert.Equal(7, q.PlaylistId);
    }

    [Fact]
    public void EmptiedQueueForgetsThePlaylist()
    {
        var q = new PlaybackQueue();
        q.Restore(PlaybackSnapshot.Parse("100;0;0;p7")!, Five.ToDictionary(x => x.Id));
        Assert.Null(q.PlaylistId);
    }

    [Fact]
    public void QueueIsRecognisedByItsList()
    {
        var gone = T(9) with { IsMissing = true };
        List<Track> list = [T(1), T(2), gone, T(3), T(1)];
        Assert.True(QueueFromList.IsFrom(list, [T(1), T(2), T(3)]));
        Assert.True(QueueFromList.IsFrom(list, [T(2), T(3), T(1)]));       // остался нижний из повторов
        Assert.True(QueueFromList.IsFrom(list, [T(1), T(2), gone, T(3)]));  // пропавший из таблицы попал в очередь
        Assert.False(QueueFromList.IsFrom(list, [T(1), T(3)]));
        Assert.False(QueueFromList.IsFrom(list, [T(1), T(3), T(2)]));
        Assert.False(QueueFromList.IsFrom(list, [T(1), T(2), T(3), T(4)]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NextGoesAfterTheIncomingTrack(bool shuffle)
    {
        var q = new PlaybackQueue { IsShuffleEnabled = shuffle };
        q.Replace(Five, 1);
        var incoming = q.PeekNextIndex()!.Value;
        var incomingId = q.Tracks[incoming].Id;
        var last = q.UpNextInPlayOrder().Last();
        Assert.True(q.MakeNext([last, T(7)], incoming));
        Assert.Equal(2, q.CurrentTrack!.Id);
        Assert.Equal([incomingId, last.Id, 7], q.UpNextInPlayOrder(3).Select(t => t.Id));
        q.PlayNext([T(8)], after: q.Tracks.ToList().FindIndex(t => t.Id == incomingId));
        Assert.Equal([incomingId, 8, last.Id, 7], q.UpNextInPlayOrder(4).Select(t => t.Id));
    }
}

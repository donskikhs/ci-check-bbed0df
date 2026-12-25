using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.Core.Tests;

/// <summary>Очередь — поведение как у <c>PlaybackQueue.swift</c>.</summary>
public class PlaybackQueueTests
{
    private static List<Track> Tracks(int n) =>
        Enumerable.Range(1, n).Select(i => new Track { Id = i, FilePath = $"/m/{i}.mp3", Title = $"T{i}", Format = "MP3" }).ToList();

    private static List<long> PlayAll(PlaybackQueue q, int max = 100)
    {
        var order = new List<long> { q.CurrentTrack!.Id };
        for (var i = 0; i < max && q.NextIndex(automatic: true) is { } next; i++)
        {
            q.MoveTo(next);
            order.Add(q.CurrentTrack!.Id);
        }
        return order;
    }

    [Fact]
    public void PlaysInOrderAndStopsAtEndWithoutRepeat()
    {
        var q = new PlaybackQueue();
        q.Replace(Tracks(4), 1);
        Assert.Equal([2L, 3L, 4L], PlayAll(q));
        Assert.Null(q.NextIndex(automatic: true));
    }

    [Fact]
    public void RepeatAllWrapsAndRepeatOneHoldsOnlyAutomatically()
    {
        var q = new PlaybackQueue();
        q.Replace(Tracks(3), 2);
        q.Repeat = RepeatMode.All;
        Assert.Equal(0, q.NextIndex(automatic: true));
        Assert.Equal(1, q.PreviousIndex());
        q.Repeat = RepeatMode.One;
        Assert.Equal(2, q.NextIndex(automatic: true));
        Assert.Equal(0, q.NextIndex(automatic: false)); // кнопка «Вперёд» не держит на месте
        Assert.Equal(RepeatMode.Off, RepeatMode.One.Next());
    }

    [Fact]
    public void ShufflePlaysEveryTrackOnceStartingFromCurrent()
    {
        var q = new PlaybackQueue(new Random(1));
        q.Replace(Tracks(30), 7);
        q.IsShuffleEnabled = true;
        var order = PlayAll(q);
        Assert.Equal(8, order[0]);
        Assert.Equal(30, order.Count);
        Assert.Equal(Enumerable.Range(1, 30).Select(i => (long)i).Order(), order.Order());
        Assert.NotEqual(Enumerable.Range(8, 23).Select(i => (long)i), order.Take(23)); // действительно перемешано
    }

    [Fact]
    public void ShuffleWithRepeatStartsNewRoundNotWithLastTrack()
    {
        for (var seed = 0; seed < 50; seed++)
        {
            var q = new PlaybackQueue(new Random(seed));
            q.Replace(Tracks(5), 0);
            q.IsShuffleEnabled = true;
            q.Repeat = RepeatMode.All;
            var round = PlayAll(q, max: 4);
            var last = round[^1];
            q.MoveTo(q.NextIndex(automatic: true)!.Value);
            Assert.NotEqual(last, q.CurrentTrack!.Id);
        }
    }

    [Fact]
    public void ShuffleWithRepeatPlaysEveryTrackInEveryRound()
    {
        // Mac 1.1.8 (аудит № 15): в новом круге часть треков пропадала.
        for (var seed = 0; seed < 50; seed++)
        {
            var q = new PlaybackQueue(new Random(seed));
            q.Replace(Tracks(7), 0);
            q.IsShuffleEnabled = true;
            q.Repeat = RepeatMode.All;
            var played = new List<long> { q.CurrentTrack!.Id };
            for (var i = 0; i < 7 * 4 - 1; i++)
            {
                q.MoveTo(q.NextIndex(automatic: true)!.Value);
                played.Add(q.CurrentTrack!.Id);
            }
            for (var round = 0; round < 4; round++)
                Assert.Equal(Enumerable.Range(1, 7).Select(n => (long)n), played.Skip(round * 7).Take(7).Order());
        }
    }

    [Fact]
    public void PeekDoesNotMoveQueue()
    {
        var q = new PlaybackQueue(new Random(3));
        q.Replace(Tracks(10), 0);
        q.IsShuffleEnabled = true;
        var peek = q.PeekNextIndex();
        Assert.Equal(0, q.CurrentIndex);
        Assert.Equal(peek, q.NextIndex(automatic: true));
    }

    [Fact]
    public void ManualPickInShuffleKeepsRestOfRound()
    {
        var q = new PlaybackQueue(new Random(5));
        q.Replace(Tracks(10), 0);
        q.IsShuffleEnabled = true;
        var planned = q.UpNextInPlayOrder().Select(t => t.Id).ToList();
        var far = planned[^1];
        q.MoveTo((int)far - 1);
        var rest = PlayAll(q).Skip(1).ToList();
        // Всё, что было запланировано до выбранного, ещё прозвучит.
        Assert.Equal(planned.Take(planned.Count - 1).Order(), rest.Order());
    }

    [Fact]
    public void PlayNextGoesRightAfterCurrentEvenWhenShuffled()
    {
        foreach (var shuffle in new[] { false, true })
        {
            var q = new PlaybackQueue(new Random(9));
            q.Replace(Tracks(10), 3);
            q.IsShuffleEnabled = shuffle;
            var extra = new List<Track> { new() { Id = 100, FilePath = "/m/x.mp3", Title = "X", Format = "MP3" },
                                          new() { Id = 101, FilePath = "/m/y.mp3", Title = "Y", Format = "MP3" } };
            q.PlayNext(extra);
            Assert.Equal(4, q.CurrentTrack!.Id);
            q.MoveTo(q.NextIndex(false)!.Value);
            Assert.Equal(100, q.CurrentTrack!.Id);
            q.MoveTo(q.NextIndex(false)!.Value);
            Assert.Equal(101, q.CurrentTrack!.Id);
            Assert.Equal(12, q.Tracks.Count);
        }
    }

    [Fact]
    public void RemoveAndMoveKeepCurrentTrack()
    {
        var q = new PlaybackQueue();
        q.Replace(Tracks(6), 3); // играет 4
        Assert.False(q.RemoveAt([3])); // играющий не убирается
        Assert.True(q.RemoveAt([0, 1, 5]));
        Assert.Equal([3L, 4L, 5L], q.Tracks.Select(t => t.Id));
        Assert.Equal(4, q.CurrentTrack!.Id);
        q.Move([0], 3); // 3 — в конец
        Assert.Equal([4L, 5L, 3L], q.Tracks.Select(t => t.Id));
        Assert.Equal(4, q.CurrentTrack!.Id);
        q.RemoveTracks(new HashSet<long> { 5 });
        Assert.Equal([4L, 3L], q.Tracks.Select(t => t.Id));
    }

    [Fact]
    public void SnapshotRoundTripSkipsDeletedTracksAndKeepsPosition()
    {
        var tracks = Tracks(5);
        var q = new PlaybackQueue();
        q.Replace(tracks, 3);
        var text = q.Snapshot(81.25).Serialize();
        var parsed = PlaybackSnapshot.Parse(text)!;
        Assert.Equal(81.25, parsed.Position);
        var byId = tracks.Where(t => t.Id != 2).ToDictionary(t => t.Id);
        var restored = new PlaybackQueue();
        restored.Restore(parsed, byId);
        Assert.Equal(4, restored.Tracks.Count);
        Assert.Equal(4, restored.CurrentTrack!.Id);
        Assert.Null(PlaybackSnapshot.Parse("мусор"));
    }

    [Fact]
    public void DroppedUnderPlayingTrackPlaysNext()
    {
        var t = Tracks(6);
        var q = new PlaybackQueue();
        q.Replace(t, 1); // играет T2
        // T5 уже дальше в очереди — переставляется, не дублируется.
        Assert.True(q.MakeNext([t[4]]));
        Assert.Equal([1L, 2, 5, 3, 4, 6], q.Tracks.Select(x => x.Id));
        Assert.Equal(2, q.CurrentTrack!.Id);
        // Уже следующий — ничего не меняется.
        Assert.False(q.MakeNext([t[4]]));
        // Сыгранный (T1, выше играющего) — переставляется за играющий, копии нет (как Mac §98).
        Assert.True(q.MakeNext([t[0], t[5]]));
        Assert.Equal([2L, 1, 6, 5, 3, 4], q.Tracks.Select(x => x.Id));
        Assert.Equal(2, q.CurrentTrack!.Id);
        Assert.Equal(1, q.Tracks[q.NextIndex(automatic: false)!.Value].Id);
        // Трека в очереди нет — добавляется сразу за играющим.
        var extra = Tracks(7)[6];
        Assert.True(q.MakeNext([extra]));
        Assert.Equal([2L, 7, 1, 6, 5, 3, 4], q.Tracks.Select(x => x.Id));
        // При перемешивании — следующим по порядку круга.
        var s = new PlaybackQueue();
        s.Replace(Tracks(8), 0);
        s.IsShuffleEnabled = true;
        var target = s.Tracks.First(x => x.Id == 7);
        s.MakeNext([target]);
        Assert.Equal(7, s.Tracks[s.NextIndex(automatic: false)!.Value].Id);
        Assert.Equal(8, s.Tracks.Count);
    }

    // ── Очередь идёт за перестановкой списка (Mac 1.1.13) ──────────────────────

    [Fact]
    public void ReorderFollowsSourceAndKeepsPlayingTrack()
    {
        var q = new PlaybackQueue();
        q.Replace(Tracks(5), 1);                                  // играет 2
        var positions = PlaybackQueue.FollowPositions([1, 2, 3, 4, 5], [5, 1, 2, 3, 4])!;
        Assert.True(q.Reorder(positions));
        Assert.Equal([5L, 1, 2, 3, 4], q.Tracks.Select(t => t.Id));
        Assert.Equal(2, q.CurrentTrack!.Id);
        Assert.Equal(3, q.Tracks[q.NextIndex(automatic: true)!.Value].Id);   // следующим — то, что теперь за ним
        Assert.False(q.IsDetachedFromSource);                   // следование не рвёт связь
        Assert.False(q.Reorder(Enumerable.Range(0, 5).ToList())); // тот же порядок — ничего
    }

    [Fact]
    public void FollowPositionsRefusesOtherCompositionAndRepeats()
    {
        Assert.Null(PlaybackQueue.FollowPositions([1, 2, 3], [1, 2]));
        Assert.Null(PlaybackQueue.FollowPositions([1, 2, 3], [1, 2, 4]));
        Assert.Null(PlaybackQueue.FollowPositions([1, 1, 2], [1, 2, 1]));
        Assert.Equal([2, 0, 1], Assert.IsType<int[]>(PlaybackQueue.FollowPositions([1, 2, 3], [3, 1, 2])));
    }

    [Fact]
    public void ManualEditsDetachAndReplaceStartsNewEpoch()
    {
        var q = new PlaybackQueue();
        q.Replace(Tracks(4), 0);
        var epoch = q.Epoch;
        Assert.False(q.IsDetachedFromSource);
        q.MoveTo(2);                                              // просто выбор трека — не правка
        Assert.False(q.IsDetachedFromSource);
        q.PlayNext([Tracks(6)[5]]);
        Assert.True(q.IsDetachedFromSource);
        q.Replace(Tracks(4), 0);
        Assert.Equal(epoch + 1, q.Epoch);
        Assert.False(q.IsDetachedFromSource);
        q.Move([3], 1);
        Assert.True(q.IsDetachedFromSource);
        q.Replace(Tracks(4), 0);
        q.RemoveAt([2]);
        Assert.True(q.IsDetachedFromSource);
        q.Replace(Tracks(4), 0);
        q.ReorderUpcoming([2, 1, 0]);
        Assert.True(q.IsDetachedFromSource);
    }

    [Fact]
    public void ReorderWithShuffleKeepsPlayedTracksPlayed()
    {
        var q = new PlaybackQueue(new Random(7)) { IsShuffleEnabled = true };
        q.Replace(Tracks(6), 0);
        var played = new HashSet<long> { q.CurrentTrack!.Id };
        for (var i = 0; i < 2; i++) { q.MoveTo(q.NextIndex(automatic: true)!.Value); played.Add(q.CurrentTrack!.Id); }
        var ids = q.Tracks.Select(t => t.Id).ToList();
        var reversed = Enumerable.Reverse(ids).ToList();
        Assert.True(q.Reorder(PlaybackQueue.FollowPositions(ids, reversed)!));
        var rest = new List<long>();
        while (q.NextIndex(automatic: true) is { } n) { q.MoveTo(n); rest.Add(q.CurrentTrack!.Id); }
        Assert.Equal(3, rest.Count);                              // круг не начался заново
        Assert.DoesNotContain(rest, played.Contains);
    }
}

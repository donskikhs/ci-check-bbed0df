using System.Text.Json;
using Donskikh.Core.Database;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.Core.Tests;

/// <summary>
/// Перенос тестов Mac 1.1.5 (Automix115Tests, AutomixWindow115Tests, MixOrderLimits115Tests): автосведение по фразам и
/// строению треков, «дроп», передача баса, тональность, окна звучания, «Выстроить очередь для сведения».
/// </summary>
public sealed class Automix115Tests
{
    private static MixStructure Structure(double bpm, double downbeat, byte[] levels, byte[]? bass = null, int phrase = 0,
        double intro = 0, double fade = 0, double? drop = null, double energy = 6) =>
        new(bpm, downbeat, 0.9, phrase, intro, fade, drop, energy, levels, bass ?? levels.Select(l => (byte)(l >= 7 ? 9 : 2)).ToArray());

    private static Track T(long id, double bpm, double offset = 0.2, double duration = 240, double cueIn = 0, double? cueOut = null,
        string? key = null, MixStructure? structure = null, double grid = 0.9, double? playStart = null, double? playEnd = null) => new()
    {
        Id = id, FilePath = $"/m/{id}.mp3", Title = $"T{id}", Format = "MP3", Duration = duration,
        AnalyzedAt = 1, AnalyzedBpm = bpm, AnalyzedKey = key, BeatOffset = offset, CueIn = cueIn, CueOut = cueOut ?? duration,
        Loudness = -10, GridConfidence = grid, MixStructure = structure, PlayStart = playStart, PlayEnd = playEnd,
    };

    private static byte[] Rep(byte value, int count) => Enumerable.Repeat(value, count).ToArray();

    /// <summary>Уходящий трек 128 BPM: 56 громких тактов, затем 8 тактов тихой концовки.</summary>
    private static Track Outgoing(string? key = "8A")
    {
        const double bpm = 128, bar = 240 / bpm;
        var s = Structure(bpm, 0.2, [.. Rep(8, 56), .. Rep(5, 8)], fade: 0.2 + 64 * bar);
        return T(1, bpm, duration: 0.2 + 64 * bar + 1, cueOut: 0.2 + 64 * bar, key: key, structure: s);
    }

    /// <summary>Новый трек 126 BPM: 8 тихих тактов вступления, затем громкая часть; «дроп» на такте 16 по желанию.</summary>
    private static Track Incoming(string? key = "8A", bool drop = false, double? playStart = null, double? playEnd = null)
    {
        const double bpm = 126, bar = 240 / bpm;
        var s = Structure(bpm, 0.5, [.. Rep(4, 8), .. Rep(8, 56)], [.. Rep(1, 16), .. Rep(9, 48)], intro: 0.5 + 8 * bar,
            fade: 0.5 + 64 * bar, drop: drop ? 0.5 + 16 * bar : null);
        return T(2, bpm, offset: 0.5, duration: 0.5 + 64 * bar + 1, key: key, structure: s, playStart: playStart, playEnd: playEnd);
    }

    private static AutomixSettings S(AutomixMode mode = AutomixMode.Beatmatch, int bars = 0) => new() { IsEnabled = true, Mode = mode, Bars = bars };

    // ── Хранение ──────────────────────────────────────────────────────────────

    [Fact]
    public void StructureRoundTripAndVersion()
    {
        var s = Structure(128, 1.234, [0, 5, 9, 8], phrase: 3, intro: 10, fade: 200, drop: 31.5, energy: 7.3);
        var decoded = MixStructure.Parse(s.Encoded);
        Assert.Equal([0, 5, 9, 8], decoded!.Bars);
        Assert.Equal(3, decoded.PhraseBar);
        Assert.Equal(31.5, decoded.DropAt!.Value, 3);
        Assert.Equal(7.3, decoded.Energy, 2);
        Assert.Null(MixStructure.Parse("0|" + s.Encoded[2..]));
        Assert.Null(MixStructure.Parse("1|abc"));
        Assert.Null(MixStructure.Parse(null));
        // Та же строка, что на Mac (формат «1|128.0000|1.2340|0.90|3|10.000|200.000|31.5000|7.30|0598|2299»).
        Assert.Equal("1|128.0000|1.2340|0.90|3|10.000|200.000|31.5000|7.30|0598|2299", s.Encoded);
    }

    [Fact]
    public void StructureIsStoredWithAnalysisAndSeparately()
    {
        var dir = Directory.CreateTempSubdirectory("donskikh-115-").FullName;
        try
        {
            using var db = new LibraryDatabase(Path.Combine(dir, "library.sqlite"));
            var repo = new LibraryRepository(db);
            repo.UpsertTrack(new Track { FilePath = Path.Combine(dir, "a.mp3"), Title = "S", Format = "MP3", Duration = 200, DateAdded = 1 });
            var id = repo.AllTracks().Single().Id;
            repo.SaveAnalysis(id, new AnalysisValues(128, "Am", 0.2, 0, 200, -9, 0.9, 128, Structure(128, 0.2, [8, 8, 8], drop: 12)));
            Assert.Equal([8, 8, 8], repo.TrackById(id)!.Analysis!.Structure!.Bars);
            repo.SaveMixStructure(id, Structure(128, 0.2, [1, 2]));
            Assert.Equal([1, 2], repo.TrackById(id)!.Analysis!.Structure!.Bars);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    // ── Планировщик ───────────────────────────────────────────────────────────

    [Fact]
    public void StructuredJoinLandsIncomingMainPartOnOutroStart()
    {
        var plan = TransitionPlanner.Plan(Outgoing(), Incoming(), S());
        Assert.Equal("structure", plan.Anchor);
        double bar = 240 / 128.0, barIn = 240 / 126.0;
        var outroStart = 0.2 + 56 * bar;
        Assert.Equal(outroStart - 8 * bar, plan.OutStart, 6);
        Assert.Equal(0.5, plan.InStart, 6);
        Assert.Equal(8 * barIn, plan.Cross * plan.Duration * plan.IncomingRate, 3);
        Assert.True(plan.BothUp);
        Assert.Equal(plan.Cross, plan.BassInAt!.Value, 9);
        Assert.False(plan.LowPassIncoming);
        var bars = plan.Duration / (4 * 60 / 128.0);
        Assert.Equal(Math.Round(bars), bars, 6);
    }

    [Fact]
    public void DropJoinHoldsIncomingBassUntilDrop()
    {
        var plan = TransitionPlanner.Plan(Outgoing(), Incoming(drop: true), S());
        Assert.Equal("drop", plan.Anchor);
        Assert.Equal(0.5 + 8 * (240 / 126.0), plan.InStart, 6);
        Assert.True(plan.LowPassIncoming);
        Assert.True(plan.BassOutAt < plan.Cross, "бас уходящего убирается до дропа");
        var before = PlanCurves.Levels(plan, plan.Cross - 0.02);
        var after = PlanCurves.Levels(plan, plan.Cross + 0.02);
        Assert.True(before.Incoming.BassCut < -20);
        Assert.Equal(0, after.Incoming.BassCut, 0.5);
        Assert.True(before.Outgoing.BassCut < -20);
    }

    [Fact]
    public void KeyClashShortensAndMufflesIncoming()
    {
        var plan = TransitionPlanner.Plan(Outgoing("8A"), Incoming("2B"), S());
        Assert.True(plan.LowPassIncoming);
        Assert.True(plan.Duration <= 4 * (4 * 60 / 128.0) + 1e-6, "не больше 2+2 тактов");
        Assert.True(PlanCurves.Levels(plan, 0.05).Incoming.LowPass < 5000);
        var plain = TransitionPlanner.Plan(Outgoing("8A"), Incoming("2B"), S() with { HarmonicMixing = false });
        Assert.False(plain.LowPassIncoming);
        Assert.True(plain.Duration > plan.Duration);
    }

    [Fact]
    public void KeyDistanceOnCamelotWheel()
    {
        Assert.Equal(0, PlanCurves.KeyDistance("8A", "8A"));
        Assert.Equal(1, PlanCurves.KeyDistance("8A", "9A"));
        Assert.Equal(1, PlanCurves.KeyDistance("8A", "8B"));
        Assert.Equal(1, PlanCurves.KeyDistance("12A", "1A"));
        Assert.Equal(1, PlanCurves.KeyDistance("Am", "C"));
        Assert.True(PlanCurves.KeyDistance("8A", "2B") >= 3);
        Assert.Null(PlanCurves.KeyDistance(null, "8A"));
    }

    [Fact]
    public void PitchIsAlwaysKept()
    {
        var plan = TransitionPlanner.Plan(T(1, 128), T(2, 120), S(bars: 16));
        Assert.Equal(AutomixMode.Beatmatch, plan.Mode);
        Assert.True(plan.KeepsPitch);
    }

    [Fact]
    public void ShakyGridLimitsTransitionToEightBars()
    {
        var steady = TransitionPlanner.Plan(T(1, 128, duration: 400), T(2, 128), S(bars: 32));
        var shaky = TransitionPlanner.Plan(T(1, 128, duration: 400, grid: 0.6), T(2, 128), S(bars: 32));
        var bar = 240 / 128.0;
        Assert.Equal(32 * bar, steady.Duration, 6);
        Assert.Equal(8 * bar, shaky.Duration, 6);
        Assert.Equal(AutomixMode.Beatmatch, shaky.Mode);
    }

    [Fact]
    public void PhraseAlignedStartWithoutIncomingStructure()
    {
        const double bpm = 128, bar = 240 / bpm;
        var s = Structure(bpm, 0.2 + bar, Rep(8, 100), phrase: 3, fade: 0.2 + 101 * bar);
        var duration = 0.2 + 101 * bar + 2 * (60 / bpm);
        var plan = TransitionPlanner.Plan(T(1, bpm, duration: duration, cueOut: duration, structure: s), T(2, 128), S(bars: 16));
        Assert.Equal("phrase", plan.Anchor);
        var phraseIndex = (plan.OutStart - s.BarTime(3)) / (8 * bar);
        Assert.Equal(Math.Round(phraseIndex), phraseIndex, 6);
        Assert.True(plan.OutStart + plan.Duration <= duration + 1e-6);
        Assert.True(plan.OutStart + plan.Duration > duration - bar - 1e-6, "переход длится почти до конца звучания");
    }

    [Fact]
    public void StructureOnDifferentGridIsIgnored()
    {
        var o = Outgoing();
        var out120 = o with { MixStructure = o.MixStructure! with { GridBpm = 120 } };
        var plan = TransitionPlanner.Plan(out120, Incoming(), S());
        Assert.NotEqual("structure", plan.Anchor);
        Assert.NotEqual("phrase", plan.Anchor);
    }

    [Fact]
    public void BeatmatchSwapsBassOnBarInMiddle()
    {
        var plan = TransitionPlanner.Plan(T(1, 128), T(2, 128), S(bars: 16));
        Assert.Equal(0.5, plan.BassInAt!.Value, 9);
        var early = PlanCurves.Levels(plan, 0.3);
        var late = PlanCurves.Levels(plan, 0.7);
        Assert.True(early.Incoming.BassCut < -20);
        Assert.Equal(0, early.Outgoing.BassCut, 2);
        Assert.Equal(0, late.Incoming.BassCut, 2);
        Assert.True(late.Outgoing.BassCut < -20);
        Assert.Null(TransitionPlanner.Plan(T(1, 128), T(2, 128), S(bars: 16) with { SwapBass = false }).BassInAt);
    }

    [Fact]
    public void BothUpCurveNeverLouderThanOneTrack()
    {
        var plan = TransitionPlanner.Plan(Outgoing(), Incoming(), S());
        for (var step = 0; step <= 100; step++)
        {
            var l = PlanCurves.Levels(plan, step / 100.0);
            Assert.True(l.Incoming.Volume <= 1.0001f && l.Outgoing.Volume <= 1.0001f);
            Assert.False(float.IsNaN(l.Incoming.Volume) || float.IsNaN(l.Outgoing.Volume));
        }
        Assert.Equal(1, PlanCurves.Levels(plan, 1).Incoming.Volume, 3);
        Assert.Equal(0, PlanCurves.Levels(plan, 1).Outgoing.Volume, 3);
    }

    [Fact]
    public void ManualMixStartsOnDownbeatWhenStructureKnown()
    {
        var o = Outgoing();
        var planned = TransitionPlanner.Plan(o, Incoming(), S());
        var now = TransitionPlanner.StartingNow(planned, o, 30, o.Duration);
        var index = (now.OutStart - 0.2) / (240 / 128.0);
        Assert.Equal(Math.Round(index), index, 6);
    }

    [Fact]
    public void OldSettingsKeepValuesAndGetNewDefaults()
    {
        var old = AutomixSettings.FromJson("""{"isEnabled":true,"mode":"bassSwap","bars":16,"crossfadeSeconds":6,"maxTempoChange":0.06,"glideTempoBack":false,"skipSilence":true,"matchLoudness":false}""");
        Assert.True(old.IsEnabled);
        Assert.Equal(AutomixMode.BassSwap, old.Mode);
        Assert.Equal(16, old.Bars);
        Assert.Equal(0.06, old.MaxTempoChange);
        Assert.False(old.GlideTempoBack);
        Assert.True(old.SwapBass);
        Assert.True(old.HarmonicMixing);
        Assert.Equal(0, new AutomixSettings().Bars); // новые — «Авто»
        Assert.Equal(old, AutomixSettings.FromJson(old.ToJson()));
        Assert.Contains("\"swapBass\":true", old.ToJson());
    }

    // ── Окна звучания (AutomixWindow115Tests) ─────────────────────────────────

    private static void AssertInsideWindow(TransitionPlan plan, Track incoming, AutomixSettings? settings = null)
    {
        var (lo, hi) = TransitionPlanner.IncomingWindow(incoming, settings ?? S());
        foreach (var v in new[] { plan.OutStart, plan.InStart, plan.Duration, plan.IncomingRate, plan.BeatPeriod, plan.Cross })
            Assert.True(double.IsFinite(v), plan.ToString());
        Assert.True(plan.InStart >= lo - 0.05, plan.ToString());
        Assert.True(plan.InStart < hi, plan.ToString());
        Assert.True(plan.InStart + plan.Duration * plan.IncomingRate <= hi + 1e-6, plan.ToString());
        Assert.True(plan.Duration > 0);
    }

    [Fact]
    public void DropJoinRespectsIncomingEndAndSound()
    {
        Assert.Equal("drop", TransitionPlanner.Plan(Outgoing(), Incoming(drop: true), S()).Anchor);
        var cut = Incoming(drop: true, playEnd: 8);
        var plan = TransitionPlanner.Plan(Outgoing(), cut, S());
        Assert.NotEqual("drop", plan.Anchor);
        AssertInsideWindow(plan, cut);
        var shortSound = Incoming(drop: true) with { CueOut = 10 };
        AssertInsideWindow(TransitionPlanner.Plan(Outgoing(), shortSound, S()), shortSound);
    }

    [Fact]
    public void PhraseJoinShortensToIncomingWindowAndRespectsPlayStart()
    {
        var plain = T(2, 128, offset: 0.1, duration: 300, playEnd: 6);
        var plan = TransitionPlanner.Plan(T(1, 128, duration: 300), plain, S(bars: 32));
        AssertInsideWindow(plan, plain, S(bars: 32));
        Assert.Equal(AutomixMode.Beatmatch, plan.Mode);
        var late = Incoming(drop: true, playStart: 40);
        var plan2 = TransitionPlanner.Plan(Outgoing(), late, S());
        AssertInsideWindow(plan2, late);
        Assert.True(plan2.InStart >= 40 - 0.05);
    }

    [Fact]
    public void NoRoomGivesSafeCutAtEndAndCrossfadeFits()
    {
        var tiny = T(2, 126, offset: 0.1, duration: 120, playStart: 5, playEnd: 5.2);
        var o = Outgoing();
        var plan = TransitionPlanner.Plan(o, tiny, S());
        Assert.Equal(AutomixMode.Cut, plan.Mode);
        Assert.Equal("safe", plan.Anchor);
        Assert.Equal(5, plan.InStart, 6);
        Assert.True(plan.OutStart <= TransitionPlanner.OutgoingEnd(o, o.Duration, S()));
        var shortTrack = T(2, 126, offset: 0.1, duration: 120, playEnd: 4);
        var cross = TransitionPlanner.Plan(o, shortTrack, new AutomixSettings { IsEnabled = true, Mode = AutomixMode.Crossfade, CrossfadeSeconds = 12 });
        AssertInsideWindow(cross, shortTrack);
        Assert.True(cross.Duration <= 4 + 1e-6);
    }

    [Fact]
    public void DoubleAndHalfTempoBothWaysStayFiniteAndInside()
    {
        foreach (var (a, b) in new[] { (87.0, 174.0), (174.0, 87.0) })
        foreach (var end in new double?[] { null, 12.0, 3.0 })
        {
            var inc = T(2, b, offset: 0.3, duration: 200, playEnd: end);
            var plan = TransitionPlanner.Plan(T(1, a, offset: 0.1, duration: 200), inc, S());
            AssertInsideWindow(plan, inc);
            if (end == null)
            {
                Assert.Equal(1, plan.IncomingRate, 9);
                Assert.Equal(0.3, plan.InStart, 6);
            }
        }
    }

    [Fact]
    public void ManualMixNeverStartsAfterOutgoingEndAndWaitsInRealSeconds()
    {
        var o = T(1, 120, offset: 0.2, duration: 180, playEnd: 119);
        var inc = T(2, 120, offset: 0.2, duration: 180);
        var planned = TransitionPlanner.Plan(o, inc, S(bars: 16));
        foreach (var rate in new[] { 1.0, 1.2 })
        foreach (var position in new[] { 118.85, 118.97, 110.0 })
        {
            var plan = TransitionPlanner.StartingNow(planned, o, position, 180, rate, inc, S(bars: 16));
            Assert.True(plan.OutStart <= 119 + 1e-9, $"×{rate} с {position}");
            Assert.True(plan.OutStart >= position - 1e-9);
            Assert.True(plan.OutStart + plan.Duration * rate <= 119 + (plan.Mode == AutomixMode.Cut ? 0.07 * rate : 1e-6));
            Assert.True(plan.Duration > 0 && double.IsFinite(plan.Duration));
        }
        var early = TransitionPlanner.StartingNow(planned, o, 60, 180, 1, inc, S(bars: 16));
        var beats = (early.OutStart - 0.2) / 0.5;
        Assert.Equal(Math.Round(beats), beats, 6);
        var o2 = T(1, 120, offset: 0, duration: 300);
        var fast = TransitionPlanner.StartingNow(TransitionPlanner.Plan(o2, T(2, 120, offset: 0, duration: 300), S()), o2, 100, 300, 1.2,
            T(2, 120, offset: 0, duration: 300));
        Assert.True(fast.OutStart >= 100 + 0.3 * 1.2 - 1e-9);
    }

    // ── «Выстроить очередь» ───────────────────────────────────────────────────

    private static MixOrder.Item Item(double bpm, string? key = null, double? energy = null) => new(bpm, key, energy, true, false, false);

    [Fact]
    public void OrderGroupsCloseTemposAndKeepsFirst()
    {
        var items = new[] { Item(128), Item(90), Item(127), Item(92), Item(126), Item(91) };
        var order = MixOrder.Order(items, 0)!;
        Assert.Equal(0, order[0]);
        Assert.Equal(Enumerable.Range(0, 6), order.Order());
        var bpms = order.Select(i => items[i].Bpm!.Value).ToList();
        Assert.Equal(1, bpms.Zip(bpms.Skip(1)).Count(p => Math.Abs(p.First - p.Second) > 10));
    }

    [Fact]
    public void OrderPrefersCompatibleKeysAndKeepsDuplicates()
    {
        Assert.True(MixOrder.Score(Item(124, "8A", 5), Item(124, "9A", 6)) > MixOrder.Score(Item(124, "8A", 5), Item(124, "2B", 9.5)));
        var a = Item(124, "8A", 5);
        var b = Item(90, "3B", 3);
        var items = new[] { a, b, a, b, a, b, a };
        var order = MixOrder.Order(items, 0)!;
        Assert.Equal(Enumerable.Range(0, 7), order.Order());
        var bpms = order.Select(i => items[i].Bpm!.Value).ToList();
        Assert.Equal(1, bpms.Zip(bpms.Skip(1)).Count(p => p.First != p.Second));
    }

    private static List<MixOrder.Item> Many(int n)
    {
        var rnd = new Random(7);
        double[] tempos = [85, 100, 110, 122, 124, 126, 128, 140, 174];
        return Enumerable.Range(0, n).Select(_ => new MixOrder.Item(tempos[rnd.Next(tempos.Length)] + rnd.NextDouble() * 2,
            $"{rnd.Next(1, 13)}{(rnd.Next(2) == 0 ? "A" : "B")}", rnd.NextDouble() * 9 + 1, true, rnd.Next(3) == 0, true)).ToList();
    }

    [Fact]
    public void LargeQueuesAreFastAndGroupTempos()
    {
        foreach (var n in new[] { 4000, 25808 })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var order = MixOrder.Order(Many(n), 0)!;
            Assert.True(watch.Elapsed.TotalSeconds < 10, $"{n}: {watch.Elapsed.TotalSeconds:0.0} с");
            Assert.Equal(n, order.Distinct().Count());
            Assert.Equal(0, order[0]);
        }
        var items = Many(2000);
        int Jumps(IEnumerable<int> o)
        {
            var list = o.ToList();
            return list.Zip(list.Skip(1)).Count(p =>
                new[] { 1.0, 2.0, 0.5 }.Min(f => Math.Abs(items[p.Second].Bpm!.Value * f / items[p.First].Bpm!.Value - 1)) > 0.08);
        }
        Assert.True(Jumps(MixOrder.Order(items, 0)!) < Jumps(Enumerable.Range(0, 2000)) / 10);
        var calls = 0;
        Assert.Null(MixOrder.Order(Many(200), 0, isCancelled: () => ++calls > 3));
        Assert.Null(MixOrder.Order(Many(25808), 0, isCancelled: () => true));
    }

    [Fact]
    public void QueueReorderUpcomingKeepsCurrent()
    {
        var q = new PlaybackQueue();
        q.Replace(Enumerable.Range(1, 5).Select(i => new Track { Id = i, FilePath = $"/m/{i}.mp3", Title = $"T{i}", Format = "MP3" }), 1);
        q.ReorderUpcoming([2, 0, 1]);
        Assert.Equal([1L, 2, 5, 3, 4], q.Tracks.Select(t => t.Id));
        Assert.Equal(1, q.CurrentIndex);
        q.ReorderUpcoming([0, 0, 1]); // не перестановка — ничего не меняется
        Assert.Equal([1L, 2, 5, 3, 4], q.Tracks.Select(t => t.Id));
    }
}

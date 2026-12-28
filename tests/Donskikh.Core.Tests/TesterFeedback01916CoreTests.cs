using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>0.19.16: ровная длина перехода по Ctrl+→, фейд, «Выстроить для сведения» (чат 28.12.2026).</summary>
public class TesterFeedback01916CoreTests
{
    private const double Bpm = 128, Bar = 240 / Bpm;

    private static Track Track(long id, int quietBars, int bars, double offset = 0.2, string key = "8A", bool structure = true, int tail = 8)
    {
        byte[] levels = [.. Enumerable.Repeat((byte)4, quietBars), .. Enumerable.Repeat((byte)8, bars - quietBars - tail), .. Enumerable.Repeat((byte)5, tail)];
        var end = offset + bars * Bar;
        return new Track
        {
            Id = id, FilePath = $"/m/{id}.mp3", Title = $"T{id}", Format = "MP3", Duration = end + 1,
            AnalyzedAt = 1, AnalyzedBpm = Bpm, AnalyzedKey = key, BeatOffset = offset, CueIn = 0, CueOut = end, Loudness = -10, GridConfidence = 0.9,
            MixStructure = structure ? new MixStructure(Bpm, offset, 0.9, 0, offset + quietBars * Bar, end, null, 6, levels,
                levels.Select(l => (byte)(l >= 7 ? 9 : 2)).ToArray()) : null,
        };
    }

    private static AutomixSettings S(AutomixMode mode = AutomixMode.Beatmatch, int bars = 0) => new() { IsEnabled = true, Mode = mode, Bars = bars };

    private static TransitionPlan Press(Track o, Track i, double at, AutomixSettings s) =>
        TransitionPlanner.Manual(TransitionPlanner.Plan(o, i, s), o, at, o.Duration, 1, i, s);

    [Theory]
    [InlineData(AutomixMode.Beatmatch)]
    [InlineData(AutomixMode.BassSwap)]
    [InlineData(AutomixMode.Filter)]
    public void ManualTransitionHasTheSameLengthWhateverTheTracks(AutomixMode mode)
    {
        foreach (var (quiet, tail, structure) in new[] { (0, 8, true), (2, 4, true), (3, 16, true), (8, 8, true), (16, 0, true), (32, 8, true), (8, 8, false) })
        foreach (var at in new[] { 20.0, 47.3, 71.9 })
        {
            var (o, i) = (Track(1, 8, 64, tail: tail, structure: structure), Track(2, quiet, 72, offset: 0.5, structure: structure));
            var plan = Press(o, i, at, S(mode));
            Assert.Equal(mode, plan.Mode);
            Assert.Equal(TransitionPlanner.ManualBars * Bar, plan.Duration, 3);
            Assert.True(plan.InStart >= 0 && plan.Cross is >= 0 and <= 1, $"{quiet}/{tail}: с {plan.InStart}, смена {plan.Cross}");
            for (var p = 0.0; p <= 1.0001; p += 0.05)
            {
                var (out_, in_) = PlanCurves.Levels(plan, Math.Min(p, 1));
                Assert.InRange(out_.Volume, 0, 1.0001);
                Assert.InRange(in_.Volume, 0, 1.0001);
                Assert.True(out_.Volume + in_.Volume > 0.6, $"{quiet}/{tail}: провал звука на {p:0.00}");
            }
            Assert.Equal(1, PlanCurves.Levels(plan, 1).Incoming.Volume, 2);
            Assert.Equal(0, PlanCurves.Levels(plan, 1).Outgoing.Volume, 2);
            // Удары остаются на ударах: переход начинается с такта, новый трек — со своей доли.
            Assert.Equal(0, Math.IEEERemainder(plan.OutStart - 0.2, Bar), 3);
            Assert.Equal(0, Math.IEEERemainder(plan.InStart - 0.5, Bar / 4), 3);
        }
    }

    /// <summary>То, на что жаловался тестер: обычный план на тех же треках даёт разную длину.</summary>
    [Fact]
    public void AutomaticPlanLengthDependsOnTheTracks()
    {
        var lengths = new[] { (0, 8), (2, 4), (3, 16), (16, 0) }.Select(x =>
        {
            var (o, i) = (Track(1, 8, 64, tail: x.Item2), Track(2, x.Item1, 72, offset: 0.5));
            return Math.Round(TransitionPlanner.StartingNow(TransitionPlanner.Plan(o, i, S()), o, 20, o.Duration, 1, i, S()).Duration / Bar, 2);
        }).ToList();
        Assert.True(lengths.Distinct().Count() > 1, string.Join("; ", lengths));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(32)]
    public void ManualTransitionKeepsTheLengthFromSettings(int bars) =>
        Assert.Equal(bars * Bar, Press(Track(1, 8, 96), Track(2, 8, 96), 20, S(bars: bars)).Duration, 3);

    [Fact]
    public void LoudPartOfTheIncomingTrackStaysOnTheSwitch()
    {
        var plan = Press(Track(1, 8, 64), Track(2, 8, 72, offset: 0.5), 20, S());
        Assert.Equal("structure", plan.Anchor);
        Assert.Equal(0.5 + 8 * Bar, plan.InStart + plan.Cross * plan.Duration * plan.IncomingRate, 2);
    }

    [Fact]
    public void ShortTransitionSaysWhy()
    {
        var clash = Press(Track(1, 8, 64), Track(2, 8, 72, key: "2B"), 20, S());
        Assert.Equal(TransitionPlanner.ManualClashBars * Bar, clash.Duration, 3);
        Assert.NotNull(clash.FallbackReason);
        Assert.Null(Press(Track(1, 8, 64), Track(2, 8, 72), 20, S()).FallbackReason);
        // Сочетаемость не учитывается — длина обычная.
        Assert.Equal(TransitionPlanner.ManualBars * Bar, Press(Track(1, 8, 64), Track(2, 8, 72, key: "2B"), 20, S() with { HarmonicMixing = false }).Duration, 3);
    }

    [Fact]
    public void NearTheEndTransitionIsAWholeNumberOfBars()
    {
        var o = Track(1, 8, 64);
        for (var at = o.Duration - 14; at < o.Duration - 0.5; at += 0.7)
        {
            var plan = Press(o, Track(2, 8, 72), at, S());
            Assert.True(plan.OutStart + plan.Duration <= o.Duration + 1e-6);
            Assert.True(plan.Duration > 0 && plan.Duration <= 8 * Bar + 1e-6);
            if (plan.Mode == AutomixMode.Beatmatch && plan.Duration >= Bar) Assert.Equal(0, Math.IEEERemainder(plan.Duration, Bar), 3);
        }
    }

    [Fact]
    public void FadeGoesFromFullSoundToSilence()
    {
        foreach (var kind in FadeCurves.All)
        {
            Assert.Equal(1, FadeCurves.At(kind, 0).Volume, 3);
            Assert.Equal(0, FadeCurves.At(kind, 1).Volume, 3);
            var last = 1f;
            for (var p = 0.0; p <= 1; p += 0.05) { var v = FadeCurves.At(kind, p).Volume; Assert.True(v <= last + 1e-4, $"{kind} {p}"); last = v; }
        }
    }

    [Fact]
    public void BetterOrderIsOfferedOnlyWhenItIsBetter()
    {
        MixOrder.Item Item(double bpm) => new(bpm, null, null, true, false, false);
        var mixed = new[] { Item(128), Item(90), Item(127), Item(92), Item(126), Item(91) };
        var order = MixOrder.Better(mixed, 0)!;
        Assert.Equal(0, order[0]);
        Assert.Equal(Enumerable.Range(0, 6), order.Order());
        Assert.Null(MixOrder.Better(order.Select(i => mixed[i]).ToList(), 0));
        Assert.Null(MixOrder.Better(Enumerable.Range(0, 5).Select(_ => new MixOrder.Item(null, null, null, false, false, false)).ToList(), null));
    }
}

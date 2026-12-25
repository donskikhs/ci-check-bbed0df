using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>Перенос тестов Mac 1.1.4: TransitionPlannerTests, TransitionCurveTests, AutomixFuzz074Tests, TagTempo095Tests.
/// В одном классе: «доверять темпу из тегов» — общая настройка, тесты не должны идти параллельно.</summary>
public sealed class AutomixPlannerTests : IDisposable
{
    public void Dispose() => TagTempoPolicy.TrustTags = false;

    private static Track T(long id, double? bpm, double offset = 0.1, double duration = 240, double cueIn = 0, double? cueOut = null,
        string? key = null, double? grid = 0.9) => new()
    {
        Id = id, FilePath = $"/m/{id}.mp3", Title = $"T{id}", Format = "MP3", Duration = duration,
        AnalyzedAt = 1, AnalyzedBpm = bpm, AnalyzedKey = key, BeatOffset = bpm == null ? null : offset,
        CueIn = cueIn, CueOut = cueOut ?? duration, Loudness = -10, GridConfidence = bpm == null ? null : grid,
    };

    private static AutomixSettings S(AutomixMode mode, int bars = 16, double crossfade = 8) =>
        new() { IsEnabled = true, Mode = mode, Bars = bars, CrossfadeSeconds = crossfade };

    [Fact]
    public void BeatmatchAlignsToBarsAndBeats()
    {
        var plan = TransitionPlanner.Plan(T(1, 128, 0.2, cueOut: 236), T(2, 125, 0.35, cueIn: 1.0), S(AutomixMode.Beatmatch));
        Assert.Equal(AutomixMode.Beatmatch, plan.Mode);
        Assert.Null(plan.FallbackReason);
        var beat = 60.0 / 128;
        // Начало — на границе такта сетки уходящего.
        var bars = (plan.OutStart - 0.2) / (4 * beat);
        Assert.Equal(Math.Round(bars), bars, 6);
        // 16 тактов, заканчивается до конца звучания, но не раньше чем за такт.
        Assert.Equal(64 * beat, plan.Duration, 6);
        Assert.True(plan.OutStart + plan.Duration <= 236 + 1e-6);
        Assert.True(plan.OutStart + plan.Duration > 236 - 4 * beat - 1e-6);
        // Новый вступает на долю после тишины.
        var incBeat = 60.0 / 125;
        Assert.True(plan.InStart >= 1.0);
        Assert.Equal(Math.Round((plan.InStart - 0.35) / incBeat), (plan.InStart - 0.35) / incBeat, 6);
        Assert.Equal(128.0 / 125, plan.IncomingRate, 9);
    }

    [Fact]
    public void FallsBackToCrossfadeWithoutGridOrWithDifferentTempo()
    {
        var settings = S(AutomixMode.BassSwap, crossfade: 6);
        var noGrid = TransitionPlanner.Plan(T(1, 128), T(2, null), settings);
        Assert.Equal(AutomixMode.Crossfade, noGrid.Mode);
        Assert.NotNull(noGrid.FallbackReason);
        Assert.Equal(6, noGrid.Duration);
        Assert.Equal(1, noGrid.IncomingRate);

        var tooFar = TransitionPlanner.Plan(T(1, 140), T(2, 100), settings);
        Assert.Equal(AutomixMode.Crossfade, tooFar.Mode);
        Assert.Contains("%", tooFar.FallbackReason);

        // Сетка ненадёжна или надёжность не измерена — кроссфейд.
        var shaky = TransitionPlanner.Plan(T(1, 128, grid: 0.3), T(2, 128), S(AutomixMode.Beatmatch));
        Assert.Equal(AutomixMode.Crossfade, shaky.Mode);
        Assert.Contains("ненадёжна", shaky.FallbackReason);
        var unknown = TransitionPlanner.Plan(T(1, 128, grid: null), T(2, 128), S(AutomixMode.Beatmatch));
        Assert.Contains("не определена", unknown.FallbackReason);
    }

    [Fact]
    public void DoubleAndHalfTempoMix()
    {
        var plan = TransitionPlanner.Plan(T(1, 174), T(2, 86), S(AutomixMode.Beatmatch));
        Assert.Equal(AutomixMode.Beatmatch, plan.Mode);
        Assert.Equal(174.0 / 172, plan.IncomingRate, 9);
    }

    [Fact]
    public void CutEchoAndShortTracks()
    {
        var cut = TransitionPlanner.Plan(T(1, 128), T(2, 128), S(AutomixMode.Cut));
        Assert.Equal(AutomixMode.Cut, cut.Mode);
        Assert.True(cut.Duration < 0.1);
        var echo = TransitionPlanner.Plan(T(1, 120), T(2, 120), S(AutomixMode.EchoOut, bars: 32));
        Assert.Equal(16 * 0.5, echo.Duration, 6);
        Assert.True(echo.BeatPeriod > 0);
        var shortPlan = TransitionPlanner.Plan(T(1, 120, duration: 30), T(2, 120), S(AutomixMode.Beatmatch, bars: 32));
        Assert.True(shortPlan.Duration <= 10 + 1e-6);
        Assert.True(shortPlan.OutStart >= 0);
    }

    [Fact]
    public void CrossfadeRespectsSilenceSetting()
    {
        var o = T(1, null, duration: 200, cueOut: 195);
        var i = T(2, null, cueIn: 2.5);
        var plan = TransitionPlanner.Plan(o, i, S(AutomixMode.Crossfade, crossfade: 8));
        Assert.Equal(187, plan.OutStart, 9);
        Assert.Equal(2.5, plan.InStart, 9);
        plan = TransitionPlanner.Plan(o, i, S(AutomixMode.Crossfade, crossfade: 8) with { SkipSilence = false });
        Assert.Equal(192, plan.OutStart, 9);
        Assert.Equal(0, plan.InStart);
    }

    [Fact]
    public void PlaybackBoundsLimitTheTransition()
    {
        // Пользовательский конец уходящего 150 с — переход заканчивается до него; новый — не раньше своего начала.
        var o = T(1, null) with { PlayEnd = 150 };
        var i = T(2, null) with { PlayStart = 12 };
        var plan = TransitionPlanner.Plan(o, i, S(AutomixMode.Crossfade, crossfade: 8));
        Assert.Equal(142, plan.OutStart, 9);
        Assert.Equal(12, plan.InStart, 9);
    }

    [Fact]
    public void StartingNowWaitsForBarOrBeat()
    {
        var o = T(1, 120, 0.1);
        var plan = TransitionPlanner.Plan(o, T(2, 120), S(AutomixMode.Beatmatch));
        // Такт = 2 с: ближайшая граница такта после 50,3 — 52,1 (ближе 2,5 с) — с неё.
        var now = TransitionPlanner.StartingNow(plan, o, 50, 240);
        Assert.Equal(52.1, now.OutStart, 6);
        // Кроссфейд — через 0,3 с.
        var cross = TransitionPlanner.StartingNow(plan with { Mode = AutomixMode.Crossfade }, o, 50, 240);
        Assert.Equal(50.3, cross.OutStart, 6);
        // В конце трека переход укорачивается до оставшегося.
        var late = TransitionPlanner.StartingNow(plan, o, 236, 240);
        Assert.True(late.OutStart + late.Duration <= 240 + 1e-6);
    }

    [Fact]
    public void EqualPowerKeepsLoudness()
    {
        foreach (var mode in new[] { AutomixMode.Crossfade, AutomixMode.Beatmatch })
        {
            for (var p = 0.0; p <= 1.0001; p += 0.1)
            {
                var (o, i) = TransitionCurves.Levels(mode, p);
                Assert.Equal(1, o.Volume * o.Volume + i.Volume * i.Volume, 2);
            }
            Assert.Equal(0, TransitionCurves.Levels(mode, 0).Incoming.Volume, 6);
            Assert.Equal(0, TransitionCurves.Levels(mode, 1).Outgoing.Volume, 6);
        }
    }

    [Fact]
    public void BassSwapAtMiddle()
    {
        var before = TransitionCurves.Levels(AutomixMode.BassSwap, 0.49);
        var after = TransitionCurves.Levels(AutomixMode.BassSwap, 0.51);
        Assert.Equal(TransitionCurves.BassKill, before.Incoming.BassCut);
        Assert.Equal(0, before.Outgoing.BassCut);
        Assert.Equal(0, after.Incoming.BassCut);
        Assert.Equal(TransitionCurves.BassKill, after.Outgoing.BassCut);
        Assert.Equal(1, before.Outgoing.Volume, 6);
        Assert.Equal(1, TransitionCurves.Levels(AutomixMode.BassSwap, 0.3).Incoming.Volume, 6);
    }

    [Fact]
    public void FilterEchoAndCut()
    {
        Assert.True(TransitionCurves.Levels(AutomixMode.Filter, 0).Outgoing.HighPass < 25);
        Assert.True(TransitionCurves.Levels(AutomixMode.Filter, 1).Outgoing.HighPass > 3000);
        var echo = TransitionCurves.Levels(AutomixMode.EchoOut, 0.2);
        Assert.Equal(0, echo.Outgoing.Dry, 6);
        Assert.True(echo.Outgoing.EchoWet > 0);
        Assert.True(echo.Outgoing.Volume > 0);
        Assert.Equal(0, TransitionCurves.Levels(AutomixMode.Cut, 0.4).Incoming.Volume);
        Assert.Equal(1, TransitionCurves.Levels(AutomixMode.Cut, 0.6).Incoming.Volume);
    }

    [Fact]
    public void PlansAreAlwaysFiniteAndInsideTracks()
    {
        var g = new Random(1074);
        T Pick<T>(IReadOnlyList<T> values) => values[g.Next(values.Count)];
        Track Rand(long id)
        {
            double?[] bpms = [null, 0, -120, 0.001, 60, 128, 174, 999, double.NaN, double.PositiveInfinity];
            var analyzed = g.Next(2) == 0;
            return new Track
            {
                Id = id, FilePath = $"/m/{id}", Title = "T", Format = "MP3", Duration = Pick([0, 0.05, 1, 4, 30, 200, 3600.0]),
                Bpm = Pick(bpms),
                AnalyzedAt = analyzed ? 1 : null, AnalyzedBpm = Pick(bpms), AnalyzedKey = Pick<string?>([null, "Am", "??"]),
                BeatOffset = Pick<double?>([null, 0, -5, 0.3, 1e6, double.NaN]), CueIn = Pick<double?>([0, 0.5, -1, 1e6, double.NaN]),
                CueOut = Pick<double?>([0, 10, 1e6, -3, double.NaN]), Loudness = Pick<double?>([-14, 0, 5, double.NegativeInfinity, double.NaN]),
                GridConfidence = Pick<double?>([null, 0, 0.9, 1, 7, double.NaN]),
                PlayStart = Pick<double?>([null, 0, 0.5, 10, -1, 1e7]), PlayEnd = Pick<double?>([null, 0, 0.2, 20, 1e7]),
            };
        }
        var problems = new List<string>();
        for (var round = 0; round < 20000 && problems.Count < 10; round++)
        {
            var o = Rand(1);
            var i = Rand(2);
            var settings = new AutomixSettings
            {
                IsEnabled = true, Mode = Pick(AutomixModes.All), Bars = Pick(AutomixSettings.BarOptions.Concat([0, 1, 1000]).ToList()),
                CrossfadeSeconds = Pick([0, 0.1, 8, 60, 10000, -5.0]), MaxTempoChange = Pick(AutomixSettings.TempoOptions.Concat([0, 1, -0.5]).ToList()),
                SkipSilence = g.Next(2) == 0,
            };
            var rate = Pick([1, 0.92, 1.08, 0.0001, 4.0]);
            var duration = Pick<double?>([null, 0, 0.01, 200]);
            var plan = TransitionPlanner.Plan(o, i, settings, rate, duration);
            if (g.Next(2) == 0) plan = TransitionPlanner.StartingNow(plan, o, Pick([0, 1, 199, 1e6, -1.0]), duration ?? o.Duration);
            double[] values = [plan.OutStart, plan.InStart, plan.Duration, plan.IncomingRate, plan.BeatPeriod];
            if (values.Any(v => !double.IsFinite(v))) problems.Add($"{round}: нечисловой план {plan}");
            else if (plan.Duration < 0 || plan.InStart < 0 || plan.OutStart < 0 || plan.IncomingRate <= 0 || plan.BeatPeriod < 0)
                problems.Add($"{round}: отрицательное значение {plan}");
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void TrustTagTempoOnlyWhenCompatible()
    {
        TagTempoPolicy.TrustTags = false;
        Assert.Equal(124.3, TagTempoPolicy.GridBpm(124.3, 124));
        TagTempoPolicy.TrustTags = true;
        Assert.Equal(124, TagTempoPolicy.GridBpm(124.3, 124));
        Assert.Equal(174, TagTempoPolicy.GridBpm(87, 174));
        Assert.Equal(128, TagTempoPolicy.GridBpm(128, 100));
        Assert.Equal(128, TagTempoPolicy.GridBpm(128, null));
        Assert.Null(TagTempoPolicy.GridBpm(null, 128));
        // Сетка Serato при доверии тегам — целиком, надёжность 1.
        var t = T(1, 124.3, 0.2) with { Bpm = 124, SeratoBpm = 124, SeratoFirstBeat = 0.25 };
        Assert.Equal((124.0, 0.25, 1.0), (t.Analysis!.Bpm!.Value, t.Analysis.BeatOffset!.Value, t.Analysis.GridConfidence!.Value));
        TagTempoPolicy.TrustTags = false;
        Assert.Equal(124.3, t.Analysis!.Bpm);
    }

    [Fact]
    public void SettingsJsonLikeMac()
    {
        var json = """{"isEnabled":true,"mode":"bassSwap","bars":8,"crossfadeSeconds":6,"maxTempoChange":0.06,"glideTempoBack":false,"skipSilence":true,"matchLoudness":false}""";
        var s = AutomixSettings.FromJson(json);
        Assert.Equal(new AutomixSettings { IsEnabled = true, Mode = AutomixMode.BassSwap, Bars = 8, CrossfadeSeconds = 6, MaxTempoChange = 0.06, GlideTempoBack = false, MatchLoudness = false }, s);
        Assert.Equal(s, AutomixSettings.FromJson(s.ToJson()));
        Assert.Contains("\"mode\":\"bassSwap\"", s.ToJson());
        // Старые настройки без новых полей и неизвестный режим — по умолчанию.
        var old = AutomixSettings.FromJson("""{"isEnabled":true,"mode":"spinback"}""");
        Assert.True(old.IsEnabled);
        Assert.Equal(AutomixMode.Beatmatch, old.Mode);
        Assert.Equal(new AutomixSettings(), AutomixSettings.FromJson("мусор"));
    }
}

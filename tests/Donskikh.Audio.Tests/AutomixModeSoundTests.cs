using Donskikh.Audio.Mixing;
using Donskikh.Core.Mixing;

namespace Donskikh.Audio.Tests;

/// <summary>
/// Режимы автосведения «как заявлено» — по звуку на выходе (перенос AutomixModes085Tests с Mac). Уходящий трек:
/// бас 50 Гц + 1 кГц, новый: бас 70 Гц + 3 кГц; уровень каждой составляющей виден отдельно (Гёрцель).
/// </summary>
public class AutomixModeSoundTests
{
    private const int Rate = 48000;
    private const double Full = 0.3;

    private static float[] Tones(double seconds, double gain, params double[] freqs)
    {
        var n = (int)(seconds * Rate);
        var data = new float[n * 2];
        for (var i = 0; i < n; i++)
        {
            var v = (float)(freqs.Sum(f => Math.Sin(2 * Math.PI * f * i / Rate) * 0.3) * gain);
            data[i * 2] = data[i * 2 + 1] = v;
        }
        return data;
    }

    private static double Level(ReadOnlySpan<float> stereo, double freq)
    {
        var n = stereo.Length / 2;
        var coeff = 2 * Math.Cos(2 * Math.PI * freq / Rate);
        double s1 = 0, s2 = 0;
        for (var i = 0; i < n; i++)
        {
            var s0 = stereo[i * 2] + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        return Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - coeff * s1 * s2)) / n * 2;
    }

    private static double Db(double value, double reference) => 20 * Math.Log10(Math.Max(value, 1e-9) / reference);

    private static DeckMixer Mixer(AutomixMode mode, double gainDb = 0)
    {
        var mixer = new DeckMixer(prefetch: false);
        var g = Math.Pow(10, gainDb / 20);
        mixer.Active.Load(new ArraySource(Tones(30, 1, 50, 1000), 2, Rate), gainDb: gainDb);
        mixer.Active.Volume = 1;
        mixer.Active.Play();
        mixer.Standby.Load(new ArraySource(Tones(30, 1, 70, 3000), 2, Rate), gainDb: gainDb);
        mixer.Standby.Volume = 1;
        mixer.StartTransition(new TransitionPlan { Mode = mode, OutStart = 1, InStart = 0, Duration = 8, IncomingRate = 1, BeatPeriod = 0.5 });
        return mixer;
    }

    /// <summary>Уровни (50, 1000, 70, 3000 Гц) в окне 16 384 кадра с серединой на прогрессе p (переход начинается на 1 с, длится 8 с).</summary>
    private static Dictionary<double, (double OutBass, double OutTop, double InBass, double InTop)> Levels(AutomixMode mode, params double[] progresses)
    {
        var mixer = Mixer(mode);
        var result = new Dictionary<double, (double, double, double, double)>();
        var rendered = 0.0;
        var block = new float[480 * 2];
        foreach (var p in progresses.Order())
        {
            const int window = 16384;
            var startAt = 1 + p * 8 - window / 2.0 / Rate + 0.002; // + задержка ограничителя
            while (rendered + 480.0 / Rate <= startAt) { mixer.Render(block, 2, Rate); rendered += 480.0 / Rate; }
            var buffer = new float[window * 2];
            mixer.Render(buffer, 2, Rate);
            rendered += window / (double)Rate;
            result[p] = (Level(buffer, 50), Level(buffer, 1000), Level(buffer, 70), Level(buffer, 3000));
        }
        return result;
    }

    [Fact]
    public void BassSwapExchangesBassInTheMiddle()
    {
        var l = Levels(AutomixMode.BassSwap, 0.3, 0.45, 0.6, 0.7);
        Assert.True(l[0.3].InTop > Full * 0.8, "новый вошёл к четверти перехода");
        Assert.True(Db(l[0.3].InBass, Full) < -20, "бас нового убран до середины");
        Assert.True(l[0.45].OutBass > Full * 0.8, "бас старого на месте до середины");
        Assert.True(Db(l[0.6].OutBass, Full) < -20, "бас старого убран после середины");
        Assert.True(l[0.6].InBass > Full * 0.8, "бас нового включился в середине");
        Assert.True(l[0.7].OutTop > Full * 0.8, "старый уходит только в последней четверти");
    }

    [Fact]
    public void FilterDissolvesOutgoing()
    {
        var l = Levels(AutomixMode.Filter, 0.05, 0.5, 0.95);
        Assert.True(l[0.05].OutBass > Full * 0.7, "в начале старый целиком");
        Assert.True(Db(l[0.5].OutBass, Full) < -20, "к середине фильтр убрал низ старого");
        Assert.True(l[0.5].OutTop > Full * 0.5, "верх старого ещё слышен");
        Assert.True(l[0.5].InBass > Full * 0.8, "новый к середине — в полную силу");
        Assert.True(Db(l[0.95].OutTop, Full) < -20, "к концу старый растворился");
    }

    [Fact]
    public void EchoOutLeavesTailAfterDrySignal()
    {
        var l = Levels(AutomixMode.EchoOut, 0.05, 0.3, 0.995);
        Assert.True(l[0.05].InTop > Full * 0.5, $"новый вступает сразу: {l[0.05].InTop:0.000}");
        // Непрерывный переход (на Mac тест держал начало дольше — эхо успевало набраться): хвост около −24 дБ.
        Assert.True(l[0.3].OutTop > Full * 0.05, $"хвост эха старого слышен: {l[0.3].OutTop:0.000}");
        Assert.True(l[0.3].OutTop < Full * 0.9, "звучит эхо, а не сухой сигнал");
        Assert.True(Db(l[0.995].OutTop, Full) < -30, "к концу эхо затухло");
    }

    [Theory]
    [InlineData(AutomixMode.Crossfade)]
    [InlineData(AutomixMode.Beatmatch)]
    public void CrossfadeAndBeatmatchKeepLoudness(AutomixMode mode)
    {
        var l = Levels(mode, 0.03, 0.5, 0.97);
        foreach (var p in new[] { 0.03, 0.5, 0.97 })
        {
            var power = Math.Pow(l[p].OutTop, 2) + Math.Pow(l[p].InTop, 2);
            Assert.InRange(Db(Math.Sqrt(power), Full), -1.5, 1.5);
        }
    }

    [Theory]
    [InlineData(AutomixMode.EchoOut)]
    [InlineData(AutomixMode.Filter)]
    [InlineData(AutomixMode.BassSwap)]
    [InlineData(AutomixMode.Cut)]
    public void EffectModesKeepReplayGainWithoutClicks(AutomixMode mode)
    {
        var mixer = Mixer(mode, gainDb: -6);
        var output = new float[12 * Rate * 2];
        for (var done = 0; done < output.Length / 2; done += 512) mixer.Render(output.AsSpan(done * 2, Math.Min(512, output.Length / 2 - done) * 2), 2, Rate);
        Assert.InRange(Db(Level(output.AsSpan(0, 16384 * 2), 1000), Full), -7, -5);
        var worst = 0f;
        for (var i = 1; i < output.Length / 2; i++) worst = Math.Max(worst, Math.Abs(output[i * 2] - output[(i - 1) * 2]));
        // Естественный наибольший шаг смеси тонов ≈ 0,17 (без ReplayGain); щелчок — резкий скачок выше.
        Assert.True(worst < 0.25f, $"{mode}: скачок сигнала {worst}");
        Assert.InRange(Db(Level(output.AsSpan(output.Length - 16384 * 2), 3000), Full), -7.5, -4.5);
    }
}

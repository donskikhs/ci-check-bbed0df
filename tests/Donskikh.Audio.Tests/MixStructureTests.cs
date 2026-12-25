using Donskikh.Audio.Analysis;

namespace Donskikh.Audio.Tests;

/// <summary>Анализ строения на синтезированном треке — перенос Automix115Tests (Mac 1.1.5).</summary>
public sealed class MixStructureTests
{
    private static readonly double Rate = AudioAnalyzer.AnalysisRate;

    /// <summary>
    /// 128 BPM: 8 тактов тихого вступления (хэт и аккорд), 8 тактов бочки без баса, «дроп» с басом на такте 16 и 32 громких
    /// такта, 8 тактов концовки без баса. Малый барабан на 2 и 4, аккорд меняется на сильной доле.
    /// </summary>
    internal static float[] DanceTrack(double firstBeat = 0.25)
    {
        const double bpm = 128, period = 60 / bpm, bar = 4 * period;
        const int bars = 56;
        var total = (int)((firstBeat + bars * bar + 1) * Rate);
        var s = new float[total];
        var noise = new Random(1);
        double[][] chords = [[220, 261.63, 329.63], [174.61, 220, 261.63], [196, 246.94, 293.66], [164.81, 207.65, 246.94]];
        for (var b = 0; b < bars; b++)
        {
            var barStart = firstBeat + b * bar;
            bool intro = b < 8, noBass = b < 16 || b >= 48, outro = b >= 48;
            var chord = chords[b % 4];
            var gain = intro ? 0.015 : outro ? 0.025 : 0.04;
            for (var i = (int)(barStart * Rate); i < Math.Min((int)((barStart + bar) * Rate), total); i++)
            {
                var t = i / Rate;
                var v = chord.Sum(f => Math.Sin(2 * Math.PI * f * t));
                s[i] += (float)(v * gain);
                if (!noBass) s[i] += (float)(0.7 * Math.Sin(2 * Math.PI * 55 * t));
            }
            for (var beat = 0; beat < 4; beat++)
            {
                var at = barStart + beat * period;
                if (!intro)
                {
                    var k0 = (int)(at * Rate);
                    for (var k = 0; k < (int)(0.12 * Rate) && k0 + k < total; k++)
                    {
                        var t = k / Rate;
                        s[k0 + k] += (float)(Math.Sin(2 * Math.PI * (55 + 90 * Math.Exp(-t * 40)) * t) * Math.Exp(-t * 25) * (outro ? 0.5 : 0.8));
                    }
                    if (beat is 1 or 3)
                        for (var k = 0; k < (int)(0.08 * Rate) && k0 + k < total; k++)
                            s[k0 + k] += (float)((noise.NextDouble() * 2 - 1) * Math.Exp(-k / Rate * 35) * 0.35);
                }
                var hat = (int)((at + period / 2) * Rate);
                for (var k = 0; k < (int)(0.03 * Rate) && hat + k < total; k++)
                    s[hat + k] += (float)((noise.NextDouble() * 2 - 1) * Math.Exp(-k / Rate * 120) * 0.15);
            }
        }
        return s;
    }

    [Fact]
    public void AnalyzerFindsDownbeatDropIntroAndOutro()
    {
        const double firstBeat = 0.25, bar = 240 / 128.0;
        var analysis = AudioAnalyzer.Analyze(DanceTrack(firstBeat), Rate);
        Assert.Equal(128, analysis.Bpm!.Value, 0.3);
        var s = analysis.Structure!;
        Assert.True(s.HasBars);
        var offBar = (s.Downbeat - firstBeat) / bar;
        Assert.True(Math.Abs(offBar - Math.Round(offBar)) < 0.06, $"сильная доля {s.Downbeat}");
        Assert.Equal(firstBeat + 16 * bar, s.DropAt!.Value, 0.1);
        Assert.True(s.IntroEnd > firstBeat + 7 * bar);
        var downbeatBar = (int)Math.Round((s.Downbeat - firstBeat) / bar);
        byte BassAt(int synthBar) => s.Bass[synthBar - downbeatBar];
        Assert.True(BassAt(30) >= 7);
        Assert.True(BassAt(52) <= 4);
        Assert.True(BassAt(10) <= 4);
        Assert.InRange(s.Energy, 1, 10);
    }

    [Fact]
    public void AnalyzerWithoutGridStillFindsIntroAndEnergy()
    {
        var samples = AudioAnalyzerTests.SynthTrack(120, 0.2, 40);
        var s = MixStructureAnalyzer.Analyze(samples, Rate, null, null, 0, 40, -12);
        Assert.NotNull(s);
        Assert.False(s!.HasBars);
        Assert.InRange(s.Energy, 1, 10);
    }

    /// <summary>Mac 1.1.18: первую долю, найденную нейросетью, расчёт строения не переставляет; без нейросети — по звуку.</summary>
    [Fact]
    public void TrustedDownbeatIsKept()
    {
        var samples = DanceTrack(0.25);
        const double period = 60 / 128.0;
        double Beat(bool trusted) => ((MixStructureAnalyzer.Analyze(samples, Rate, 128, 0.25 + 2 * period, 0, 105, -10, trusted)!.Downbeat - 0.25) / period + 0.01) % 4;
        Assert.InRange(Beat(true), 1.99, 2.03);
        Assert.InRange(Beat(false), 0, 0.03);
    }
}

using Donskikh.Audio.Analysis;

namespace Donskikh.Audio.Tests;

/// <summary>Анализ темпа, сетки и тональности на синтезированных «треках» с известным ответом (перенос тестов Mac).</summary>
public class AudioAnalyzerTests
{
    private const double Rate = AudioAnalyzer.AnalysisRate;

    /// <summary>Бочка на каждую долю, хэт на слабые доли, аккорд фоном; тишина <paramref name="silence"/> с по краям.</summary>
    internal static float[] SynthTrack(double bpm, double firstBeat, double seconds = 45, double[]? chord = null, double silence = 0)
    {
        chord ??= [220.0, 261.63, 329.63]; // A3, C4, E4 — ля минор
        var total = (int)((seconds + 2 * silence) * Rate);
        var samples = new float[total];
        int start = (int)(silence * Rate), end = total - (int)(silence * Rate);
        var noise = new Random(42);
        for (var i = start; i < end; i++)
        {
            var t = i / Rate;
            var value = 0.0;
            foreach (var f in chord) value += Math.Sin(2 * Math.PI * f * t) + 0.3 * Math.Sin(4 * Math.PI * f * t);
            samples[i] = (float)(value * 0.04);
        }
        var period = 60 / bpm;
        var beat = silence + firstBeat;
        while (beat < seconds + silence - 0.2)
        {
            var at = (int)(beat * Rate);
            for (var k = 0; k < (int)(0.12 * Rate) && at + k < end; k++)
            {
                var t = k / Rate;
                samples[at + k] += (float)(Math.Sin(2 * Math.PI * (55 + 90 * Math.Exp(-t * 40)) * t) * Math.Exp(-t * 25) * 0.8);
            }
            var hat = (int)((beat + period / 2) * Rate);
            for (var k = 0; k < (int)(0.03 * Rate) && hat + k < end; k++)
            {
                var t = k / Rate;
                samples[hat + k] += (float)((noise.NextDouble() * 2 - 1) * Math.Exp(-t * 120) * 0.25);
            }
            beat += period;
        }
        return samples;
    }

    [Fact]
    public void DetectsTempoPhaseAndKey()
    {
        var a = AudioAnalyzer.Analyze(SynthTrack(128, 0.30), Rate);
        Assert.NotNull(a.Bpm);
        Assert.InRange(a.Bpm!.Value, 127.85, 128.15);
        var period = 60 / a.Bpm.Value;
        var error = Math.Abs(a.BeatOffset!.Value - 0.30) % period;
        Assert.True(Math.Min(error, period - error) < 0.03, $"Первая доля: {a.BeatOffset}");
        Assert.Equal("Am", a.Key);
        Assert.Equal("8A", Core.Camelot.FromKey(a.Key!));
        Assert.True(a.TempoConfidence > 0);
        Assert.NotNull(a.GridConfidence);
        Assert.True(a.GridConfidence > 0.8, $"Сетка ровная: {a.GridConfidence}");
    }

    [Theory]
    [InlineData(174, 0.1)]
    [InlineData(95, 0.2)]
    public void FastAndSlowTempos(double bpm, double first)
    {
        var a = AudioAnalyzer.Analyze(SynthTrack(bpm, first), Rate);
        Assert.InRange(a.Bpm!.Value, bpm - 0.3, bpm + 0.3);
    }

    [Fact]
    public void FractionalTempo()
    {
        var a = AudioAnalyzer.Analyze(SynthTrack(123.5, 0), Rate);
        Assert.InRange(a.Bpm!.Value, 123.35, 123.65);
        Assert.Equal(123.5, a.DisplayBpm);
    }

    [Fact]
    public void MajorKey()
    {
        var a = AudioAnalyzer.Analyze(SynthTrack(120, 0, chord: [261.63, 329.63, 392.0]), Rate);
        Assert.Equal("C", a.Key);
        Assert.Equal("8B", Core.Camelot.FromKey(a.Key!));
    }

    [Fact]
    public void SilenceBoundsAndLoudness()
    {
        var a = AudioAnalyzer.Analyze(SynthTrack(128, 0, seconds: 20, silence: 3), Rate);
        Assert.InRange(a.CueIn, 2.9, 3.1);
        Assert.InRange(a.CueOut, 22.7, 23.3);
        Assert.InRange(a.Loudness, -40, 0);
        Assert.True(a.BeatOffset >= 2.9, "Первая доля — не в тишине");
    }

    [Fact]
    public void SilentInputHasNoTempoOrKey()
    {
        var a = AudioAnalyzer.Analyze(new float[(int)(10 * Rate)], Rate);
        Assert.Null(a.Key);
        Assert.True(a.Loudness < -100);
    }

    [Fact]
    public void BeatGridHelper()
    {
        var a = new TrackAnalysis(120, 0.25, null, 0, 10, -10, 1);
        Assert.Equal(0.25, a.BeatAtOrAfter(0)!.Value, 9);
        Assert.Equal(0.75, a.BeatAtOrAfter(0.26)!.Value, 9);
        Assert.Equal(0.75, a.BeatAtOrAfter(0.75)!.Value, 9);
    }

    [Theory]
    [InlineData(127.98, 128)]
    [InlineData(127.5, 127.5)]
    [InlineData(123.46, 123.5)]
    public void DisplayBpmRounding(double bpm, double shown) =>
        Assert.Equal(shown, new TrackAnalysis(bpm, 0, null, 0, 1, 0, 1).DisplayBpm);

    [Theory]
    [InlineData("tone.wav")]
    [InlineData("tone.mp3")]
    [InlineData("tone.flac")]
    public void ReadsRealFileAtAnalysisRate(string file)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", file);
        using var source = AudioDecoding.Open(path);
        var seconds = source.LengthFrames / (double)source.SampleRate;
        var samples = AudioAnalyzer.ReadMono(source);
        Assert.InRange(samples.Length, seconds * Rate * 0.98, seconds * Rate * 1.02);
        Assert.True(AudioAnalyzer.RmsDecibels(samples) > -30);
    }

    [Fact]
    public void FftMatchesAccelerateScale()
    {
        // Синус ровно на бине 8 с амплитудой 1: |X| математического ДПФ с окном Ханна = N/4, у vDSP — вдвое больше.
        const int n = 1024;
        var input = new float[n];
        for (var i = 0; i < n; i++) input[i] = (float)Math.Sin(2 * Math.PI * 8 * i / n);
        var output = new float[n / 2];
        new Fft(n).Magnitudes(input, output);
        Assert.Equal(n / 2.0, output[8], 1);
        Assert.Equal(n / 4.0, output[7], 1);
        Assert.True(output[20] < 1e-3);
    }
}

public class Mp3HeaderTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    /// <summary>Копия tone.mp3 без служебного кадра Info — как MP3 без заголовка LAME.</summary>
    private static string WithoutInfoFrame()
    {
        var bytes = File.ReadAllBytes(Fixture("tone.mp3"));
        var i = 0;
        if (bytes[0] == 'I' && bytes[1] == 'D' && bytes[2] == '3')
            i = 10 + ((bytes[6] & 0x7F) << 21 | (bytes[7] & 0x7F) << 14 | (bytes[8] & 0x7F) << 7 | (bytes[9] & 0x7F));
        while (!(bytes[i] == 0xFF && (bytes[i + 1] & 0xE0) == 0xE0)) i++;
        int[] kbps = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        int[] rates = [44100, 48000, 32000];
        var size = 144000 * kbps[bytes[i + 2] >> 4] / rates[(bytes[i + 2] >> 2) & 3] + ((bytes[i + 2] >> 1) & 1);
        var path = Path.Combine(Path.GetTempPath(), $"noinfo-{Guid.NewGuid():N}.mp3");
        File.WriteAllBytes(path, [.. bytes[..i], .. bytes[(i + size)..]]);
        return path;
    }

    [Fact]
    public void DetectsInfoFrame()
    {
        Assert.True(Mp3Header.HasInfoFrame(Fixture("tone.mp3")));
        Assert.Equal(0, Mp3Header.ExtraLeadingFrames(Fixture("tone.mp3")));
        var bare = WithoutInfoFrame();
        try
        {
            Assert.False(Mp3Header.HasInfoFrame(bare));
            Assert.Equal(Mp3Header.DecoderDelay, Mp3Header.ExtraLeadingFrames(bare));
        }
        finally { File.Delete(bare); }
    }

    [Fact]
    public void BareMp3SkipsDecoderDelay()
    {
        var bare = WithoutInfoFrame();
        try
        {
            // Без заголовка декодер выдаёт задержку кодировщика и декодера; мы отрезаем 529 — как Apple.
            using var raw = AudioDecoding.Open(bare);
            using var withHeader = AudioDecoding.Open(Fixture("tone.mp3"));
            Assert.True(raw.LengthFrames > withHeader.LengthFrames, $"{raw.LengthFrames} / {withHeader.LengthFrames}");
            var buffer = new float[4096 * raw.Channels];
            long total = 0;
            int n;
            while ((n = raw.Read(buffer)) > 0) total += n;
            Assert.Equal(raw.LengthFrames, total);
            raw.Seek(1000);
            Assert.True(raw.Read(buffer) > 0);
        }
        finally { File.Delete(bare); }
    }
}

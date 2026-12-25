using Donskikh.Audio.Analysis;
using Donskikh.Core.Sound;

namespace Donskikh.Audio.Tests;

/// <summary>
/// Спектр, чтение отрывков и спектрограмма — перенос SpectralQuality116Tests, QualityCheck116Tests (чтение) и
/// Spectrogram116Tests. Сигнал — тот же, отсчёт в отсчёт, что в тестах Mac; эталонные числа сняты с кода Mac 1.1.17.
/// </summary>
public sealed class QualitySpectrumTests : IDisposable
{
    private const int Rate = 44_100;
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-spectrum-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private struct SplitMix(ulong seed)
    {
        private ulong _state = seed;
        public ulong Next()
        {
            _state += 0x9E3779B97F4A7C15;
            var z = _state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            return z ^ (z >> 31);
        }
    }

    /// <summary>
    /// Тоны со случайными фазами от 60 Гц до среза, спад −3 дБ на октаву, ~−17 дБ RMS, и слабый шум ~−80 дБ: абсолютной
    /// цифровой тишины выше среза в настоящих файлах не бывает.
    /// </summary>
    private static float[] Signal(double cutoff, double seconds = 4, int rate = Rate, float level = 0.05f)
    {
        var rng = new SplitMix(7);
        var samples = new float[(int)(seconds * rate)];
        var tones = new List<(double W, double A, double P)>();
        for (var f = 60.0; f < cutoff;)
        {
            tones.Add((2 * Math.PI * f / rate, 1 / Math.Sqrt(f), rng.Next() % 10_000 / 10_000.0 * 2 * Math.PI));
            f += 80 + rng.Next() % 41;
        }
        var norm = Math.Sqrt(tones.Sum(t => t.A * t.A));
        foreach (var (w, a, p) in tones)
        {
            var amplitude = (float)(a / norm) * level * 4;
            var phase = p;
            for (var i = 0; i < samples.Length; i++) { samples[i] += amplitude * (float)Math.Sin(phase); phase += w; }
        }
        for (var i = 0; i < samples.Length; i++) samples[i] += level * 0.0005f * (rng.Next() % 2001 / 1000f - 1);
        return samples;
    }

    private static Spectrogram Compute(float[] samples, int rate = Rate, double maxSeconds = Spectrogram.MaxSeconds) =>
        Spectrogram.Compute(new ArraySource(samples, 1, rate), maxSeconds: maxSeconds);

    private static string Fixture(params string[] name) => Path.Combine([AppContext.BaseDirectory, "Fixtures", .. name]);

    /// <summary>WAV Float32, все каналы одинаковые.</summary>
    private string WriteWav(string name, float[] samples, int rate = Rate, int channels = 2)
    {
        var path = Path.Combine(_dir, name);
        using var w = new BinaryWriter(File.Create(path));
        var bytes = samples.Length * channels * 4;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)3); w.Write((short)channels); w.Write(rate); w.Write(rate * channels * 4); w.Write((short)(channels * 4)); w.Write((short)32);
        w.Write("data"u8); w.Write(bytes);
        foreach (var s in samples) for (var c = 0; c < channels; c++) w.Write(s);
        return path;
    }

    // ── Срез и итог ───────────────────────────────────────────────────────────

    /// <summary>Те же отсчёты через код Mac (Accelerate): сумма уровней, срез, ступень и итог для «320 кбит/с».</summary>
    [Theory]
    [InlineData(15_500, -969.224, 15_500, 128, QualityVerdict.Suspicious)]
    [InlineData(16_000, -617.363, 16_000, 128, QualityVerdict.Suspicious)]
    [InlineData(17_000, 118.948, 17_000, 128, QualityVerdict.Suspicious)]
    [InlineData(18_000, 842.150, 18_100, 160, QualityVerdict.Suspicious)]
    [InlineData(18_800, 1406.223, 18_800, 192, QualityVerdict.Suspicious)]
    [InlineData(19_450, 1884.113, 19_500, 224, QualityVerdict.Genuine)]
    [InlineData(19_700, 2059.964, 19_700, 256, QualityVerdict.Genuine)]
    [InlineData(19_900, 2215.455, 20_000, 320, QualityVerdict.Genuine)]
    public void MatchesMacOnTheSameSignal(double cutoff, double levelSum, double found, int kbps, QualityVerdict verdict)
    {
        var spectrum = QualityReader.Spectrum(Signal(cutoff), Rate);
        Assert.Equal(85, spectrum.LoudFrames);
        Assert.Equal(levelSum, spectrum.Levels.Sum(), 1.0); // 220 полос: в среднем расхождение меньше 0,005 дБ
        Assert.Equal(new QualityResult(verdict, found, kbps), SpectralQuality.Evaluate(spectrum, false, 320));
    }

    [Fact]
    public void FullSpectrumQuietDarkAndShort()
    {
        QualityResult Check(float[] s, bool lossless = false) => SpectralQuality.Evaluate(QualityReader.Spectrum(s, Rate), lossless, 320);
        Assert.Equal(new QualityResult(QualityVerdict.Genuine), Check(Signal(21_900)));
        Assert.Equal(new QualityResult(QualityVerdict.Genuine), Check(Signal(21_900), lossless: true));
        Assert.Equal(QualityVerdict.Suspicious, Check(Signal(19_900), lossless: true).Verdict); // «FLAC» из MP3 320
        Assert.Equal(QualityVerdict.Unknown, Check(Signal(21_000, level: 0.001f)).Verdict);
        Assert.Equal(QualityVerdict.Unknown, Check(Signal(6_000)).Verdict);
        Assert.Equal(QualityVerdict.Unknown, Check(Signal(21_000, seconds: 0.5)).Verdict);
        Assert.Equal(QualityVerdict.Unknown, Check([]).Verdict);
        var broken = Signal(16_000);
        broken[50_000] = float.NaN; // один испорченный отсчёт не портит всё среднее
        Assert.Equal(16_000, Check(broken).CutoffHz!.Value, 100.0);
        Assert.All(Compute(broken).Values, v => Assert.True(float.IsFinite(v)));
    }

    /// <summary>Настоящие MP3 (LAME): честный 320 и 320, сделанный из 128. На Mac — полный срез 20,3 и 17,1 кГц.</summary>
    [Fact]
    public void RealMp3Upconvert()
    {
        var fake = QualityReader.Check(Fixture("quality", "320-from-128.mp3"), null, null, 4, false, 320);
        Assert.Equal(QualityVerdict.Suspicious, fake.Verdict);
        Assert.Equal(128, fake.EstimatedKbps);
        Assert.InRange(fake.CutoffHz!.Value, 16_800, 17_199);
        var honest = QualityReader.Check(Fixture("quality", "320.mp3"), null, null, 4, false, 320);
        Assert.Equal(QualityVerdict.Genuine, honest.Verdict);
        Assert.Equal(320, honest.EstimatedKbps);
    }

    [Fact]
    public void ChecksFilesAtTheirNativeRate()
    {
        var fake = QualityReader.Check(WriteWav("cut.wav", Signal(16_000)), null, null, 4, true, null);
        Assert.Equal(new QualityResult(QualityVerdict.Suspicious, 16_000, 128), fake);
        // 48 кГц: звук до 23,9 кГц виден весь, пересчёта в 44,1 нет.
        var full = QualityReader.Check(WriteWav("full48.wav", Signal(23_900, rate: 48_000), 48_000), null, null, 4, true, null);
        Assert.Equal(QualityVerdict.Genuine, full.Verdict);
        Assert.True(full.CutoffHz is null or > 22_000, $"{full.CutoffHz}");
        var bad = Path.Combine(_dir, "bad.mp3");
        File.WriteAllText(bad, "not audio at all");
        Assert.ThrowsAny<Exception>(() => QualityReader.Check(bad, null, null, 4, false, 320));
    }

    // ── Отрывки ───────────────────────────────────────────────────────────────

    /// <summary>Левый канал — время/100, правый — то же + 0,2: по отсчёту видно, откуда он.</summary>
    private static ArraySource Ramp(double seconds, int rate = 8_000)
    {
        var data = new float[(int)(seconds * rate) * 2];
        for (var i = 0; i < data.Length / 2; i++) { data[i * 2] = (float)((double)i / rate / 100); data[i * 2 + 1] = data[i * 2] + 0.2f; }
        return new ArraySource(data, 2, rate);
    }

    [Fact]
    public void ReadsSixSegmentsInMono()
    {
        var samples = QualityReader.ReadSegments(Ramp(60));
        Assert.Equal(6 * 6 * 8_000, samples.Length);
        var plan = SpectralQuality.SegmentPlan(60);
        for (var i = 0; i < plan.Count; i++) Assert.Equal(plan[i].Start / 100 + 0.1, samples[i * 48_000], 0.001);
        Assert.Equal(30 * 8_000, QualityReader.ReadSegments(Ramp(30)).Length); // короткий — целиком
        Assert.ThrowsAny<InvalidDataException>(() => QualityReader.ReadSegments(Ramp(0)));
    }

    [Fact]
    public void CueSegmentIsReadFromItsOwnStart()
    {
        var quiet = new float[6 * Rate];
        var path = WriteWav("album.wav", [.. quiet, .. Signal(16_000, 8), .. quiet]);
        using (var source = AudioDecoding.Open(path, 6, 14)) Assert.Equal(8 * Rate, QualityReader.ReadSegments(source).Length);
        Assert.Equal(16_000, QualityReader.Check(path, 6, 14, 8, true, null).CutoffHz);

        var part = Spectrogram.Compute(path, 6, 14, 8);
        Assert.Equal(8, part.Duration, 0.05);
        Assert.True(part.Level(0, part.RowOfFrequency(5_000)) > -80, "первый столбец — уже звук отрезка");
        var whole = Spectrogram.Compute(path);
        Assert.Equal(20, whole.Duration, 0.05);
        Assert.Equal(Spectrogram.FloorDb, whole.Level(0, whole.RowOfFrequency(5_000)));
    }

    /// <summary>Многочасовой источник без хранения звука: считает отданные кадры и самый дальний переход.</summary>
    private sealed class LongSource(double hours, bool knowsLength = true) : IFrameSource
    {
        public long Delivered, Position;
        public double LongestSeek;
        public Action? OnRead;
        private readonly long _frames = (long)(hours * 3600 * 8_000);
        public int Channels => 1;
        public int SampleRate => 8_000;
        public long LengthFrames => knowsLength ? _frames : 0;
        public int Read(Span<float> d)
        {
            OnRead?.Invoke();
            var n = (int)Math.Min(d.Length, _frames - Position);
            for (var i = 0; i < n; i++) d[i] = ((Position + i) * 7919 % 2001 / 1000f - 1) * 0.2f;
            Position += n;
            Delivered += n;
            return n;
        }
        public void Seek(long frame) { LongestSeek = Math.Max(LongestSeek, (frame - Position) / 8_000.0); Position = frame; }
        public void Dispose() { }
    }

    [Fact]
    public void LongMixReadsOnlySegmentsAndCanBeCancelled()
    {
        var source = new LongSource(5);
        Assert.Equal(36 * 8_000, QualityReader.ReadSegments(source).Length);
        Assert.Equal(36 * 8_000, source.Delivered);
        Assert.True(source.LongestSeek <= 300, "переходы — шагами, между ними проверяется отмена");

        using var cts = new CancellationTokenSource();
        var cancelled = new LongSource(5) { OnRead = cts.Cancel };
        Assert.ThrowsAny<OperationCanceledException>(() => QualityReader.ReadSegments(cancelled, ct: cts.Token));
        Assert.True(cancelled.Delivered <= 65_536);
    }

    /// <summary>
    /// У M4A, OGG переход — это чтение всего пропущенного: «Остановить» действует внутри него, а не после 5 минут звука
    /// (W10 №15). То же — у трека CUE, чей отрезок далеко в образе.
    /// </summary>
    [Fact]
    public void LongSeekInsideADecoderIsCancelled()
    {
        using var cts = new CancellationTokenSource();
        var decoder = new LongSource(5) { OnRead = cts.Cancel };
        using var source = new AudioDecoding.AccurateSeekSource(() => decoder);
        Assert.ThrowsAny<OperationCanceledException>(() => QualityReader.ReadSegments(source, ct: cts.Token));
        Assert.Equal(16_384, decoder.Delivered); // один кусок

        var path = WriteWav("образ.wav", Signal(16_000, 4));
        Assert.ThrowsAny<OperationCanceledException>(() => AudioDecoding.Open(path, 2, 3, cts.Token));
        File.Delete(path); // файл закрыт и после остановки
    }

    // ── Спектрограмма ─────────────────────────────────────────────────────────

    [Fact]
    public void SpectrogramShowsTheCutoffAndAgreesWithTheCheck()
    {
        var samples = Signal(16_000, 12);
        var s = Compute(samples);
        Assert.Equal(512, s.Rows);
        Assert.Equal((samples.Length - 4096) / 2048 + 1, s.Columns); // короткий трек: столбец на кадр
        Assert.Equal(s.Columns * s.Rows, s.Values.Length);
        Assert.Equal(12, s.Duration, 0.05);
        Assert.False(s.IsCapped);
        var body = s.MeanLevel(2_000, 15_000);
        var above = s.MeanLevel(17_500, 21_500);
        Assert.True(body > -90 && above < -100 && body - above > 25, $"{body} / {above}");
        // Средний спектр накоплен потоком — тот же, что по всем отсчётам сразу.
        var reference = QualityReader.Spectrum(samples, Rate);
        Assert.Equal(reference.LoudFrames, s.Spectrum.LoudFrames);
        Assert.Equal(reference.Levels, s.Spectrum.Levels);
    }

    [Fact]
    public void FullScaleSineIsZeroDb()
    {
        var sine = new float[Rate];
        var hz = 93 * (double)Rate / 4096; // ровно в полосу БПФ
        for (var i = 0; i < sine.Length; i++) sine[i] = (float)Math.Sin(2 * Math.PI * hz * i / Rate);
        // Строка — среднее мощности 4 полос; у окна Ханна синус занимает три: 1 + ¼ + ¼.
        var s = Compute(sine);
        Assert.Equal(10 * Math.Log10(1.5 / 4), s.Level(3, s.RowOfFrequency(hz)), 0.5);
    }

    [Fact]
    public void LongFileIsCappedAndProgressReachesTheEnd()
    {
        var progress = new List<double>();
        var source = new LongSource(6);
        var s = Spectrogram.Compute(source, progress: progress.Add);
        Assert.True(s.IsCapped);
        Assert.Equal(900, s.Duration, 0.01);
        Assert.Equal(900 * 8_000, source.Delivered); // дальше предела не читается
        Assert.Equal(900, s.Columns);
        Assert.Equal(900 * 512, s.Values.Length); // картинка — одного размера при любой длине
        Assert.Equal(1, progress[^1], 6);
        Assert.InRange(progress.Count, 50, 101);
        Assert.Equal(progress.Order(), progress);
    }

    [Fact]
    public void UnknownLengthUsesLibraryDurationAndDropsEmptyColumns()
    {
        // Декодер длину не знает, медиатека — знает.
        var known = Spectrogram.Compute(new LongSource(0.01, knowsLength: false), duration: 36);
        Assert.Equal(36, known.Duration, 0.01);
        // Медиатека ошиблась вдвое: пустого места в конце картинки нет.
        var wrong = Spectrogram.Compute(new LongSource(0.01, knowsLength: false), duration: 72);
        Assert.Equal(36, wrong.Duration, 1.0);
        Assert.True(wrong.Level(wrong.Columns - 1, 100) > -100);
        var nothing = Spectrogram.Compute(new LongSource(0.01, knowsLength: false));
        Assert.Equal(36, nothing.Duration, 1.0);
        Assert.False(nothing.IsCapped);
    }

    private sealed class Cut : IFrameSource
    {
        private int _position;
        public int Channels => 1;
        public int SampleRate => 8_000;
        public long LengthFrames => 80_000; // заявлено 10 с, есть 2
        public int Read(Span<float> d) { var n = Math.Min(d.Length, 16_000 - _position); d[..n].Fill(0.1f); _position += n; return n; }
        public void Seek(long frame) { }
        public void Dispose() { }
    }

    [Fact]
    public void CancelledTruncatedAndTiny()
    {
        using var cts = new CancellationTokenSource();
        var source = new LongSource(1) { OnRead = cts.Cancel };
        Assert.ThrowsAny<OperationCanceledException>(() => Spectrogram.Compute(source, ct: cts.Token));
        Assert.Equal(65_536, source.Delivered);
        Assert.Throws<AudioAnalyzer.TruncatedException>(() => Spectrogram.Compute(new Cut()));
        var tiny = Compute(Enumerable.Repeat(0.1f, 1_000).ToArray()); // короче одного кадра
        Assert.True(tiny.IsEmpty);
        Assert.Empty(tiny.Pixels());
        Assert.Equal(QualityVerdict.Unknown, SpectralQuality.Evaluate(tiny.Spectrum, false, 320).Verdict);
        Assert.ThrowsAny<InvalidDataException>(() => Compute([]));
    }

    [Fact]
    public void PixelsAreBgraWithHighFrequenciesOnTop()
    {
        var s = Compute(Signal(16_000));
        var pixels = s.Pixels();
        Assert.Equal(s.Columns * s.Rows * 4, pixels.Length);
        (int B, int G, int R, int A) At(int x, int y) { var i = (y * s.Columns + x) * 4; return (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]); }
        var top = At(s.Columns / 2, 2);
        Assert.True(top.B + top.G + top.R < 15 && top.A == 255, $"{top}");
        var row = s.RowOfFrequency(3_000);
        var low = At(s.Columns / 2, s.Rows - 1 - row);
        Assert.True(low.B + low.G + low.R > 120, $"{low}");
        Assert.Equal(256, Spectrogram.Palette.Length);
        Assert.Equal(((byte)0, (byte)0, (byte)0), Spectrogram.Palette[0]);
        Assert.Equal(((byte)255, (byte)255, (byte)255), Spectrogram.Palette[255]);
        Assert.Equal((byte)0, Spectrogram.Palette[46].R);  // тёмно-синий
        Assert.InRange(Spectrogram.Palette[46].B, 120, 135);
    }
}

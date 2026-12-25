using Donskikh.Audio;

namespace Donskikh.Audio.Tests;

/// <summary>Синус в памяти — источник для проверки деки без файлов и без звуковой карты.</summary>
internal sealed class SineSource(int sampleRate, int channels, double frequency, double seconds, float amplitude = 0.5f,
    long phaseFrames = 0) : IFrameSource
{
    private long _frame;
    public int Channels => channels;
    public int SampleRate => sampleRate;
    public long LengthFrames { get; } = (long)(sampleRate * seconds);

    public int Read(Span<float> destination)
    {
        var n = (int)Math.Min(destination.Length / channels, LengthFrames - _frame);
        for (var i = 0; i < n; i++)
        {
            var v = amplitude * (float)Math.Sin(2 * Math.PI * frequency * (_frame + i + phaseFrames) / sampleRate);
            for (var c = 0; c < channels; c++) destination[i * channels + c] = v;
        }
        _frame += Math.Max(0, n);
        return Math.Max(0, n);
    }

    public void Seek(long frame) => _frame = Math.Clamp(frame, 0, LengthFrames);
    public void Dispose() { }
}

internal sealed class ArrayReader(float[] data, int channels) : IFrameReader
{
    private int _pos;
    public int Read(Span<float> destination)
    {
        var n = Math.Min(destination.Length, data.Length - _pos) / channels * channels;
        data.AsSpan(_pos, n).CopyTo(destination);
        _pos += n;
        return n / channels;
    }
}

public class ResamplerTests
{
    private static float[] Sine(int rate, double freq, int frames, double phaseFrames = 0) =>
        Enumerable.Range(0, frames).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * freq * (i + phaseFrames) / rate))).ToArray();

    [Fact]
    public void SameRateIsBitExact()
    {
        var input = Sine(44100, 1000, 10000);
        var r = new SincResampler(1) { Step = 1.0 };
        var output = new float[10000];
        var got = r.Render(output, 10000, new ArrayReader(input, 1), sourceEnded: true);
        Assert.Equal(10000, got);
        Assert.Equal(input, output);
    }

    [Theory]
    [InlineData(44100, 48000)]
    [InlineData(48000, 44100)]
    [InlineData(96000, 48000)]
    [InlineData(22050, 48000)]
    public void SineSurvivesRateConversion(int from, int to)
    {
        const double freq = 1000;
        var input = Sine(from, freq, from); // 1 с
        var r = new SincResampler(1) { Step = (double)from / to };
        var output = new float[to];
        var got = r.Render(output, to, new ArrayReader(input, 1), sourceEnded: true);
        Assert.True(got >= to - 2, $"выдано {got} из {to}");

        // Сравниваем середину (без краёв фильтра) с идеальным синусом в новой частоте.
        double err = 0, sig = 0;
        for (var i = 200; i < got - 200; i++)
        {
            var ideal = 0.5 * Math.Sin(2 * Math.PI * freq * i / to);
            err += (output[i] - ideal) * (output[i] - ideal);
            sig += ideal * ideal;
        }
        var db = 10 * Math.Log10(err / sig);
        Assert.True(db < -90, $"ошибка {db:F1} дБ");
    }

    [Fact]
    public void DownsamplingRemovesFrequenciesAboveNewNyquist()
    {
        // 30 кГц в 96 кГц → 48 кГц: должно исчезнуть, а не отразиться в 18 кГц.
        var input = Sine(96000, 30000, 96000);
        var r = new SincResampler(1) { Step = 2.0 };
        var output = new float[48000];
        var got = r.Render(output, 48000, new ArrayReader(input, 1), sourceEnded: true);
        var rms = Math.Sqrt(output.Skip(200).Take(got - 400).Average(v => (double)v * v));
        Assert.True(20 * Math.Log10(rms / (0.5 / Math.Sqrt(2))) < -60, $"остаток {rms}");
    }

    [Fact]
    public void ReportsSourcePositionAndDrains()
    {
        var input = Sine(44100, 440, 44100);
        var r = new SincResampler(1) { Step = 44100.0 / 48000 };
        var output = new float[60000];
        var got = r.Render(output, 60000, new ArrayReader(input, 1), sourceEnded: true);
        Assert.True(r.Drained);
        Assert.InRange(got, 47990, 48010);
    }
}

public class DeckTests
{
    private const int Rate = 48000;

    private static float[] RenderSeconds(Deck deck, double seconds, int block = 480)
    {
        var total = (int)(seconds * Rate);
        var result = new float[total * 2];
        var buf = new float[block * 2];
        for (var done = 0; done < total; done += block)
        {
            var n = Math.Min(block, total - done);
            deck.Render(buf.AsSpan(0, n * 2), 2, Rate);
            buf.AsSpan(0, n * 2).CopyTo(result.AsSpan(done * 2));
        }
        return result;
    }

    /// <summary>Дека читает файл заранее в своём потоке — даём ему заполнить кольцо.</summary>
    private static void WaitPrefetch() => Thread.Sleep(100);

    private static double MaxJump(float[] stereo)
    {
        double max = 0;
        for (var i = 2; i < stereo.Length; i += 2) max = Math.Max(max, Math.Abs(stereo[i] - stereo[i - 2]));
        return max;
    }

    [Fact]
    public void PlaysAndAdvancesPosition()
    {
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        deck.Load(new SineSource(44100, 2, 440, 5));
        WaitPrefetch();
        deck.Play();
        var audio = RenderSeconds(deck, 1.0);
        Assert.InRange(deck.Position.TotalSeconds, 0.99, 1.01);
        var rms = Math.Sqrt(audio.Skip(Rate).Average(v => (double)v * v));
        Assert.InRange(rms, 0.30, 0.40); // 0,5/√2 ≈ 0,354
    }

    [Fact]
    public void PauseFadesOutWithoutClick()
    {
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        deck.Load(new SineSource(48000, 2, 100, 5, amplitude: 0.9f));
        WaitPrefetch();
        deck.Play();
        RenderSeconds(deck, 0.2);
        deck.Pause();
        var tail = RenderSeconds(deck, 0.1);
        // Синус 100 Гц без затухания меняется за кадр не больше чем на 0,9·2π·100/48000 ≈ 0,0118.
        Assert.True(MaxJump(tail) < 0.02, $"скачок {MaxJump(tail)}");
        var after = tail.Skip((int)(0.035 * Rate) * 2).ToArray();
        Assert.All(after, v => Assert.Equal(0f, v));
        Assert.Equal(DeckState.Paused, deck.State);
    }

    [Fact]
    public void DeckIsSilentOnlyAfterFadeEnds()
    {
        // Выход во время игры (Mac 1.1.9): устройство закрывается только когда дека затихла.
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        Assert.True(deck.IsSilent);
        deck.Load(new SineSource(48000, 2, 100, 5, amplitude: 0.9f));
        WaitPrefetch();
        deck.Play();
        RenderSeconds(deck, 0.1);
        Assert.False(deck.IsSilent);
        deck.Pause();
        Assert.False(deck.IsSilent); // затухание ещё не прозвучало
        RenderSeconds(deck, 0.05);
        Assert.True(deck.IsSilent);
    }

    [Fact]
    public void SeekWhilePlayingIsSmoothAndLandsOnTarget()
    {
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        deck.Load(new SineSource(48000, 2, 100, 10, amplitude: 0.9f));
        WaitPrefetch();
        deck.Play();
        RenderSeconds(deck, 0.2);
        deck.Seek(TimeSpan.FromSeconds(5));
        Assert.Equal(5.0, deck.Position.TotalSeconds, 3);
        var audio = RenderSeconds(deck, 0.05);   // затухание и переход
        WaitPrefetch();
        audio = [.. audio, .. RenderSeconds(deck, 0.3)];
        Assert.True(MaxJump(audio) < 0.02, $"скачок {MaxJump(audio)}");
        Assert.InRange(deck.Position.TotalSeconds, 5.2, 5.36);
    }

    [Fact]
    public void EndRaisesEventOnce()
    {
        using var deck = new Deck(prefetch: false);
        var ended = 0;
        using var signal = new ManualResetEventSlim();
        deck.Ended += () => { Interlocked.Increment(ref ended); signal.Set(); };
        deck.Load(new SineSource(44100, 1, 440, 0.5));
        WaitPrefetch();
        deck.Play();
        RenderSeconds(deck, 1.0);
        Assert.True(signal.Wait(5000), $"нет сигнала конца; состояние {deck.State}, позиция {deck.Position.TotalSeconds:F3} с");
        RenderSeconds(deck, 0.2);
        Thread.Sleep(50);
        Assert.Equal(1, ended);
        Assert.Equal(DeckState.Ended, deck.State);
    }

    [Fact]
    public void VolumeIsSquared()
    {
        using var deck = new Deck(prefetch: false) { Volume = 0.5f };
        deck.Load(new SineSource(48000, 2, 440, 3));
        WaitPrefetch();
        deck.Play();
        var audio = RenderSeconds(deck, 1.0);
        var rms = Math.Sqrt(audio.Skip(Rate / 2).Average(v => (double)v * v));
        Assert.InRange(rms, 0.354 * 0.25 * 0.97, 0.354 * 0.25 * 1.03);
    }
}

public class DecodingTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Theory]
    [InlineData("tone.mp3")]
    [InlineData("tone.flac")]
    [InlineData("tone.wav")]
    [InlineData("tone.aiff")]
    [InlineData("tone.aac")]
    [InlineData("tone-aac.m4a")]
    [InlineData("tone-alac.m4a")]
    public void FfmpegDecodesEveryFormat(string file)
    {
        using var source = AudioDecoding.Open(Fixture(file));
        Assert.Equal(44100, source.SampleRate);
        Assert.Equal(2, source.Channels);
        var buf = new float[8192 * 2];
        long frames = 0;
        double sum = 0;
        int n;
        while ((n = source.Read(buf)) > 0)
        {
            frames += n;
            for (var i = 0; i < n * 2; i++) sum += buf[i] * buf[i];
        }
        // Файлы — 1 с. У AAC FFmpeg пока не обрезает служебную тишину кодера (до ~45 мс) —
        // для бесшовного перехода это решается на этапе 2 (gapless).
        Assert.InRange(frames / 44100.0, 0.999, 1.05);
        Assert.True(Math.Sqrt(sum / (frames * 2)) > 0.05);
    }

    [Fact]
    public void DeckPlaysRealFileToTheEnd()
    {
        // С чтением заранее в своём потоке, как в программе: «звуковая карта» просит по 10 мс,
        // не быстрее реального времени — на медленном компьютере тест ждёт, а не падает.
        using var deck = new Deck();
        using var signal = new ManualResetEventSlim();
        deck.Ended += signal.Set;
        deck.Load(AudioDecoding.Open(Fixture("tone.flac")));
        deck.Play();
        var buf = new float[480 * 2];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!signal.IsSet && watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            deck.Render(buf, 2, 48000);
            Thread.Sleep(5);
        }
        Assert.True(signal.Wait(2000), "трек не доиграл");
        Assert.InRange(deck.Position.TotalSeconds, 0.99, 1.01);
    }
}

/// <summary>Переходы без пауз (gapless): склейка двух частей одного синуса должна дать тот же синус.</summary>
public class GaplessTests
{
    private static (float[] Audio, List<(object? Tag, int Frame)> Started, bool Ended) Run(Deck deck, int outRate, int totalFrames)
    {
        var started = new List<(object?, int)>();
        var ended = false;
        var rendered = 0;
        deck.TrackStarted += tag => started.Add((tag, rendered));
        deck.Ended += () => ended = true;
        var audio = new float[totalFrames * 2];
        var buf = new float[256 * 2];
        while (rendered < totalFrames)
        {
            var n = Math.Min(256, totalFrames - rendered);
            deck.Render(buf.AsSpan(0, n * 2), 2, outRate);
            buf.AsSpan(0, n * 2).CopyTo(audio.AsSpan(rendered * 2));
            rendered += n;
        }
        return (audio, started, ended);
    }

    [Fact]
    public void SameRateJoinIsBitExact()
    {
        const int rate = 48000, a = 30_000, b = 20_000;
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        deck.Load(new SineSource(rate, 2, 441, a / (double)rate), "A");
        deck.QueueNext(new SineSource(rate, 2, 441, b / (double)rate, phaseFrames: a), "B");
        deck.Play();
        var (audio, started, ended) = Run(deck, rate, a + b + 2000);
        for (var i = 0; i < a + b; i++)
        {
            var expected = 0.5f * (float)Math.Sin(2 * Math.PI * 441 * i / rate);
            Assert.True(Math.Abs(audio[i * 2] - expected) < 1e-6, $"кадр {i}: {audio[i * 2]} вместо {expected}");
        }
        Assert.All(audio.Skip((a + b) * 2), v => Assert.Equal(0f, v)); // после конца — тишина, без лишнего
        var start = Assert.Single(started);
        Assert.Equal("B", start.Tag);
        Assert.InRange(start.Frame, a - 256, a + 256); // в том куске, где стык
        Assert.True(ended);
    }

    [Fact]
    public void ResampledJoinHasNoGapOrClick()
    {
        const int src = 44100, a = 44100, b = 22050;
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        deck.Load(new SineSource(src, 2, 1000, a / (double)src), "A");
        deck.QueueNext(new SineSource(src, 2, 1000, b / (double)src, phaseFrames: a), "B");
        deck.Play();
        var outFrames = (int)((a + b) * 48000.0 / src);
        var (audio, started, _) = Run(deck, 48000, outFrames);
        double err = 0, sig = 0;
        for (var i = 200; i < outFrames - 200; i++)
        {
            var ideal = 0.5 * Math.Sin(2 * Math.PI * 1000 * i / 48000.0);
            err += Math.Pow(audio[i * 2] - ideal, 2);
            sig += ideal * ideal;
        }
        Assert.True(10 * Math.Log10(err / sig) < -80, $"ошибка на стыке {10 * Math.Log10(err / sig):F1} дБ");
        Assert.Single(started);
    }

    [Fact]
    public void DifferentRatesStillPlayNextTrack()
    {
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        deck.Load(new SineSource(44100, 2, 440, 0.5), "A");
        deck.QueueNext(new SineSource(48000, 1, 440, 0.5), "B");
        deck.Play();
        var (_, started, ended) = Run(deck, 48000, 60_000);
        Assert.Equal("B", Assert.Single(started).Tag);
        Assert.True(ended);
        Assert.Equal("B", deck.CurrentTag);
    }

    [Fact]
    public void PositionRestartsForNextTrack()
    {
        using var deck = new Deck(prefetch: false);
        deck.Load(new SineSource(48000, 2, 440, 1.0), "A");
        deck.QueueNext(new SineSource(48000, 2, 440, 2.0), "B");
        deck.Play();
        Run(deck, 48000, 48000 + 24000);
        Assert.Equal("B", deck.CurrentTag);
        Assert.InRange(deck.Position.TotalSeconds, 0.49, 0.51);
        Assert.Equal(2.0, deck.Duration.TotalSeconds, 3);
    }

    [Fact]
    public void ClearedNextEndsNormally()
    {
        using var deck = new Deck(prefetch: false);
        deck.Load(new SineSource(48000, 2, 440, 0.3), "A");
        deck.QueueNext(new SineSource(48000, 2, 440, 0.3), "B");
        deck.ClearNext();
        deck.Play();
        var (_, started, ended) = Run(deck, 48000, 20_000);
        Assert.Empty(started);
        Assert.True(ended);
    }

    [Fact]
    public void JoinWithPrefetchThreadsIsGapless()
    {
        // Как в программе: оба трека читаются заранее в своих потоках.
        const int rate = 48000, a = 24_000, b = 24_000;
        using var deck = new Deck { Volume = 1f };
        deck.Load(new SineSource(rate, 2, 300, a / (double)rate), "A");
        deck.QueueNext(new SineSource(rate, 2, 300, b / (double)rate, phaseFrames: a), "B");
        Thread.Sleep(150);
        deck.Play();
        var audio = new List<float>();
        var buf = new float[480 * 2];
        // Без ограничения по времени: на загруженной машине важна склейка, а не скорость. Блок 10 мс — с паузой 10 мс
        // (как настоящий вывод): раньше 2 мс — впятеро быстрее звука, и под нагрузкой стенда чтение заранее не успевало
        // (сбой на кадре 8176 посреди первого трека, 08.12) — это недобор, а не склейка.
        while (audio.Count < (a + b) * 2)
        {
            deck.Render(buf, 2, rate);
            audio.AddRange(buf);
            Thread.Sleep(10);
        }
        for (var i = 0; i < a + b; i++)
        {
            var expected = 0.5f * (float)Math.Sin(2 * Math.PI * 300 * i / rate);
            Assert.True(Math.Abs(audio[i * 2] - expected) < 1e-6, $"кадр {i}");
        }
    }

    [Fact]
    public void M4aEncoderPaddingIsTrimmed()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone-aac.m4a");
        using var source = AudioDecoding.Open(path);
        var buf = new float[8192 * 2];
        long frames = 0;
        int n;
        while ((n = source.Read(buf)) > 0) frames += n;
        Assert.Equal(44100, frames); // 1 с ровно, без 956 кадров тишины кодировщика
        Assert.Equal(44100, source.LengthFrames);
    }
}

/// <summary>Волна — как на Mac: RMS по отрезкам, нормирована, обрезанный файл — ошибка, кэш по файлу.</summary>
public class WaveformTests
{
    private sealed class HalfLoud(int frames) : IFrameSource
    {
        private long _f;
        public int Channels => 2;
        public int SampleRate => 48000;
        public long LengthFrames => frames;
        public int Read(Span<float> d)
        {
            var n = (int)Math.Min(d.Length / 2, frames - _f);
            for (var i = 0; i < n; i++)
            {
                var v = _f + i < frames / 2 ? 0f : 0.8f * (float)Math.Sin((_f + i) * 0.05);
                d[i * 2] = v; d[i * 2 + 1] = v;
            }
            _f += n;
            return n;
        }
        public void Seek(long frame) => _f = frame;
        public void Dispose() { }
    }

    private sealed class Truncated : IFrameSource
    {
        private long _f;
        public int Channels => 1;
        public int SampleRate => 48000;
        public long LengthFrames => 480_000; // заявлено 10 с
        public int Read(Span<float> d) { var n = (int)Math.Min(d.Length, 48_000 - _f); d[..n].Fill(0.3f); _f += n; return n; }
        public void Seek(long frame) => _f = frame;
        public void Dispose() { }
    }

    [Fact]
    public void SilenceAndLoudHalvesAreVisible()
    {
        var w = WaveformAnalyzer.Analyze(new HalfLoud(200_000), 100);
        Assert.Equal(100, w.Levels.Length);
        Assert.All(w.Levels.Take(49), v => Assert.Equal(0f, v));
        Assert.All(w.Levels.Skip(51), v => Assert.InRange(v, 0.9f, 1f));
        Assert.Equal(1f, w.Levels.Max());
        var small = w.Resampled(10);
        Assert.Equal(10, small.Length);
        Assert.Equal(0f, small[0]);
        Assert.Equal(1f, small[9], 2);
    }

    [Fact]
    public void TruncatedFileIsAnErrorNotASilentWave()
    {
        Assert.Throws<WaveformAnalyzer.TruncatedFileException>(() => WaveformAnalyzer.Analyze(new Truncated()));
    }

    [Fact]
    public void CacheStoresOnDiskAndNoticesChangedFile()
    {
        var dir = Directory.CreateTempSubdirectory("donskikh-wave-").FullName;
        try
        {
            var file = Path.Combine(dir, "t.flac");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.flac"), file);
            var cacheDir = Path.Combine(dir, "Waveforms");
            var first = new WaveformCache(cacheDir).Get(file);
            Assert.Equal(1000, first.Levels.Length);
            Assert.True(first.Resampled(50).All(v => v > 0.9f), "тон 1 с — ровная волна");
            Assert.Single(Directory.GetFiles(cacheDir, "*.wf"));
            Assert.True(new WaveformCache(cacheDir).IsCached(file));
            Assert.Equal(first.Levels, new WaveformCache(cacheDir).Get(file).Levels);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5));
            Assert.False(new WaveformCache(cacheDir).IsCached(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

public class CueSegmentTests
{
    [Fact]
    public void CueSegmentsPlayBackToBackExactlyLikeTheWholeImage()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.wav");
        var whole = new List<float>();
        using (var src = AudioDecoding.Open(path))
        {
            var b = new float[4096 * 2];
            int n;
            while ((n = src.Read(b)) > 0) whole.AddRange(b.AsSpan(0, n * 2).ToArray());
        }
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        deck.Load(AudioDecoding.Open(path, 0, 0.4), 1);
        deck.QueueNext(AudioDecoding.Open(path, 0.4, 0.8), 2);
        var started = new List<object?>();
        deck.TrackStarted += t =>
        {
            started.Add(t);
            if (t is 2) deck.QueueNext(AudioDecoding.Open(path, 0.8, null), 3);
        };
        deck.Play();
        var output = new float[(whole.Count / 2 / 256 + 10) * 256 * 2];
        var buf = new float[256 * 2];
        for (var done = 0; done < output.Length / 2; done += 256)
        {
            deck.Render(buf, 2, 44100);
            buf.CopyTo(output.AsSpan(done * 2));
        }
        Assert.Equal([2, 3], started.Cast<int>());
        for (var i = 0; i < whole.Count; i++)
            Assert.True(Math.Abs(output[i] - whole[i]) < 1e-6, $"отсчёт {i}");
        Assert.All(output.Skip(whole.Count), v => Assert.Equal(0f, v));
        using var mid = AudioDecoding.Open(path, 0.4, 0.8);
        Assert.Equal(17640, mid.LengthFrames);
    }
}

public class SeekAccuracyTests
{
    private static float[] ReadAll(IFrameSource s)
    {
        var all = new List<float>();
        var b = new float[4096 * s.Channels];
        int n;
        while ((n = s.Read(b)) > 0) all.AddRange(b.AsSpan(0, n * s.Channels).ToArray());
        return all.ToArray();
    }

    [Theory]
    [InlineData("tone.mp3")]
    [InlineData("tone.flac")]
    [InlineData("tone.wav")]
    [InlineData("tone.aiff")]
    [InlineData("tone.aac")]
    [InlineData("tone-aac.m4a")]
    [InlineData("tone-alac.m4a")]
    public void SeekLandsOnTheExactFrame(string file)
    {
        // Перемотка FFmpeg в SoundFlow ошибалась на блок (4096 кадров у WAV): метки, петли и сведение
        // требуют точности до кадра. После перехода звук должен совпадать с чтением подряд.
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", file);
        using var whole = AudioDecoding.Open(path);
        var ch = whole.Channels;
        var reference = ReadAll(whole);
        foreach (var target in new long[] { 0, 1234, 22050, 40000, 10 })
        {
            using var s = AudioDecoding.Open(path);
            s.Read(new float[300 * ch]); // сначала немного почитать — переход и вперёд, и назад
            s.Seek(target);
            var got = new float[256 * ch];
            var n = s.Read(got);
            Assert.True(n > 0, $"{file}: после перехода на {target} ничего не прочитано");
            for (var i = 0; i < n * ch; i++)
                Assert.True(Math.Abs(got[i] - reference[target * ch + i]) < 1e-5,
                    $"{file}: переход на {target}: отсчёт {i} = {got[i]}, ожидалось {reference[target * ch + i]}");
        }
    }

    [Fact]
    public void AiffVariantsAreRead()
    {
        // 24 бита big-endian и AIFC «sowt» (16 бит little-endian) — как пишут DJ-программы.
        var dir = Directory.CreateTempSubdirectory("donskikh-aiff-").FullName;
        try
        {
            foreach (var (name, aifc, bits, little) in new[] { ("a24.aiff", false, 24, false), ("sowt.aifc", true, 16, true) })
            {
                var path = Path.Combine(dir, name);
                WriteAiff(path, aifc, bits, little, 1000);
                using var s = AudioDecoding.Open(path);
                Assert.IsType<AiffSource>(s);
                Assert.Equal(44100, s.SampleRate);
                Assert.Equal(1000, s.LengthFrames);
                s.Seek(500);
                var b = new float[2];
                s.Read(b);
                Assert.Equal(500 / 2000f, b[0], 3); // значение = номер кадра / 2000
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void WriteAiff(string path, bool aifc, int bits, bool little, int frames)
    {
        using var w = new BinaryWriter(File.Create(path));
        void BE32(uint v) { w.Write((byte)(v >> 24)); w.Write((byte)(v >> 16)); w.Write((byte)(v >> 8)); w.Write((byte)v); }
        void BE16(int v) { w.Write((byte)(v >> 8)); w.Write((byte)v); }
        var bytes = bits / 8;
        var commSize = aifc ? 24u : 18u;
        w.Write("FORM"u8); BE32(4 + 8 + commSize + 8 + 8 + (uint)(frames * 2 * bytes)); w.Write(aifc ? "AIFC"u8 : "AIFF"u8);
        w.Write("COMM"u8); BE32(commSize); BE16(2); BE32((uint)frames); BE16(bits);
        w.Write(new byte[] { 0x40, 0x0E, 0xAC, 0x44, 0, 0, 0, 0, 0, 0 }); // 44100 в 80-битном формате
        if (aifc) { w.Write(little ? "sowt"u8 : "NONE"u8); w.Write((byte)0); w.Write((byte)0); }
        w.Write("SSND"u8); BE32(8 + (uint)(frames * 2 * bytes)); BE32(0); BE32(0);
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < 2; c++)
            {
                var v = (int)Math.Round(i / 2000.0 * (1 << (bits - 1)));
                var b = new byte[bytes];
                for (var k = 0; k < bytes; k++) b[little ? k : bytes - 1 - k] = (byte)(v >> (8 * k));
                w.Write(b);
            }
    }
}

public class LoudnessTests
{
    [Fact]
    public void EbuReferenceSineMeasuresMinus23Lufs()
    {
        // EBU Tech 3341: стереосинус 1 кГц с пиком −23 dBFS = −23,0 LUFS (±0,1).
        var amp = (float)Math.Pow(10, -23 / 20.0);
        var m = LoudnessMeter.Measure(new SineSource(48000, 2, 1000, 20, amp));
        Assert.InRange(m.IntegratedLufs!.Value, -23.1, -22.9);
        Assert.Equal(amp, m.SamplePeak, 3);
        Assert.Equal(5.0, LoudnessMeter.ReplayGainFor(-23), 6); // −18 − (−23)
        var m44 = LoudnessMeter.Measure(new SineSource(44100, 2, 1000, 20, amp));
        Assert.InRange(m44.IntegratedLufs!.Value, -23.1, -22.9);
    }

    [Fact]
    public void SilenceHasNoLoudnessAndGatingIgnoresQuietParts()
    {
        Assert.Null(LoudnessMeter.Measure(new SineSource(48000, 2, 1000, 5, 0f)).IntegratedLufs);
        // Тихий хвост (−80 dBFS) ниже абсолютного порога — на громкость не влияет.
        var loud = new LoudnessMeter(48000, 2);
        var buf = new float[48000 * 2];
        var amp = (float)Math.Pow(10, -23 / 20.0);
        for (var i = 0; i < 48000; i++) buf[i * 2] = buf[i * 2 + 1] = amp * (float)Math.Sin(2 * Math.PI * 1000 * i / 48000);
        for (var s = 0; s < 10; s++) loud.Process(buf);
        var quiet = buf.Select(v => v * 0.0001f).ToArray();
        for (var s = 0; s < 10; s++) loud.Process(quiet);
        Assert.InRange(loud.Finish().IntegratedLufs!.Value, -23.1, -22.9);
    }

    [Fact]
    public void CalculatorGivesTrackAndAlbumGain()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.flac");
        var r = ReplayGainCalculator.Calculate([
            new(1, path, null, null, "Альбом"), new(2, path, 0, 0.5, "Альбом"), new(3, path + ".нет", null, null, null),
        ]);
        Assert.NotNull(r[0].TrackGain);
        Assert.Equal(r[0].TrackGain!.Value, r[1].TrackGain!.Value, 1);   // тот же тон
        Assert.Equal(r[0].TrackGain!.Value, r[0].AlbumGain!.Value, 1);
        Assert.NotNull(r[2].Error);
        Assert.Null(r[2].TrackGain);
    }
}

public class EqualizerTests
{
    private static double GainDb(EqualizerSettings settings, double freq)
    {
        var eq = new EqualizerProcessor();
        eq.Apply(settings, 48000);
        var n = 48000;
        var buf = new float[n * 2];
        for (var i = 0; i < n; i++) buf[i * 2] = buf[i * 2 + 1] = 0.1f * (float)Math.Sin(2 * Math.PI * freq * i / 48000);
        eq.Process(buf, 2);
        double rms = 0;
        for (var i = n / 2; i < n; i++) rms += buf[i * 2] * buf[i * 2];
        rms = Math.Sqrt(rms / (n / 2));
        return 20 * Math.Log10(rms / (0.1 / Math.Sqrt(2)));
    }

    private static EqualizerSettings Sliders(Func<int, float> f, bool protect = false) =>
        new() { IsEnabled = true, PreventsClipping = protect, Gains = Enumerable.Range(0, 30).Select(f).ToArray() };

    [Fact]
    public void FlatOrDisabledDoesNothing()
    {
        Assert.Equal(0, GainDb(new EqualizerSettings { IsEnabled = false, Gains = Enumerable.Repeat(12f, 30).ToArray() }, 1000), 3);
        Assert.Equal(0, GainDb(Sliders(_ => 0), 1000), 3);
    }

    [Fact]
    public void SliderShowsWhatYouHearAtItsFrequency()
    {
        var i1k = Array.IndexOf(EqualizerDesign.Frequencies, 1000f);
        Assert.InRange(GainDb(Sliders(i => i == i1k ? 6 : 0), 1000), 5.8, 6.2);
        // Все полосы +6: соседние фильтры перекрываются, но компенсация держит ровно +6 (а не +8…+10).
        var all = Sliders(_ => 6);
        foreach (var f in new double[] { 100, 1000, 5000 }) Assert.InRange(GainDb(all, f), 5.4, 6.6);
        var design = EqualizerDesign.FilterGains(all.Gains);
        Assert.True(design.Max() < 6, "фильтры слабее ползунков — компенсация перекрытия");
    }

    [Fact]
    public void ClippingProtectionLowersOverallLevel()
    {
        var boosted = Sliders(_ => 6, protect: true);
        Assert.InRange(GainDb(boosted, 1000), -0.7, 0.7); // +6 АЧХ, −6 общий уровень
        Assert.InRange(boosted.EffectiveGlobalGain(), -7, -5.5);
        var cut = Sliders(_ => -6, protect: true);
        Assert.Equal(0, cut.EffectiveGlobalGain()); // понижение не требует запаса
    }

    [Fact]
    public void PresetsSettingsAndLabelsMatchMac()
    {
        Assert.Equal(14, EqualizerPreset.BuiltIn.Count);
        Assert.All(EqualizerPreset.BuiltIn, p => Assert.Equal(30, p.Gains.Length));
        var bass = EqualizerPreset.BuiltIn.Single(p => p.Id == "bass");
        Assert.True(bass.Gains[1] > 7 && bass.Gains[29] == 0); // подъём на 31 Гц, верх не тронут
        // Старые настройки Mac (10 полос) переносятся на 30.
        var legacy = EqualizerSettings.FromJson("""{"isEnabled":true,"preamp":-2,"gains":[6,5.5,4.5,2.5,1,0,0,0,0,0],"preventsClipping":true,"presetID":"bass"}""");
        Assert.Equal(30, legacy.Gains.Length);
        Assert.Equal(bass.Gains, legacy.Gains);
        Assert.Equal(-2, legacy.Preamp);
        Assert.Equal(["25", "31", "1к", "1,2к", "12к", "20к"], new[] { 25f, 31.5f, 1000, 1250, 12500, 20000 }.Select(EqualizerDesign.Label));
        var json = new EqualizerSettings { IsEnabled = true, Gains = Enumerable.Repeat(3f, 30).ToArray() }.ToJson();
        Assert.Equal(3f, EqualizerSettings.FromJson(json).Gains[7]);
    }
}

public class DeckGainTests
{
    private static float[] Render(Deck deck, int frames)
    {
        var all = new float[frames * 2];
        var buf = new float[480 * 2];
        for (var done = 0; done < frames; done += 480)
        {
            deck.Render(buf, 2, 48000);
            buf.AsSpan(0, Math.Min(480, frames - done) * 2).CopyTo(all.AsSpan(done * 2));
        }
        return all;
    }

    private static double Rms(float[] a, int from, int to) => Math.Sqrt(a.Skip(from * 2).Take((to - from) * 2).Average(v => (double)v * v));

    [Fact]
    public void ReplayGainChangesTrackLevelAndSwitchesSmoothlyAtJoin()
    {
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        deck.Load(new SineSource(48000, 2, 200, 1, 0.5f), "A", gainDb: -6.0206);   // ×0,5
        deck.QueueNext(new SineSource(48000, 2, 200, 1, 0.5f, phaseFrames: 48000), "B", gainDb: 0);
        deck.Play();
        var audio = Render(deck, 96000);
        Assert.InRange(Rms(audio, 1000, 40000), 0.175, 0.179);   // 0,5/√2 × 0,5
        Assert.InRange(Rms(audio, 60000, 95000), 0.35, 0.357);   // второй трек — без понижения
        double jump = 0;
        for (var i = 2; i < audio.Length; i += 2) jump = Math.Max(jump, Math.Abs(audio[i] - audio[i - 2]));
        Assert.True(jump < 0.02, $"скачок на стыке {jump}");     // смена громкости — плавно
        var (rmsL, rmsR, peakL, _) = deck.Levels;
        Assert.InRange(peakL, 0.45f, 0.51f);
        Assert.InRange(rmsL, 0.3f, 0.37f);
        Assert.Equal(rmsL, rmsR, 3);
    }

    [Fact]
    public void EqualizerRunsInsideDeck()
    {
        using var deck = new Deck(prefetch: false) { Volume = 1f };
        var i1k = Array.IndexOf(EqualizerDesign.Frequencies, 1000f);
        deck.Equalizer.Apply(new EqualizerSettings { IsEnabled = true, PreventsClipping = false, Gains = Enumerable.Range(0, 30).Select(i => i == i1k ? -12f : 0f).ToArray() }, 48000);
        deck.Load(new SineSource(48000, 2, 1000, 2, 0.5f));
        deck.Play();
        var audio = Render(deck, 48000);
        var db = 20 * Math.Log10(Rms(audio, 24000, 47000) / (0.5 / Math.Sqrt(2)));
        Assert.InRange(db, -12.4, -11.6);
    }
}

public class SilenceTests
{
    private sealed class Padded(double silenceBefore, double sound, double silenceAfter) : IFrameSource
    {
        private long _f;
        public int Channels => 2;
        public int SampleRate => 48000;
        public long LengthFrames => (long)((silenceBefore + sound + silenceAfter) * 48000);
        public int Read(Span<float> d)
        {
            var n = (int)Math.Min(d.Length / 2, LengthFrames - _f);
            for (var i = 0; i < n; i++)
            {
                var t = (_f + i) / 48000.0;
                var v = t >= silenceBefore && t < silenceBefore + sound ? 0.3f * (float)Math.Sin(2 * Math.PI * 440 * t) : 0.0001f;
                d[i * 2] = d[i * 2 + 1] = v;
            }
            _f += n;
            return n;
        }
        public void Seek(long frame) => _f = frame;
        public void Dispose() { }
    }

    [Fact]
    public void FindsSoundBetweenSilences()
    {
        var b = SilenceDetector.Find(new Padded(1.5, 3, 2))!;
        Assert.InRange(b.Start, 1.49, 1.51);
        Assert.InRange(b.End, 4.49, 4.51);
        Assert.Equal(6.5, b.Duration, 2);
        Assert.Null(SilenceDetector.Find(new Padded(1, 0, 1)));
    }
}

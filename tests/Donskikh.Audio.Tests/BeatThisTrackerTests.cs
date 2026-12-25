using Donskikh.Audio.Analysis;

namespace Donskikh.Audio.Tests;

/// <summary>
/// Beat This! на Windows (перенос Mac 1.1.14): спектрограмма и ответы модели сверяются с кодом авторов (PyTorch,
/// эталон в Fixtures/beat_this), доли и смесь с нашим темпом — на щелчках 124 BPM.
/// </summary>
public class BeatThisTrackerTests
{
    private static float[] Floats(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "beat_this", name));
        var result = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
        return result;
    }

    [Fact]
    public void LogMelMatchesAuthorsTorchaudio()
    {
        var spect = BeatThisTracker.LogMel(Floats("sig.f32"));
        var reference = Floats("spec_ref.f32");
        Assert.Equal(reference.Length, spect.Length);
        var max = reference.Zip(spect, (a, b) => Math.Abs(a - b)).Max();
        Assert.True(max < 2e-4, $"наибольшее расхождение спектрограммы {max}");      // на Mac — до 2e-4
    }

    /// <summary>Нарезка и ответы — как у Mac: эталон совпадает с моделью Core ML Mac-версии до 8,3e-5 (Fixtures/beat_this/README.md).</summary>
    [Fact]
    public void ModelLogitsMatchMacChunking()
    {
        Assert.True(BeatThisTracker.IsAvailable, "модель models/BeatThisSmall.onnx рядом с программой");
        var spect = Floats("spec_ref.f32");
        var (beat, downbeat) = BeatThisTracker.Predict(spect, spect.Length / BeatThisTracker.Mels);
        var maxBeat = Floats("beat_mac.f32").Zip(beat, (a, b) => Math.Abs(a - b)).Max();
        var maxDown = Floats("down_mac.f32").Zip(downbeat, (a, b) => Math.Abs(a - b)).Max();
        Assert.True(maxBeat < 2e-4 && maxDown < 2e-4, $"логиты: доли {maxBeat}, первые доли {maxDown}");
    }

    /// <summary>0.19.10: память модели отдаётся после анализа и во время ожидания; следующий анализ загружает её снова и отвечает так же.</summary>
    [Fact]
    public void ReleasedModelLoadsAgainWithTheSameAnswer()
    {
        Assert.True(BeatThisTracker.IsAvailable, "модель models/BeatThisSmall.onnx рядом с программой");
        var spect = Floats("spec_ref.f32");
        var first = BeatThisTracker.Predict(spect, spect.Length / BeatThisTracker.Mels);
        BeatThisTracker.Release();
        BeatThisTracker.Release(); // повторно — не ошибка
        Assert.Equal(first.Beat, BeatThisTracker.Predict(spect, spect.Length / BeatThisTracker.Mels).Beat);
    }

    [Theory]
    [InlineData(8, 6, false)]   // ноутбук тестера
    [InlineData(16, 3, false)]  // память заняли другие
    [InlineData(16, 8, true)]
    public void FastModeNeedsPlentyOfMemory(int totalGb, int freeGb, bool fast) =>
        Assert.Equal(fast, BeatThisTracker.HasPlentyOfMemory(new Donskikh.Core.MemoryState((long)totalGb << 30, (long)freeGb << 30, 0)));

    /// <summary>Модель освобождают, пока другой поток считает: ни падения, ни другого ответа.</summary>
    [Fact]
    public async Task ReleaseWhilePredictingIsSafe()
    {
        var spect = Floats("spec_ref.f32");
        var frames = spect.Length / BeatThisTracker.Mels;
        var expected = BeatThisTracker.Predict(spect, frames).Beat;
        var work = Task.Run(() => Enumerable.Range(0, 4).Select(_ => BeatThisTracker.Predict(spect, frames).Beat).ToList());
        while (!work.IsCompleted) { BeatThisTracker.Release(); await Task.Delay(5); }
        Assert.All(await work, b => Assert.Equal(expected, b));
    }

    [Fact]
    public void TracksClicksAndHybridKeepsTempoAndPhase()
    {
        var result = BeatThisTracker.Track(Floats("sig.f32"));
        var period = 60 / 124.0;
        Assert.InRange(result.Beats.Count, 20, 26);                                  // 12 с × 124 BPM ≈ 24 доли
        var intervals = result.Beats.Skip(1).Zip(result.Beats, (a, b) => a - b).Order().ToList();
        Assert.InRange(intervals[intervals.Count / 2], period - 0.03, period + 0.03);
        Assert.All(result.Downbeats, d => Assert.Contains(d, result.Beats));          // первые доли — на долях
        var mixed = BeatThisTracker.Hybrid(result, 124, AudioAnalyzer.TempoMin, AudioAnalyzer.TempoMax, 0);
        Assert.NotNull(mixed);
        Assert.InRange(mixed.Value.Bpm, 123.4, 124.6);
        var phase = mixed.Value.Offset % period;
        Assert.True(Math.Min(phase, period - phase) < 0.03, $"сетка сдвинута на {phase:0.000} с");
    }

    [Fact]
    public void PeaksMergeNeighboursAndSnapGoesToNearestBeat()
    {
        float[] logits = [-5, 1, 3, 3, 1, -5, -5, -5, -5, 2, -1, -5];
        Assert.Equal([2.5 / 50, 9 / 50.0], BeatThisTracker.Peaks(logits));          // плато 2–3 — один пик в среднем
        Assert.Equal([1.0, 3.0], BeatThisTracker.Snap([1.04, 2.9, 3.1], [0.5, 1.0, 1.5, 3.0]));
        Assert.Null(BeatThisTracker.Hybrid(new BeatThisTracker.Result([1, 2, 3], []), 120, 70, 180, 0)); // мало долей
    }

    [Fact]
    public void AnalyzerUsesModelAndFallsBackWithoutIt()
    {
        var samples = AudioAnalyzerTests.SynthTrack(126, 0.31, seconds: 40);
        var with = AudioAnalyzer.Analyze(samples, AudioAnalyzer.AnalysisRate);
        Assert.InRange(with.Bpm!.Value, 125.5, 126.5);
        var saved = BeatThisTracker.ModelPathOverride;
        try
        {
            BeatThisTracker.ModelPathOverride = Path.Combine(Path.GetTempPath(), "нет-такой-модели.onnx");
            var without = AudioAnalyzer.Analyze(samples, AudioAnalyzer.AnalysisRate);   // без модели — прежний анализ
            Assert.InRange(without.Bpm!.Value, 125.5, 126.5);
        }
        finally { BeatThisTracker.ModelPathOverride = saved; }
    }

    /// <summary>Mac 1.1.18: наш темп быстрее в 4/3 раза (120 вместо 90) — берётся темп долей.</summary>
    [Theory]
    [InlineData(90, 120, 90)]
    [InlineData(102, 136, 102)]
    [InlineData(120, 120, 120)]
    [InlineData(100, 150, 100)] // полуторная — как раньше
    public void HybridFixesFourThirds(double model, double ours, double expected)
    {
        var beats = Enumerable.Range(0, 200).Select(i => 0.3 + i * 60 / model).ToList();
        Assert.Equal(expected, BeatThisTracker.Hybrid(new BeatThisTracker.Result(beats, []), ours, 70, 180, 0)!.Value.Bpm, 0.05);
    }

    /// <summary>Mac 1.1.18: целый темп — только если доли ложатся не хуже; первая доля такта не сбивается.</summary>
    [Fact]
    public void TempoIsRoundedOnlyWhenBeatsAgree()
    {
        static List<double> Beats(double bpm) => Enumerable.Range(0, 400).Select(i => 0.5 + i * 60 / bpm).ToList();
        var exact = BeatThisTracker.RoundedTempo(127.97, 0.5, Beats(128), 0);
        Assert.Equal(128, exact.Bpm);
        Assert.Equal(0.5, exact.Offset, 0.01);
        Assert.Equal(127.5, BeatThisTracker.RoundedTempo(127.52, 0.5, Beats(127.5), 0).Bpm);
        Assert.Equal(127.7, BeatThisTracker.RoundedTempo(127.7, 0.5, Beats(127.7), 0).Bpm);
        Assert.Equal((127.97, 0.5), BeatThisTracker.RoundedTempo(127.97, 0.5, [1, 2, 3], 0));
    }
}

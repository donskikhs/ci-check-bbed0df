using Donskikh.Core;
using Donskikh.Core.Sound;

namespace Donskikh.Audio.Analysis;

/// <summary>
/// Проверка качества файла — перенос <c>SpectralQuality+Reading.swift</c>: не весь трек, а 6 отрывков по 6 с из середины
/// (<see cref="SpectralQuality.SegmentPlan"/>), моно, на родной частоте файла (иначе срез выше 22 кГц у 48/96 кГц не
/// увидеть). Отрывки склеиваются подряд: спектр — среднее по кадрам, стыки на нём не сказываются.
/// </summary>
public static class QualityReader
{
    private const int Chunk = 16_384;

    internal static InvalidDataException Unreadable() => new(Localizer.T("звук файла не декодируется."));

    /// <param name="duration">Длина трека из медиатеки — если декодер её не знает.</param>
    public static QualityResult Check(string path, double? start, double? end, double duration, bool lossless, int? declaredKbps, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var source = AudioDecoding.Open(path, start, end, ct);
        var (samples, count) = Read(source, duration, ct);
        return SpectralQuality.Evaluate(Spectrum(samples.AsSpan(0, count), source.SampleRate, ct), lossless, declaredKbps);
    }

    /// <summary>Средний спектр громких кадров готовых отсчётов (моно, родная частота).</summary>
    public static QualitySpectrum Spectrum(ReadOnlySpan<float> samples, double sampleRate, CancellationToken ct = default)
    {
        var frames = new SpectrumFrames(sampleRate);
        for (var at = 0; at + SpectrumFrames.Size <= samples.Length; at += SpectrumFrames.Hop)
        {
            ct.ThrowIfCancellationRequested();
            frames.Add(samples.Slice(at, SpectrumFrames.Size), onlyLoud: true);
        }
        return frames.Spectrum();
    }

    public static float[] ReadSegments(IFrameSource source, double duration = 0, CancellationToken ct = default)
    {
        var (samples, count) = Read(source, duration, ct);
        return count == samples.Length ? samples : samples[..count];
    }

    /// <summary>Отрывки подряд в одном массиве (до 36 с — десятки мегабайт, поэтому без копий) и сколько в нём звука.</summary>
    private static (float[] Samples, int Count) Read(IFrameSource source, double duration, CancellationToken ct)
    {
        double rate = source.SampleRate;
        if (rate <= 0 || source.Channels <= 0) throw Unreadable();
        var plan = SpectralQuality.SegmentPlan(source.LengthFrames > 0 ? source.LengthFrames / rate : duration);
        var output = new float[plan.Sum(p => Frames(p.Length))];
        var count = 0;
        var buffer = new float[Chunk * source.Channels];
        var mono = new float[Chunk];
        long position = 0;
        foreach (var (begin, length) in plan)
        {
            position = SeekTo(source, position, (long)(begin * rate), ct);
            var left = Frames(length);
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                var want = (int)Math.Min(Chunk, left);
                var got = source.Read(buffer.AsSpan(0, want * source.Channels));
                if (got <= 0) break; // конец: длина сжатых файлов бывает оценкой
                SpectrumFrames.MixToMono(buffer, source.Channels, got, mono);
                mono.AsSpan(0, got).CopyTo(output.AsSpan(count));
                count += got;
                position += got;
                left -= got;
            }
        }
        if (count == 0) throw Unreadable();
        return (output, count);

        long Frames(double seconds) => (long)Math.Round(seconds * rate, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Переход вперёд шагами по 5 минут: у M4A, OGG и других форматов FFmpeg он стоит чтения всего пропущенного
    /// (<see cref="AudioDecoding"/>), и на миксе в несколько часов «Остановить» иначе ждало бы конца перехода.
    /// Внутри шага остановку проверяет сам источник.
    /// </summary>
    private static long SeekTo(IFrameSource source, long position, long target, CancellationToken ct)
    {
        while (position < target)
        {
            ct.ThrowIfCancellationRequested();
            position = Math.Min(target, position + 300L * source.SampleRate);
            source.Seek(position, ct);
        }
        return position;
    }
}

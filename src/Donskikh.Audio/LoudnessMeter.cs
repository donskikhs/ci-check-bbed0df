using Donskikh.Core;
namespace Donskikh.Audio;

/// <summary>Результат измерения громкости.</summary>
public sealed record LoudnessMeasurement(double? IntegratedLufs, double SamplePeak, double[] BlockEnergies, double Duration);

/// <summary>
/// Громкость по EBU R128 / ITU-R BS.1770 — перенос <c>LoudnessMeter.swift</c> (как в libebur128): K-фильтр,
/// блоки 400 мс с шагом 100 мс, абсолютный порог −70 LUFS и относительный −10 LU. ReplayGain = −18 LUFS − громкость.
/// </summary>
public sealed class LoudnessMeter
{
    public const double ReferenceLufs = -18.0;
    private const double AbsoluteGate = -70.0;
    private const double RelativeGate = -10.0;

    private struct Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        private double _z1, _z2;
        public double Process(double x)
        {
            var y = b0 * x + _z1;
            _z1 = b1 * x - a1 * y + _z2;
            _z2 = b2 * x - a2 * y;
            return y;
        }
    }

    private readonly double _rate;
    private readonly int _channels;
    private readonly Biquad[] _shelf, _highpass;
    private readonly double[] _weights;
    private readonly int _subBlockLength;
    private readonly double[] _subSums, _totalSquares;
    private readonly List<double> _subEnergies = [];
    private int _subFill;
    private double _peak;
    private long _frames;

    public LoudnessMeter(double sampleRate, int channels)
    {
        _rate = sampleRate;
        _channels = Math.Max(channels, 1);
        var k = Math.Tan(Math.PI * 1681.974450955533 / sampleRate);
        var vh = Math.Pow(10, 3.999843853973347 / 20);
        var vb = Math.Pow(vh, 0.4996667741545416);
        const double q = 0.7071752369554196;
        var a0 = 1 + k / q + k * k;
        var shelf = new Biquad((vh + vb * k / q + k * k) / a0, 2 * (k * k - vh) / a0, (vh - vb * k / q + k * k) / a0,
            2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);
        var hk = Math.Tan(Math.PI * 38.13547087602444 / sampleRate);
        const double hq = 0.5003270373238773;
        var h0 = 1 + hk / hq + hk * hk;
        var high = new Biquad(1, -2, 1, 2 * (hk * hk - 1) / h0, (1 - hk / hq + hk * hk) / h0);
        _shelf = Enumerable.Repeat(shelf, _channels).ToArray();
        _highpass = Enumerable.Repeat(high, _channels).ToArray();
        _weights = Enumerable.Range(0, _channels).Select(c => c < 3 ? 1.0 : 1.41).ToArray();
        _subBlockLength = Math.Max((int)Math.Round(sampleRate * 0.1), 1);
        _subSums = new double[_channels];
        _totalSquares = new double[_channels];
    }

    /// <summary>Кадры, перемежающиеся по каналам.</summary>
    public void Process(ReadOnlySpan<float> interleaved)
    {
        var frames = interleaved.Length / _channels;
        var index = 0;
        while (index < frames)
        {
            var take = Math.Min(_subBlockLength - _subFill, frames - index);
            for (var c = 0; c < _channels; c++)
            {
                double sum = 0;
                for (var f = index; f < index + take; f++)
                {
                    double x = interleaved[f * _channels + c];
                    var m = Math.Abs(x);
                    if (m > _peak) _peak = m;
                    var y = _highpass[c].Process(_shelf[c].Process(x));
                    sum += y * y;
                }
                _subSums[c] += sum;
                _totalSquares[c] += sum;
            }
            _subFill += take;
            index += take;
            _frames += take;
            if (_subFill == _subBlockLength)
            {
                double energy = 0;
                for (var c = 0; c < _channels; c++) { energy += _weights[c] * _subSums[c] / _subBlockLength; _subSums[c] = 0; }
                _subEnergies.Add(energy);
                _subFill = 0;
            }
        }
    }

    public LoudnessMeasurement Finish()
    {
        var blocks = new List<double>();
        if (_subEnergies.Count >= 4)
        {
            for (var s = 0; s + 4 <= _subEnergies.Count; s++)
                blocks.Add((_subEnergies[s] + _subEnergies[s + 1] + _subEnergies[s + 2] + _subEnergies[s + 3]) / 4);
        }
        else if (_frames > 0)
        {
            // Звук короче 400 мс: один блок по всему файлу.
            double energy = 0;
            for (var c = 0; c < _channels; c++) energy += _weights[c] * _totalSquares[c] / _frames;
            blocks.Add(energy);
        }
        return new LoudnessMeasurement(Integrated(blocks), _peak, [.. blocks], _frames / _rate);
    }

    public static double Loudness(double energy) => -0.691 + 10 * Math.Log10(Math.Max(energy, 1e-30));

    public static double? Integrated(IReadOnlyCollection<double> blocks)
    {
        var above = blocks.Where(b => Loudness(b) > AbsoluteGate).ToList();
        if (above.Count == 0) return null;
        var threshold = Loudness(above.Average()) + RelativeGate;
        var gated = above.Where(b => Loudness(b) > threshold).ToList();
        return gated.Count == 0 ? null : Loudness(gated.Average());
    }

    public static double ReplayGainFor(double lufs) => ReferenceLufs - lufs;

    public sealed class SilentException() : Exception(Localizer.T("В файле нет звука — громкость не рассчитать."));

    /// <summary>Измерить файл (или отрезок образа CUE).</summary>
    public static LoudnessMeasurement Measure(string path, double? start = null, double? end = null, CancellationToken ct = default)
    {
        using var source = AudioDecoding.Open(path, start, end, ct);
        return Measure(source, ct);
    }

    public static LoudnessMeasurement Measure(IFrameSource source, CancellationToken ct = default)
    {
        var meter = new LoudnessMeter(source.SampleRate, source.Channels);
        var buffer = new float[65536 * source.Channels];
        int n;
        long read = 0;
        while ((n = source.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            meter.Process(buffer.AsSpan(0, n * source.Channels));
            read += n;
        }
        if (source.LengthFrames > 0 && source.LengthFrames - read > Math.Max(source.SampleRate, source.LengthFrames / 100))
            throw new WaveformAnalyzer.TruncatedFileException($"Прочитано {read} из {source.LengthFrames} кадров — файл оборван");
        return meter.Finish();
    }
}

/// <summary>
/// Расчёт ReplayGain для треков без тегов (как <c>ReplayGainAnalysisService</c> на Mac): по треку — своя громкость,
/// по альбому (одинаковые альбом и исполнитель альбома, от двух треков) — громкость всех блоков альбома вместе.
/// </summary>
public static class ReplayGainCalculator
{
    public sealed record Item(long Id, string Path, double? Start, double? End, string? AlbumKey);
    public sealed record Result(long Id, double? TrackGain, double? TrackPeak, double? AlbumGain, double? AlbumPeak, string? Error);

    public static IReadOnlyList<Result> Calculate(IReadOnlyList<Item> items, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var measured = new Dictionary<long, LoudnessMeasurement>();
        var errors = new Dictionary<long, string>();
        for (var i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[i];
            try
            {
                var m = LoudnessMeter.Measure(item.Path, item.Start, item.End, ct);
                if (m.IntegratedLufs == null) errors[item.Id] = new LoudnessMeter.SilentException().Message;
                else measured[item.Id] = m;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { errors[item.Id] = ex.Message; }
            progress?.Report(i + 1);
        }
        var album = new Dictionary<string, (double? Gain, double Peak)>();
        foreach (var group in items.Where(i => i.AlbumKey != null && measured.ContainsKey(i.Id)).GroupBy(i => i.AlbumKey!))
        {
            var list = group.Select(g => measured[g.Id]).ToList();
            if (list.Count < 2) continue;
            var lufs = LoudnessMeter.Integrated(list.SelectMany(m => m.BlockEnergies).ToList());
            album[group.Key] = (lufs is { } l ? Round(LoudnessMeter.ReplayGainFor(l)) : null, list.Max(m => m.SamplePeak));
        }
        return items.Select(item =>
        {
            if (!measured.TryGetValue(item.Id, out var m)) return new Result(item.Id, null, null, null, null, errors.GetValueOrDefault(item.Id, Localizer.T("нет звука")));
            var a = item.AlbumKey != null && album.TryGetValue(item.AlbumKey, out var av) ? av : ((double?)null, 0.0);
            return new Result(item.Id, Round(LoudnessMeter.ReplayGainFor(m.IntegratedLufs!.Value)), m.SamplePeak,
                a.Item1, a.Item1 != null ? a.Item2 : null, null);
        }).ToList();
    }

    private static double Round(double v) => Math.Round(v, 2);
}

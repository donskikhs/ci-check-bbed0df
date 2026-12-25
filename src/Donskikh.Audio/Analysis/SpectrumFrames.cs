using Donskikh.Core.Sound;

namespace Donskikh.Audio.Analysis;

/// <summary>
/// Кадры спектра для проверки качества и окна «Спектр»: 4096 отсчётов, окно Ханна, шаг 2048; попутно копится средний
/// спектр громких кадров — поэтому срез и итог в окне считаются теми же правилами, что в колонке (как на Mac).
/// </summary>
internal sealed class SpectrumFrames(double sampleRate)
{
    public const int Size = SpectralQuality.FftSize;
    public const int Half = Size / 2;
    public const int Hop = Size / 2;

    private static readonly double[] WindowSquared = Enumerable.Range(0, Size)
        .Select(i => 0.5 * (1 - Math.Cos(2 * Math.PI * i / Size))).Select(w => w * w).ToArray();

    private readonly Fft _fft = new(Size);
    private readonly float[] _magnitudes = new float[Half];
    private readonly double[] _loudSum = new double[Half];
    private int _loudFrames;

    /// <summary>Амплитуды последнего кадра (2·|X[k]|); полоса 0 — постоянная составляющая вместе с частотой Найквиста.</summary>
    public ReadOnlySpan<float> Magnitudes => _magnitudes;

    /// <summary>
    /// Считает кадр; тихий с <paramref name="onlyLoud"/> — пропускается без БПФ. false — спектра нет (пропущен или в нём
    /// испорченные отсчёты: NaN в дробном WAV иначе испортил бы всё среднее).
    /// </summary>
    public bool Add(ReadOnlySpan<float> frame, bool onlyLoud)
    {
        var sum = 0.0;
        for (var i = 0; i < Size; i++) sum += (double)frame[i] * frame[i] * WindowSquared[i];
        if (!double.IsFinite(sum)) return false;
        var rms = Math.Sqrt(sum / Size) / 0.5; // поправка на окно Ханна (среднее 0,5)
        var loud = 20 * Math.Log10(Math.Max(rms, 1e-12)) >= SpectralQuality.LoudFrameDb;
        if (!loud && onlyLoud) return false;
        _fft.Magnitudes(frame, _magnitudes);
        if (!loud) return true;
        for (var i = 0; i < Half; i++) _loudSum[i] += (double)_magnitudes[i] * _magnitudes[i];
        _loudFrames++;
        return true;
    }

    /// <summary>Средний спектр громких кадров по полосам 100 Гц, дБ.</summary>
    public QualitySpectrum Spectrum()
    {
        const double bandHz = SpectralQuality.BandHz;
        var levels = new double[Math.Max(1, (int)(sampleRate / 2 / bandHz))];
        Array.Fill(levels, -160);
        if (_loudFrames > 0)
        {
            var binHz = sampleRate / Size;
            var power = new double[levels.Length];
            var count = new int[levels.Length];
            for (var i = 1; i < Half; i++)
            {
                var band = Math.Min(levels.Length - 1, (int)(i * binHz / bandHz));
                power[band] += _loudSum[i] / _loudFrames;
                count[band]++;
            }
            for (var b = 0; b < levels.Length; b++)
                if (count[b] > 0) levels[b] = 10 * Math.Log10(Math.Max(power[b] / count[b], 1e-16));
        }
        return new QualitySpectrum(sampleRate, bandHz, levels, _loudFrames);
    }

    /// <summary>Среднее каналов первых <paramref name="frames"/> кадров перемежающегося звука.</summary>
    public static void MixToMono(ReadOnlySpan<float> interleaved, int channels, int frames, Span<float> mono)
    {
        for (var i = 0; i < frames; i++)
        {
            var sum = interleaved[i * channels];
            for (var c = 1; c < channels; c++) sum += interleaved[i * channels + c];
            mono[i] = channels > 1 ? sum / channels : sum;
        }
    }
}

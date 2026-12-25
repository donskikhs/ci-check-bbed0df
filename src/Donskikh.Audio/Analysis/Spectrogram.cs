using Donskikh.Core.Sound;

namespace Donskikh.Audio.Analysis;

/// <summary>
/// Спектрограмма трека «как Spek» — перенос <c>Spectrogram.swift</c>: время по горизонтали, частота по вертикали, цвет —
/// уровень. Глазами видно, где кончается спектр: у «320 кбит/с», сделанного из 128, цветная область обрывается на
/// 16–17 кГц. Считается на родной частоте потоком — в памяти только сетка картинки (не больше 900 × 512), сколько бы
/// часов ни длился микс, и не дольше <see cref="MaxSeconds"/> от начала.
/// </summary>
public sealed class Spectrogram
{
    public const int MaxColumns = 900;
    public const int MaxRows = 512;
    public const double MaxSeconds = 15 * 60;
    /// <summary>Нижняя граница шкалы: динамический диапазон картинки — 120 дБ.</summary>
    public const float FloorDb = -120;

    private Spectrogram() { }

    /// <summary>Частота файла, Гц.</summary>
    public double SampleRate { get; private init; }
    public double Nyquist => SampleRate / 2;
    public int Columns { get; private init; }
    /// <summary>Строки частоты от 0 до половины частоты файла, снизу вверх.</summary>
    public int Rows { get; private init; }
    /// <summary>Уровни, дБ полной шкалы (0 — синус полной амплитуды): <c>[столбец * Rows + строка]</c>, строка 0 — 0 Гц.</summary>
    public float[] Values { get; private init; } = [];
    /// <summary>Сколько секунд показано (от начала трека).</summary>
    public double Duration { get; private init; }
    /// <summary>Показан не весь трек: он длиннее предела.</summary>
    public bool IsCapped { get; private init; }
    /// <summary>Средний спектр громких кадров — для среза и итога.</summary>
    public required QualitySpectrum Spectrum { get; init; }
    public bool IsEmpty => Columns == 0 || Rows == 0;

    public float Level(int column, int row) => Values[column * Rows + row];
    public int RowOfFrequency(double hz) => Math.Clamp((int)(hz / Nyquist * Rows), 0, Math.Max(0, Rows - 1));

    /// <summary>Средний уровень в полосе частот, дБ.</summary>
    public double MeanLevel(double fromHz, double toHz)
    {
        if (IsEmpty) return FloorDb;
        int low = RowOfFrequency(fromHz), high = Math.Max(low, RowOfFrequency(toHz));
        var sum = 0.0;
        for (var c = 0; c < Columns; c++) for (var r = low; r <= high; r++) sum += Level(c, r);
        return sum / (Columns * (high - low + 1));
    }

    // ── Расчёт ────────────────────────────────────────────────────────────────

    /// <param name="duration">Длина трека из медиатеки — если декодер её не знает.</param>
    /// <param name="progress">Доля 0…1, не чаще раза на процент, из потока расчёта.</param>
    public static Spectrogram Compute(string path, double? start = null, double? end = null, double duration = 0,
        Action<double>? progress = null, CancellationToken ct = default)
    {
        using var source = AudioDecoding.Open(path, start, end, ct);
        return Compute(source, duration, MaxSeconds, progress, ct);
    }

    public static Spectrogram Compute(IFrameSource source, double duration = 0, double maxSeconds = MaxSeconds,
        Action<double>? progress = null, CancellationToken ct = default)
    {
        double rate = source.SampleRate;
        var channels = source.Channels;
        if (rate <= 0 || channels <= 0) throw QualityReader.Unreadable();
        const int chunk = 65_536;
        var length = source.LengthFrames > 0 ? source.LengthFrames : 0;
        var limit = (long)(maxSeconds * rate);
        var expected = length > 0 ? length : duration > 0 ? (long)(duration * rate) : limit;
        var planned = Math.Min(expected, limit);
        var grid = new Grid(rate, planned);
        var buffer = new float[chunk * channels];
        var mono = new float[chunk];
        long consumed = 0;
        var reported = -1.0;
        while (consumed < limit)
        {
            ct.ThrowIfCancellationRequested();
            var got = source.Read(buffer.AsSpan(0, (int)Math.Min(chunk, limit - consumed) * channels));
            if (got <= 0)
            {
                // Длина сжатых форматов — оценка; недочитано больше секунды и 1 % — чтение оборвалось.
                if (length - consumed > Math.Max(rate, length * 0.01)) throw new AudioAnalyzer.TruncatedException();
                break;
            }
            SpectrumFrames.MixToMono(buffer, channels, got, mono);
            grid.Append(mono.AsSpan(0, got));
            consumed += got;
            var fraction = Math.Min((double)consumed / planned, 1);
            if (progress != null && fraction - reported >= 0.01) progress(reported = fraction);
        }
        ct.ThrowIfCancellationRequested();
        if (consumed == 0) throw QualityReader.Unreadable();
        if (reported < 1) progress?.Invoke(1);
        return grid.Finish(consumed, capped: length > 0 ? length > limit : consumed >= limit);
    }

    /// <summary>Режет поток на кадры, складывает мощность в столбцы картинки; средний спектр копит <see cref="SpectrumFrames"/>.</summary>
    private sealed class Grid
    {
        private const int Size = SpectrumFrames.Size, Half = SpectrumFrames.Half, Hop = SpectrumFrames.Hop;
        private readonly double _rate;
        private readonly long _plannedSamples, _plannedFrames;
        private readonly int _columns;
        private readonly double[] _power;
        private readonly int[] _framesInColumn;
        private readonly SpectrumFrames _frames;
        /// <summary>Хвост потока, ещё не разрезанный на кадры.</summary>
        private readonly float[] _pending = new float[Size];
        private int _pendingCount;
        private long _frameIndex;

        public Grid(double rate, long plannedSamples)
        {
            _rate = rate;
            _plannedSamples = plannedSamples;
            _plannedFrames = plannedSamples >= Size ? (plannedSamples - Size) / Hop + 1 : 0;
            _columns = (int)Math.Min(MaxColumns, _plannedFrames);
            _power = new double[_columns * MaxRows];
            _framesInColumn = new int[_columns];
            _frames = new SpectrumFrames(rate);
        }

        public void Append(ReadOnlySpan<float> samples)
        {
            while (samples.Length > 0)
            {
                var take = Math.Min(Size - _pendingCount, samples.Length);
                samples[..take].CopyTo(_pending.AsSpan(_pendingCount));
                _pendingCount += take;
                samples = samples[take..];
                if (_pendingCount < Size) return;
                AddFrame();
                _pending.AsSpan(Hop).CopyTo(_pending);
                _pendingCount = Size - Hop;
            }
        }

        private void AddFrame()
        {
            var index = _frameIndex++;
            if (!_frames.Add(_pending, onlyLoud: false) || _columns == 0) return;
            // Если длина файла была оценкой и кадров больше — они в последнем столбце.
            var column = (int)Math.Min(_columns - 1, index * _columns / _plannedFrames);
            var magnitudes = _frames.Magnitudes;
            const int binsInRow = Half / MaxRows;
            for (var bin = 1; bin < Half; bin++)
                _power[column * MaxRows + bin / binsInRow] += (double)magnitudes[bin] * magnitudes[bin];
            _framesInColumn[column]++;
        }

        public Spectrogram Finish(long consumed, bool capped)
        {
            // Длина была оценкой и кадров вышло меньше: пустые столбцы в конце убираются, пропуски — копией соседа.
            var used = _columns;
            while (used > 0 && _framesInColumn[used - 1] == 0) used--;
            // 0 дБ — синус полной амплитуды: |X| = A·n/2 (окно Ханна — сумма n/2, множитель 2 — как у vDSP).
            var reference = 20 * Math.Log10(Size / 2.0);
            var values = new float[used * MaxRows];
            Array.Fill(values, FloorDb);
            const int binsInRow = Half / MaxRows;
            var previous = -1;
            for (var c = 0; c < used; c++)
            {
                if (_framesInColumn[c] > 0) previous = c;
                if (previous < 0) continue;
                for (var r = 0; r < MaxRows; r++)
                {
                    var power = _power[previous * MaxRows + r] / _framesInColumn[previous] / binsInRow;
                    values[c * MaxRows + r] = (float)Math.Max(10 * Math.Log10(Math.Max(power, 1e-30)) - reference, FloorDb);
                }
            }
            var shown = used == _columns ? consumed : (double)_plannedSamples * used / Math.Max(_columns, 1);
            return new Spectrogram
            {
                SampleRate = _rate, Columns = used, Rows = used > 0 ? MaxRows : 0, Values = values,
                Duration = shown / _rate, IsCapped = capped, Spectrum = _frames.Spectrum(),
            };
        }
    }

    // ── Картинка ──────────────────────────────────────────────────────────────

    /// <summary>Точки <c>Columns × Rows</c> в порядке BGRA, верх — высокие частоты; шкала от −120 до 0 дБ.</summary>
    public byte[] Pixels()
    {
        var pixels = new byte[Columns * Rows * 4];
        for (var c = 0; c < Columns; c++)
        {
            for (var r = 0; r < Rows; r++)
            {
                var t = Math.Clamp((Level(c, r) - FloorDb) / -FloorDb, 0, 1);
                var (red, green, blue) = Palette[(int)MathF.Round(t * (Palette.Length - 1))];
                var at = ((Rows - 1 - r) * Columns + c) * 4;
                pixels[at] = blue;
                pixels[at + 1] = green;
                pixels[at + 2] = red;
                pixels[at + 3] = 255;
            }
        }
        return pixels;
    }

    /// <summary>Опорные цвета шкалы, как у Spek и на Mac: чёрный, синий, фиолетовый, пурпурный, красный, оранжевый, жёлтый, белый.</summary>
    private static readonly (float At, float R, float G, float B)[] ColorStops =
    [
        (0.00f, 0.00f, 0.00f, 0.00f), (0.18f, 0.00f, 0.00f, 0.50f), (0.32f, 0.25f, 0.00f, 0.62f), (0.48f, 0.70f, 0.00f, 0.45f),
        (0.62f, 0.95f, 0.10f, 0.05f), (0.76f, 1.00f, 0.50f, 0.00f), (0.90f, 1.00f, 0.90f, 0.10f), (1.00f, 1.00f, 1.00f, 1.00f),
    ];

    public static readonly (byte R, byte G, byte B)[] Palette = Enumerable.Range(0, 256).Select(index =>
    {
        var t = index / 255f;
        var upper = 1;
        while (upper < ColorStops.Length - 1 && ColorStops[upper].At < t) upper++;
        var (a, b) = (ColorStops[upper - 1], ColorStops[upper]);
        var k = (t - a.At) / (b.At - a.At);
        byte Mix(float x, float y) => (byte)MathF.Round(Math.Clamp(x + (y - x) * k, 0, 1) * 255);
        return (Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
    }).ToArray();
}

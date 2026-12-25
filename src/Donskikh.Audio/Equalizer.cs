using Donskikh.Core;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Donskikh.Audio;

/// <summary>
/// Расчёт графического эквалайзера — перенос <c>EqualizerDesign.swift</c>: 30 полос через 1/3 октавы,
/// компенсация взаимного влияния соседних полос (ползунок = уровень, который реально слышен на центральной
/// частоте), АЧХ и запас от перегрузки. Фильтры — пиковые RBJ, как у AVAudioUnitEQ на Mac.
/// </summary>
public static class EqualizerDesign
{
    public static readonly float[] Frequencies =
    [
        25, 31.5f, 40, 50, 63, 80, 100, 125, 160, 200, 250, 315, 400, 500, 630, 800, 1000, 1250, 1600, 2000,
        2500, 3150, 4000, 5000, 6300, 8000, 10000, 12500, 16000, 20000,
    ];

    /// <summary>Точные центральные частоты: 1000 · 2^(n/3) (на них волнистость меньше).</summary>
    public static readonly double[] CenterFrequencies = Enumerable.Range(0, 30).Select(n => 1000 * Math.Pow(2, (n - 16) / 3.0)).ToArray();

    public const double Bandwidth = 0.4;
    public const double DesignSampleRate = 48000;
    public const double FilterGainLimit = 24;
    public static readonly float[] LegacyFrequencies = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
    public const double LegacyBandwidth = 1.0;

    /// <summary>Коэффициенты пикового фильтра RBJ (полоса задана в октавах, как у AVAudioUnitEQ).</summary>
    public readonly record struct Biquad(double B0, double B1, double B2, double A1, double A2)
    {
        public static Biquad? Peaking(double center, double gain, double bandwidth, double sampleRate)
        {
            if (gain == 0 || center <= 0 || center >= sampleRate / 2) return null;
            var a = Math.Pow(10, gain / 40);
            var w0 = 2 * Math.PI * center / sampleRate;
            var alpha = Math.Sin(w0) * Math.Sinh(Math.Log(2) / 2 * bandwidth * w0 / Math.Sin(w0));
            var cos = Math.Cos(w0);
            var a0 = 1 + alpha / a;
            return new Biquad((1 + alpha * a) / a0, -2 * cos / a0, (1 - alpha * a) / a0, -2 * cos / a0, (1 - alpha / a) / a0);
        }

        public double Power(double c1, double s1, double c2, double s2)
        {
            var nr = B0 + B1 * c1 + B2 * c2;
            var ni = -(B1 * s1 + B2 * s2);
            var dr = 1 + A1 * c1 + A2 * c2;
            var di = -(A1 * s1 + A2 * s2);
            return (nr * nr + ni * ni) / (dr * dr + di * di);
        }
    }

    public sealed class FilterBank
    {
        private readonly Biquad[] _filters;
        private readonly double _rate;

        public FilterBank(IReadOnlyList<float> gains, IReadOnlyList<double>? centers = null, double bandwidth = Bandwidth, double sampleRate = DesignSampleRate)
        {
            centers ??= CenterFrequencies;
            _rate = sampleRate;
            _filters = centers.Zip(gains).Select(p => float.IsFinite(p.Second) ? Biquad.Peaking(p.First, p.Second, bandwidth, sampleRate) : null)
                .OfType<Biquad>().ToArray();
        }

        public double ResponseDb(double frequency)
        {
            if (_filters.Length == 0 || frequency <= 0 || frequency >= _rate / 2) return 0;
            var w = 2 * Math.PI * frequency / _rate;
            double c1 = Math.Cos(w), s1 = Math.Sin(w), c2 = Math.Cos(2 * w), s2 = Math.Sin(2 * w);
            var product = 1.0;
            foreach (var f in _filters) product *= f.Power(c1, s1, c2, s2);
            return 10 * Math.Log10(Math.Max(product, 1e-30));
        }
    }

    public static double PeakingGainDb(double frequency, double center, double gain, double bandwidth, double sampleRate)
    {
        if (frequency <= 0 || frequency >= sampleRate / 2 || Biquad.Peaking(center, gain, bandwidth, sampleRate) is not { } f) return 0;
        var w = 2 * Math.PI * frequency / sampleRate;
        return 10 * Math.Log10(Math.Max(f.Power(Math.Cos(w), Math.Sin(w), Math.Cos(2 * w), Math.Sin(2 * w)), 1e-30));
    }

    /// <summary>Усиления фильтров, при которых АЧХ на центральных частотах равна значениям ползунков.</summary>
    public static float[] FilterGains(IReadOnlyList<float> sliders)
    {
        var n = Frequencies.Length;
        var target = Enumerable.Range(0, n).Select(i => i < sliders.Count && float.IsFinite(sliders[i]) ? sliders[i] : 0.0).ToArray();
        if (target.All(t => t == 0)) return new float[n];
        var gains = new double[n];
        for (var iteration = 0; iteration < 4; iteration++)
        {
            var bank = new FilterBank(gains.Select(g => (float)g).ToArray());
            var error = Enumerable.Range(0, n).Select(i => target[i] - bank.ResponseDb(CenterFrequencies[i])).ToArray();
            if (error.All(e => Math.Abs(e) < 0.005)) break;
            var step = Interaction.Value.Solve(error);
            for (var i = 0; i < n; i++) gains[i] = Math.Clamp(gains[i] + step[i], -FilterGainLimit, FilterGainLimit);
        }
        return gains.Select(g => (float)g).ToArray();
    }

    private static readonly Lazy<LuMatrix> Interaction = new(() =>
    {
        var n = Frequencies.Length;
        var m = new double[n, n];
        for (var r = 0; r < n; r++)
            for (var c = 0; c < n; c++)
                m[r, c] = PeakingGainDb(CenterFrequencies[r], CenterFrequencies[c], 6, Bandwidth, DesignSampleRate) / 6;
        return new LuMatrix(m);
    });

    /// <summary>Точки АЧХ 20 Гц – 20 кГц (логарифмическая сетка), без общего усиления.</summary>
    public static (double Frequency, double Gain)[] Curve(IReadOnlyList<float> filterGains, int points = 160)
    {
        var bank = new FilterBank(filterGains);
        return LogGrid(points).Select(f => (f, bank.ResponseDb(f))).ToArray();
    }

    private static double[] LogGrid(int points)
    {
        double lo = Math.Log10(20), hi = Math.Log10(20000);
        return Enumerable.Range(0, points).Select(i => Math.Pow(10, lo + (hi - lo) * i / Math.Max(points - 1, 1))).ToArray();
    }

    /// <summary>Наибольший подъём АЧХ (дБ, ≥ 0) — на столько защита от перегрузки снижает общий уровень.</summary>
    public static double PeakBoostDb(IReadOnlyList<float> filterGains)
    {
        if (!filterGains.Any(g => g > 0)) return 0;
        var bank = new FilterBank(filterGains);
        var grid = LogGrid(240).Concat(CenterFrequencies).Order().ToArray();
        var values = grid.Select(bank.ResponseDb).ToArray();
        var peaks = new List<int>();
        for (var i = 0; i < values.Length; i++)
        {
            var left = i > 0 ? values[i - 1] : double.NegativeInfinity;
            var right = i < values.Length - 1 ? values[i + 1] : double.NegativeInfinity;
            if (values[i] >= left && values[i] >= right) peaks.Add(i);
        }
        var best = Math.Max(values.Max(), 0);
        foreach (var index in peaks.OrderByDescending(i => values[i]).Take(3))
        {
            double lo = Math.Log(grid[Math.Max(index - 1, 0)]), hi = Math.Log(grid[Math.Min(index + 1, grid.Length - 1)]);
            for (var k = 0; k < 40; k++)
            {
                var m1 = lo + (hi - lo) / 3;
                var m2 = hi - (hi - lo) / 3;
                if (bank.ResponseDb(Math.Exp(m1)) < bank.ResponseDb(Math.Exp(m2))) lo = m1; else hi = m2;
            }
            best = Math.Max(best, bank.ResponseDb(Math.Exp((lo + hi) / 2)));
        }
        return best;
    }

    /// <summary>30 ползунков с той же АЧХ, что у прежнего 10-полосного эквалайзера (пресеты и старые настройки Mac).</summary>
    public static float[] MigrateLegacy(IReadOnlyList<float> legacy)
    {
        var bank = new FilterBank(legacy, LegacyFrequencies.Select(f => (double)f).ToArray(), LegacyBandwidth);
        return CenterFrequencies.Select(f => Round01(Clamp((float)bank.ResponseDb(f)))).ToArray();
    }

    internal static float Clamp(float v) => float.IsFinite(v) ? Math.Clamp(v, -12f, 12f) : 0;
    private static float Round01(float v) => MathF.Round(v * 10) / 10;

    /// <summary>Подпись полосы: 25 … 800, 1к, 1,2к … 20к.</summary>
    public static string Label(float frequency)
    {
        if (frequency < 1000) return ((int)frequency).ToString();
        var kilo = frequency / 1000;
        if (kilo == MathF.Round(kilo) || kilo >= 10) return $"{(int)kilo}" + Localizer.T("к");
        return (MathF.Floor(kilo * 10) / 10).ToString("0.0", Localizer.Culture) + Localizer.T("к");
    }

    private sealed class LuMatrix
    {
        private readonly double[,] _lu;
        private readonly int[] _pivots;

        public LuMatrix(double[,] matrix)
        {
            var n = matrix.GetLength(0);
            var a = (double[,])matrix.Clone();
            var pivots = Enumerable.Range(0, n).ToArray();
            for (var col = 0; col < n; col++)
            {
                var pivot = col;
                for (var r = col + 1; r < n; r++) if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col])) pivot = r;
                if (pivot != col)
                {
                    for (var k = 0; k < n; k++) (a[pivot, k], a[col, k]) = (a[col, k], a[pivot, k]);
                    (pivots[pivot], pivots[col]) = (pivots[col], pivots[pivot]);
                }
                var d = a[col, col];
                if (Math.Abs(d) <= 1e-12) continue;
                for (var r = col + 1; r < n; r++)
                {
                    var factor = a[r, col] / d;
                    a[r, col] = factor;
                    for (var k = col + 1; k < n; k++) a[r, k] -= factor * a[col, k];
                }
            }
            _lu = a;
            _pivots = pivots;
        }

        public double[] Solve(double[] b)
        {
            var n = _pivots.Length;
            var y = _pivots.Select(p => b[p]).ToArray();
            for (var r = 0; r < n; r++) for (var k = 0; k < r; k++) y[r] -= _lu[r, k] * y[k];
            for (var r = n - 1; r >= 0; r--)
            {
                for (var k = r + 1; k < n; k++) y[r] -= _lu[r, k] * y[k];
                y[r] = Math.Abs(_lu[r, r]) > 1e-12 ? y[r] / _lu[r, r] : 0;
            }
            return y;
        }
    }
}

/// <summary>Настройки эквалайзера (как <c>EqualizerSettings</c> на Mac).</summary>
public sealed record EqualizerSettings
{
    [JsonPropertyName("isEnabled")] public bool IsEnabled { get; init; }
    [JsonPropertyName("preamp")] public float Preamp { get; init; }
    [JsonPropertyName("gains")] public float[] Gains { get; init; } = new float[30];
    [JsonPropertyName("preventsClipping")] public bool PreventsClipping { get; init; } = true;
    [JsonPropertyName("presetID")] public string? PresetId { get; init; } = "flat";

    public bool IsFlat => Preamp == 0 && Gains.All(g => g == 0);
    public float[] FilterGains() => EqualizerDesign.FilterGains(Gains);

    /// <summary>Общее усиление с защитой от перегрузки: запас — по реальной АЧХ, а не по самому высокому ползунку.</summary>
    public float EffectiveGlobalGain(float[]? filterGains = null)
    {
        var headroom = PreventsClipping ? (float)EqualizerDesign.PeakBoostDb(filterGains ?? FilterGains()) : 0;
        return Math.Clamp(Preamp - headroom, -24, 12);
    }

    public EqualizerSettings Sanitized() => this with { Gains = Normalize(Gains), Preamp = EqualizerDesign.Clamp(Preamp) };

    /// <summary>30 значений: 10 — старая раскладка Mac (перенос по АЧХ), иначе обрезка/дополнение нулями.</summary>
    public static float[] Normalize(IReadOnlyList<float>? gains)
    {
        var cleaned = (gains ?? []).Select(EqualizerDesign.Clamp).ToArray();
        if (cleaned.Length == 10) return EqualizerDesign.MigrateLegacy(cleaned);
        var fixedGains = new float[30];
        Array.Copy(cleaned, fixedGains, Math.Min(30, cleaned.Length));
        return fixedGains;
    }

    public string ToJson() => JsonSerializer.Serialize(this);
    public static EqualizerSettings FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new EqualizerSettings();
        try { return (JsonSerializer.Deserialize<EqualizerSettings>(json) ?? new EqualizerSettings()).Sanitized(); }
        catch (JsonException) { return new EqualizerSettings(); }
    }
}

/// <summary>Пресет эквалайзера: встроенный (как на Mac) или свой.</summary>
public sealed record EqualizerPreset
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("gains")] public float[] Gains { get; init; } = new float[30];
    [JsonPropertyName("preamp")] public float Preamp { get; init; }
    [JsonPropertyName("isBuiltIn")] public bool IsBuiltIn { get; init; }

    public static readonly EqualizerPreset Flat = new() { Id = "flat", Name = "Без изменений", IsBuiltIn = true };

    private static EqualizerPreset Legacy(string id, string name, float[] g) =>
        new() { Id = id, Name = name, Gains = EqualizerDesign.MigrateLegacy(g), IsBuiltIn = true };

    /// <summary>Встроенные пресеты Mac-версии (10 полос перенесены на 30 с той же АЧХ).</summary>
    public static readonly IReadOnlyList<EqualizerPreset> BuiltIn =
    [
        Flat,
        Legacy("bass", "Усиление баса", [6, 5.5f, 4.5f, 2.5f, 1, 0, 0, 0, 0, 0]),
        Legacy("bass-cut", "Меньше баса", [-6, -5, -3.5f, -2, -1, 0, 0, 0, 0, 0]),
        Legacy("treble", "Усиление высоких", [0, 0, 0, 0, 0, 0.5f, 2, 3.5f, 5, 6]),
        Legacy("vocal", "Вокал", [-2, -2, -1, 1, 3, 3.5f, 3, 1.5f, 0, -1]),
        Legacy("dance", "Танцевальная / электроника", [5, 4.5f, 3, 0, -1, -0.5f, 1, 2.5f, 3.5f, 4]),
        Legacy("club", "Клуб", [0, 0, 2, 3, 3, 3, 2, 1, 0, 0]),
        Legacy("pop", "Поп", [-1, 0, 2, 3.5f, 4, 3, 1, 0, -0.5f, -1]),
        Legacy("rock", "Рок", [4.5f, 3.5f, 2, 0.5f, -1, -0.5f, 1.5f, 3, 4, 4.5f]),
        Legacy("hiphop", "Хип-хоп", [5, 4.5f, 2, 3, -1, -1, 1, -0.5f, 2, 3]),
        Legacy("classical", "Классика", [3, 2.5f, 2, 1.5f, -1, -1, 0, 2, 2.5f, 3]),
        Legacy("loudness", "Тихое прослушивание", [6, 4.5f, 2.5f, 0, -1, 0, 0, 1.5f, 3.5f, 4.5f]),
        Legacy("headphones", "Наушники", [3, 2, 1, 0, -1, -0.5f, 1, 2, 1.5f, 1]),
        Legacy("laptop", "Динамики ноутбука", [-4, -3, 0, 2, 3, 2, 1.5f, 2, 3, 2]),
    ];

    public static IReadOnlyList<EqualizerPreset> UserFromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<EqualizerPreset>>(json)?.Select(p => p with { Gains = EqualizerSettings.Normalize(p.Gains), IsBuiltIn = false }).ToList() ?? []; }
        catch (JsonException) { return []; }
    }

    public static string UserToJson(IEnumerable<EqualizerPreset> presets) => JsonSerializer.Serialize(presets.ToList());
}

/// <summary>
/// Эквалайзер в звуковом потоке: 30 пиковых фильтров на канал (прямая форма II, double), общее усиление.
/// Коэффициенты рассчитываются в потоке окна (<see cref="Apply"/>) и подменяются целиком — без блокировки звука.
/// </summary>
public sealed class EqualizerProcessor
{
    private sealed class State(EqualizerDesign.Biquad[] filters, float gain, bool enabled)
    {
        public EqualizerDesign.Biquad[] Filters = filters;
        public float Gain = gain;
        public bool Enabled = enabled;
    }

    private volatile State _state = new([], 1, false);
    private double[] _z = new double[2 * 30 * 2]; // [канал][фильтр][z1,z2]
    private State? _last;
    private int _rate;

    /// <summary>Применить настройки (для частоты вывода <paramref name="sampleRate"/>).</summary>
    public void Apply(EqualizerSettings settings, int sampleRate)
    {
        settings = settings.Sanitized();
        if (!settings.IsEnabled) { _state = new State([], 1, false); return; }
        var gains = settings.FilterGains();
        var filters = EqualizerDesign.CenterFrequencies.Zip(gains)
            .Select(p => EqualizerDesign.Biquad.Peaking(p.First, p.Second, EqualizerDesign.Bandwidth, sampleRate)
                         ?? new EqualizerDesign.Biquad(1, 0, 0, 0, 0))
            .ToArray();
        _rate = sampleRate;
        _state = new State(filters, MathF.Pow(10, settings.EffectiveGlobalGain(gains) / 20), true);
    }

    public bool IsActive => _state.Enabled;

    /// <summary>Обработать стерео/моно кадры на месте. Звуковой поток; без выделения памяти.</summary>
    public void Process(Span<float> interleaved, int channels)
    {
        var s = _state;
        if (!s.Enabled) { _last = s; return; }
        if (!ReferenceEquals(s, _last) && (_last == null || !_last.Enabled)) Array.Clear(_z); // включили — без остатков
        _last = s;
        var filters = s.Filters;
        var n = filters.Length;
        if (_z.Length < channels * n * 2) return;
        var frames = interleaved.Length / channels;
        for (var c = 0; c < channels; c++)
        {
            var zb = c * n * 2;
            for (var i = 0; i < frames; i++)
            {
                double x = interleaved[i * channels + c];
                for (var f = 0; f < n; f++)
                {
                    var q = filters[f];
                    var zi = zb + f * 2;
                    var y = q.B0 * x + _z[zi];
                    _z[zi] = q.B1 * x - q.A1 * y + _z[zi + 1];
                    _z[zi + 1] = q.B2 * x - q.A2 * y;
                    x = y;
                }
                interleaved[i * channels + c] = (float)(x * s.Gain);
            }
        }
        // Защита от «залипших» сверхмалых чисел (замедляют процессор).
        for (var i = 0; i < _z.Length; i++) if (Math.Abs(_z[i]) < 1e-25) _z[i] = 0;
    }

    public int SampleRate => _rate;
}

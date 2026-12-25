using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Donskikh.Core;

namespace Donskikh.Audio.Analysis;

/// <summary>
/// Доли и первые доли такта нейросетью Beat This! (Foscarin, Schlüter, Widmer, ISMIR 2024; CPJKU, JKU Linz; код и веса —
/// MIT) — перенос <c>Core/Audio/BeatThisTracker.swift</c> Mac 1.1.14. Модель та же (small0), переведена в ONNX один раз
/// (<c>scripts/beat_this/export_onnx.py</c>, ответы совпадают с PyTorch до 5e-6), запускается через ONNX Runtime.
/// <para>
/// Вход модели — лог-мел-спектрограмма как в <c>beat_this/preprocessing.py</c>: моно 22 050 Гц, БПФ 1024 с окном Ханна,
/// шаг 441 (50 кадров/с), центрирование с отражением, модуль / √1024, 128 мел-полос Slaney 30–11 000 Гц,
/// <c>log1p(1000·x)</c>. Куски по 1500 кадров с краем 6 («keep_first»). Выход — логиты долей и первых долей; доли —
/// максимумы в окне ±3 кадра выше 0.
/// </para>
/// </summary>
public static class BeatThisTracker
{
    public const double SampleRate = 22_050;
    public const int FftSize = 1_024;
    public const int Hop = 441;
    public const double Fps = 50;
    public const int Mels = 128;
    public const int Chunk = 1_500;
    public const int Border = 6;

    public sealed record Result(IReadOnlyList<double> Beats, IReadOnlyList<double> Downbeats);

    // ── Модель ───────────────────────────────────────────────────────────────

    private static readonly object ModelLock = new();
    private static InferenceSession? _session;
    private static string? _sessionPath;
    private static Exception? _loadFailure;
    private static bool _loadNoted;

    /// <summary>Памяти с запасом: от 12 ГБ всего и от 4 ГБ свободно. Неизвестно (не Windows) — да.</summary>
    internal static bool HasPlentyOfMemory(MemoryState? memory) =>
        memory is not { } m || m.Total >= 12L << 30 && m.Available >= 4L << 30;

    /// <summary>Модель сейчас в памяти.</summary>
    public static bool IsLoaded { get { lock (ModelLock) return _session != null; } }

    /// <summary>
    /// Отдать память модели (анализ закончен или ждёт). Следующий анализ загрузит её снова — это доли секунды. Ждёт, пока
    /// досчитается текущий кусок, поэтому не вызывать из потока окна.
    /// </summary>
    public static void Release()
    {
        lock (ModelLock)
        {
            _session?.Dispose();
            _session = null;
            _sessionPath = null;
        }
    }

    /// <summary>Путь к модели вне программы (тесты и замеры точности).</summary>
    public static string? ModelPathOverride { get; set; }

    /// <summary>Модель рядом с программой: <c>models/BeatThisSmall.onnx</c>.</summary>
    public static string DefaultModelPath => Path.Combine(AppContext.BaseDirectory, "models", "BeatThisSmall.onnx");

    /// <summary>Модель есть и загружается (без файла анализ идёт прежним способом).</summary>
    public static bool IsAvailable
    {
        get
        {
            try { Session(); return true; }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Одна сессия на все задачи анализа; предсказания по очереди (как на Mac). Не загрузилась — в этом запуске анализ
    /// без нейросети, без новых попыток на каждом треке.
    /// </summary>
    private static InferenceSession Session()
    {
        lock (ModelLock)
        {
            var path = ModelPathOverride ?? DefaultModelPath;
            if (_session != null && _sessionPath == path) return _session;
            if (_loadFailure != null && ModelPathOverride == null) throw _loadFailure;
            try
            {
                if (!File.Exists(path)) throw new FileNotFoundException("Нет модели Beat This!", path);
                var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
                // Потоков на модель: два на сильном компьютере, один на слабом (ноутбук на 4 ядра был занят больше чем
                // наполовину, 0.19.6) — плеер не должен отнимать процессор у звука и окна.
                options.IntraOpNumThreads = Environment.ProcessorCount >= 8 ? 2 : 1;
                // Без «прокрутки» в ожидании работы: по умолчанию потоки ONNX крутятся вхолостую и отнимают процессор
                // у окна и звука на слабой или виртуальной машине (W6, 14.12: окно не отвечало во время анализа).
                options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
                options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
                // Память: с заготовленным «шаблоном» и ареной ONNX держал больше 1 ГБ всё время работы плеера — на ноутбуке с 8 ГБ
                // Windows уходила в файл подкачки и звук прерывался (отчёт fdbe48, 24.12). Без арены пик плеера на Windows
                // 593 МБ вместо 919, но анализ на треть дольше: на большом компьютере выгоднее быстрее закончить.
                options.EnableMemoryPattern = false;
                options.EnableCpuMemArena = HasPlentyOfMemory(MemoryState.Read());
                var session = new InferenceSession(path, options);
                _session?.Dispose();
                _session = session;
                _sessionPath = path;
                if (!_loadNoted) AppLog.Info("Beat This!: модель загружена");
                _loadNoted = true;
                return session;
            }
            catch (Exception e)
            {
                // Уже загружалась — значит, не хватило памяти сейчас: следующий трек попробует снова.
                if (ModelPathOverride == null && !_loadNoted) _loadFailure = e;
                throw;
            }
        }
    }

    private static string? _reported;

    /// <summary>
    /// В журнал — причина целиком, со вложенными ошибками, и один раз за запуск: у тестера 16.12 было 40 одинаковых строк
    /// «TypeInitializationException», а настоящая причина (какая библиотека не загрузилась) не записалась.
    /// </summary>
    internal static void ReportFailure(Exception e)
    {
        var text = DescribeFailure(e);
        if (Interlocked.Exchange(ref _reported, text) == text) return;
        AppLog.Warn($"Beat This! не сработал — сетка по нашему анализу ({text})");
    }

    internal static string DescribeFailure(Exception e)
    {
        var parts = new List<string>();
        for (Exception? x = e; x != null && parts.Count < 5; x = x.InnerException) parts.Add($"{x.GetType().Name}: {x.Message}");
        return string.Join(" ← ", parts);
    }

    /// <summary>Доли трека: <paramref name="samples"/> — моно 22 050 Гц (как <c>AudioAnalyzer.ReadMono</c>).</summary>
    public static Result Track(float[] samples, CancellationToken ct = default)
    {
        var spect = LogMel(samples, ct);
        if (spect.Length == 0) return new Result([], []);
        ct.ThrowIfCancellationRequested();
        var (beat, downbeat) = Predict(spect, spect.Length / Mels, ct);
        var beats = Peaks(beat);
        return new Result(beats, Snap(Peaks(downbeat), beats));
    }

    // ── Спектрограмма ────────────────────────────────────────────────────────

    /// <summary>Кадры подряд, по <see cref="Mels"/> значений на кадр (кадр × полоса).</summary>
    public static float[] LogMel(float[] samples, CancellationToken ct = default)
    {
        if (samples.Length == 0) return [];
        const int pad = FftSize / 2;
        const int bins = FftSize / 2 + 1;
        var frames = 1 + samples.Length / Hop;
        var window = HannPeriodic(FftSize);
        var filters = MelFilterbank();
        var output = new float[frames * Mels];
        var re = new double[FftSize];
        var im = new double[FftSize];
        var magnitude = new double[bins];
        var fft = new ComplexFft(FftSize);
        var scale = 1 / Math.Sqrt(FftSize);
        // Отражение по краям (torch.stft, center=True, pad_mode="reflect") — только для кадров у краёв, без копии звука.
        float Reflected(int position)
        {
            var source = position - pad;
            if (source < 0) source = -source;
            if (source >= samples.Length) source = 2 * (samples.Length - 1) - source;
            return samples[Math.Clamp(source, 0, samples.Length - 1)];
        }
        for (var index = 0; index < frames; index++)
        {
            if ((index & 255) == 0) ct.ThrowIfCancellationRequested();
            var start = index * Hop;
            var inside = start >= pad && start - pad + FftSize <= samples.Length;
            for (var offset = 0; offset < FftSize; offset++)
            {
                // Окно в float, как vDSP_vmul на Mac.
                var value = inside ? samples[start - pad + offset] : Reflected(start + offset);
                re[offset] = value * window[offset];
                im[offset] = 0;
            }
            fft.Forward(re, im);
            for (var bin = 0; bin < bins; bin++) magnitude[bin] = Math.Sqrt(re[bin] * re[bin] + im[bin] * im[bin]);
            var row = index * Mels;
            for (var mel = 0; mel < Mels; mel++)
            {
                var sum = 0.0;
                foreach (var (bin, weight) in filters[mel]) sum += magnitude[bin] * weight;
                output[row + mel] = (float)Math.Log(1 + 1_000 * sum * scale);
            }
        }
        return output;
    }

    public static float[] HannPeriodic(int count)
    {
        var window = new float[count];
        for (var i = 0; i < count; i++) window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / count));
        return window;
    }

    /// <summary>Мел-фильтры Slaney без нормировки площади (torchaudio <c>melscale_fbanks</c>, norm=None): по полосе —
    /// ненулевые веса бинов.</summary>
    public static (int Bin, double Weight)[][] MelFilterbank(double fMin = 30, double fMax = 11_000)
    {
        const double fSp = 200.0 / 3, minLogHz = 1_000.0, minLogMel = minLogHz / fSp;
        var logStep = Math.Log(6.4) / 27;
        double HzToMel(double f) => f >= minLogHz ? minLogMel + Math.Log(f / minLogHz) / logStep : f / fSp;
        double MelToHz(double m) => m >= minLogMel ? minLogHz * Math.Exp(logStep * (m - minLogMel)) : fSp * m;
        const int bins = FftSize / 2 + 1;
        var freqs = new double[bins];
        for (var i = 0; i < bins; i++) freqs[i] = i * (SampleRate / 2) / (bins - 1);
        double mMin = HzToMel(fMin), mMax = HzToMel(fMax);
        var points = new double[Mels + 2];
        for (var i = 0; i < points.Length; i++) points[i] = MelToHz(mMin + (mMax - mMin) * i / (Mels + 1));
        var result = new (int, double)[Mels][];
        for (var mel = 0; mel < Mels; mel++)
        {
            double lower = points[mel], center = points[mel + 1], upper = points[mel + 2];
            var row = new List<(int, double)>();
            for (var bin = 0; bin < bins; bin++)
            {
                var down = (freqs[bin] - lower) / (center - lower);
                var up = (upper - freqs[bin]) / (upper - center);
                var weight = Math.Max(0, Math.Min(down, up));
                // Веса в float, как на Mac и в torchaudio.
                if (weight > 0) row.Add((bin, (float)weight));
            }
            result[mel] = row.ToArray();
        }
        return result;
    }

    // ── Предсказание кусками ─────────────────────────────────────────────────

    public static (float[] Beat, float[] Downbeat) Predict(float[] spect, int frames, CancellationToken ct = default)
    {
        var beat = new float[frames];
        var downbeat = new float[frames];
        Array.Fill(beat, -1_000);
        Array.Fill(downbeat, -1_000);
        var starts = new List<int>();
        for (var s = -Border; s < frames - Border; s += Chunk - 2 * Border) starts.Add(s);
        if (frames > Chunk - 2 * Border && starts.Count > 0) starts[^1] = frames - (Chunk - Border);
        var input = new DenseTensor<float>([1, Chunk, Mels]);
        var buffer = input.Buffer.Span;
        // «keep_first»: куски с конца, ранние перекрывают поздние.
        for (var n = starts.Count - 1; n >= 0; n--)
        {
            ct.ThrowIfCancellationRequested();
            var start = starts[n];
            for (var row = 0; row < Chunk; row++)
            {
                var source = start + row;
                var target = buffer.Slice(row * Mels, Mels);
                if (source >= 0 && source < frames) spect.AsSpan(source * Mels, Mels).CopyTo(target);
                else target.Clear();
            }
            float[] b, d;
            lock (ModelLock)
            {
                // Сессия — под замком на каждом куске: между кусками её могли освободить (Release).
                var session = Session();
                using var results = LowPriority.Native(() => session.Run([NamedOnnxValue.CreateFromTensor("spect", input)]));
                b = results.First(r => r.Name == "beat").AsEnumerable<float>().ToArray();
                d = results.First(r => r.Name == "downbeat").AsEnumerable<float>().ToArray();
            }
            var available = Math.Min(Chunk, frames - start);
            // Последний кусок доходит до конца трека: правый край не отрезается (как aggregate_prediction).
            var upper = start + Chunk >= frames ? available : available - Border;
            for (var row = Border; row < Math.Max(upper, Border); row++)
            {
                var target = start + row;
                if (target < 0 || target >= frames) continue;
                beat[target] = b[row];
                downbeat[target] = d[row];
            }
        }
        return (beat, downbeat);
    }

    // ── Доли из логитов ──────────────────────────────────────────────────────

    /// <summary>Максимумы в окне ±3 кадра выше 0; соседние (через кадр) — один пик в их среднем. Секунды.</summary>
    public static List<double> Peaks(float[] logits)
    {
        var frames = new List<double>();
        for (var index = 0; index < logits.Length; index++)
        {
            if (logits[index] <= 0) continue;
            int low = Math.Max(index - 3, 0), high = Math.Min(index + 3, logits.Length - 1);
            var isPeak = true;
            for (var other = low; other <= high; other++)
                if (logits[other] > logits[index]) { isPeak = false; break; }
            if (isPeak) frames.Add(index);
        }
        var merged = new List<double>();
        var run = new List<double>();
        foreach (var frame in frames)
        {
            if (run.Count > 0 && frame - run[^1] > 1)
            {
                merged.Add(run.Average());
                run.Clear();
            }
            run.Add(frame);
        }
        if (run.Count > 0) merged.Add(run.Average());
        return merged.Select(f => f / Fps).ToList();
    }

    /// <summary>Первая доля такта — на ближайшую долю.</summary>
    public static List<double> Snap(IReadOnlyList<double> downbeats, IReadOnlyList<double> beats)
    {
        if (beats.Count == 0) return downbeats.ToList();
        var result = new SortedSet<double>();
        foreach (var downbeat in downbeats)
            result.Add(beats.MinBy(b => Math.Abs(b - downbeat)));
        return result.ToList();
    }

    // ── Смесь с нашим темпом (замер Mac 01.12 на 300 треках автора против сеток Serato) ─────────────

    public const double MinimumStrength = 0.5;
    public const double TrustedGridConfidence = 0.99;

    /// <summary>
    /// Темп — наш (<paramref name="estimatedBpm"/>), но той кратности, что ближе к шагу долей нейросети, и уточнённый в
    /// пределах ±0,5 % по её долям; фаза и первая доля такта — по нейросети. Если наш анализ уверен в ровной сетке
    /// (≥ 0,99), темп остаётся нашим, а фаза — нашей, когда она согласна с нейросетью в пределах четверти доли.
    /// null — доли не собираются в одну фазу (нейросеть «не поняла» звук): остаётся наш анализ.
    /// </summary>
    public static (double Bpm, double Offset)? Hybrid(Result result, double estimatedBpm, double rangeMin, double rangeMax,
        double notBefore, double? ourOffset = null, double? ourGridConfidence = null)
    {
        var beats = result.Beats;
        if (beats.Count < 8 || estimatedBpm <= 0) return null;
        var intervals = beats.Skip(1).Zip(beats, (a, b) => a - b).Order().ToList();
        var modelPeriod = intervals[intervals.Count / 2];
        if (modelPeriod <= 0) return null;
        var ours = 60 / estimatedBpm;
        // Mac 1.1.18: и ×4/3 — наш темп бывает быстрее в 4/3 раза (120 вместо 90: хип-хоп, трэп, шаффл). Замер Mac: 300 треков,
        // таких 11, у всех шаг нейросети совпал с Serato.
        var period = new[] { ours, ours / 2, ours * 2, ours * 2 / 3, ours * 1.5, ours * 4 / 3 }
            .MinBy(p => Math.Abs(Math.Log(p / modelPeriod)));
        var trusted = period == ours && (ourGridConfidence ?? 0) >= TrustedGridConfidence;
        if (!trusted)
        {
            var bestStrength = -1.0;
            var basePeriod = period;
            for (var step = -50; step <= 50; step++)
            {
                var candidate = basePeriod * (1 + step / 10_000.0);
                var strength = Phase(beats, candidate).Strength;
                if (strength > bestStrength) { bestStrength = strength; period = candidate; }
            }
        }
        var beatPhase = Phase(beats, period);
        if (beatPhase.Strength < MinimumStrength) return null;
        var origin = beatPhase.Time;
        if (result.Downbeats.Count >= 4)
        {
            var bars = Phase(result.Downbeats, period);
            if (bars.Strength >= 0.5) origin = bars.Time;
        }
        if (trusted && ourOffset is { } mine)
        {
            var difference = (mine - origin) / period % 1;
            if (difference > 0.5) difference -= 1;
            if (difference < -0.5) difference += 1;
            if (Math.Abs(difference) < 0.25) origin = mine;
        }
        var counts = new int[4];
        foreach (var downbeat in result.Downbeats)
        {
            var index = (int)Math.Round((downbeat - origin) / period, MidpointRounding.AwayFromZero);
            counts[((index % 4) + 4) % 4]++;
        }
        var barPhase = Array.IndexOf(counts, counts.Max());
        var bar = 4 * period;
        var offset = origin + barPhase * period;
        offset -= Math.Floor(offset / bar) * bar;
        while (offset < notBefore - 0.05) offset += bar;
        var bpm = 60 / period;
        while (bpm < rangeMin) bpm *= 2;
        while (bpm > rangeMax) bpm /= 2;
        return (bpm, offset);
    }

    public const double RoundTolerance = 0.004;

    /// <summary>
    /// Mac 1.1.18: студийная музыка сведена в целом темпе (или x,5). Если такой темп в пределах ±0,35 BPM собирает доли
    /// нейросети в фазу не хуже найденного, берётся он; фаза — по долям, сдвиг к прежней первой доле — целым числом долей.
    /// </summary>
    public static (double Bpm, double Offset) RoundedTempo(double bpm, double offset, IReadOnlyList<double> beats, double notBefore)
    {
        if (beats.Count < 16 || !(bpm > 0) || !double.IsFinite(bpm)) return (bpm, offset);
        static double Round(double v) => Math.Round(v, MidpointRounding.AwayFromZero);
        var candidates = new[] { Round(bpm), Round(bpm * 2) / 2 }.Distinct().Where(c => c > 0 && Math.Abs(c - bpm) <= 0.35)
            .OrderBy(c => Math.Abs(c - Round(c))).ToList(); // сначала целый
        if (candidates.Count == 0) return (bpm, offset);
        var current = Phase(beats, 60 / bpm).Strength;
        // Доли в эту фазу не собираются (темп сложен вдвое, живая запись) — сравнивать нечего.
        if (current < MinimumStrength) return (bpm, offset);
        foreach (var candidate in candidates.Where(c => c != bpm))
        {
            var period = 60 / candidate;
            var fit = Phase(beats, period);
            if (fit.Strength < current - RoundTolerance) continue;
            var origin = fit.Time + Round((offset - fit.Time) / period) * period;
            while (origin < notBefore - 0.05) origin += 4 * period;
            return (candidate, origin);
        }
        return (bpm, offset);
    }

    /// <summary>Средняя фаза моментов по периоду (секунды внутри периода) и её устойчивость 0…1.</summary>
    public static (double Time, double Strength) Phase(IReadOnlyList<double> times, double period)
    {
        if (times.Count == 0 || period <= 0) return (0, 0);
        double x = 0, y = 0;
        foreach (var time in times)
        {
            var angle = 2 * Math.PI * (time % period) / period;
            x += Math.Cos(angle);
            y += Math.Sin(angle);
        }
        x /= times.Count;
        y /= times.Count;
        var a = Math.Atan2(y, x);
        if (a < 0) a += 2 * Math.PI;
        return (a / (2 * Math.PI) * period, Math.Sqrt(x * x + y * y));
    }

    /// <summary>Комплексное БПФ по основанию 2 (на месте, double) — для честного спектра 0…N/2.</summary>
    private sealed class ComplexFft
    {
        private readonly int _n;
        private readonly double[] _cos, _sin;
        private readonly int[] _bitReverse;

        public ComplexFft(int n)
        {
            _n = n;
            _cos = new double[n / 2];
            _sin = new double[n / 2];
            for (var i = 0; i < n / 2; i++)
            {
                _cos[i] = Math.Cos(2 * Math.PI * i / n);
                _sin[i] = -Math.Sin(2 * Math.PI * i / n);
            }
            _bitReverse = new int[n];
            var bits = (int)Math.Log2(n);
            for (var i = 0; i < n; i++)
            {
                var r = 0;
                for (var b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
                _bitReverse[i] = r;
            }
        }

        public void Forward(double[] re, double[] im)
        {
            for (var i = 0; i < _n; i++)
            {
                var j = _bitReverse[i];
                if (j > i) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
            }
            for (var size = 2; size <= _n; size <<= 1)
            {
                var half = size >> 1;
                var step = _n / size;
                for (var start = 0; start < _n; start += size)
                {
                    for (var k = 0; k < half; k++)
                    {
                        var wr = _cos[k * step];
                        var wi = _sin[k * step];
                        var a = start + k;
                        var b = a + half;
                        var tr = wr * re[b] - wi * im[b];
                        var ti = wr * im[b] + wi * re[b];
                        re[b] = re[a] - tr;
                        im[b] = im[a] - ti;
                        re[a] += tr;
                        im[a] += ti;
                    }
                }
            }
        }
    }
}

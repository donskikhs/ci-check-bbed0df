namespace Donskikh.Audio.Analysis;

/// <summary>Результат анализа трека для DJ-функций и автосведения (как <c>TrackAnalysis</c> на Mac).</summary>
public sealed record TrackAnalysis(
    double? Bpm, double? BeatOffset, string? Key, double CueIn, double CueOut, double Loudness, double TempoConfidence,
    double? GridConfidence = null, Donskikh.Core.Mixing.MixStructure? Structure = null)
{
    /// <summary>Темп для показа и тегов: до десятых, почти целые — целыми (127,98 → 128).</summary>
    public double? DisplayBpm => Bpm is not { } b ? null
        : Math.Abs(b - AudioAnalyzer.R(b)) < 0.08 ? AudioAnalyzer.R(b) : AudioAnalyzer.R(b * 10) / 10;

    /// <summary>Ближайшая доля сетки не раньше <paramref name="time"/>.</summary>
    public double? BeatAtOrAfter(double time)
    {
        if (Bpm is not > 0 || BeatOffset is not { } offset) return null;
        var period = 60 / Bpm.Value;
        return offset + Math.Ceiling((time - offset) / period) * period;
    }
}

/// <summary>
/// Анализ звука — построчный перенос <c>AudioAnalyzer.swift</c>, чтобы BPM, сетка и тональность совпадали с Mac:
/// темп (спектральный поток + автокорреляция + «гребёнка»), фаза доли по бочке, уточнение темпа по началу и концу
/// трека, атака удара, надёжность сетки, тональность (хромаграмма с поправкой строя + профили Крумхансла),
/// громкость и тишина в начале и конце.
/// </summary>
public static class AudioAnalyzer
{
    public const double AnalysisRate = 22050;
    public const double MaxAnalysisSeconds = 5 * 3600;
    public const int Hop = 256;
    public const int FluxWindow = 1024;
    public const int ChromaWindow = 8192;
    public const double TempoMin = 70, TempoMax = 180;

    /// <summary>Сетка долей нейросетью Beat This! (настройка «Сетка долей нейросетью», Mac 1.1.14; по умолчанию включена).</summary>
    public static volatile bool UseBeatThis = true;
    public const float SilenceThreshold = -45;

    public sealed class TooLongException(double seconds) : Exception("Файл длиннее 5 часов — темп и тональность не определяются; воспроизведение доступно.")
    {
        public double Seconds { get; } = seconds;
    }

    public sealed class TruncatedException() : Exception("Чтение файла оборвалось до конца — анализ не сохранён.");

    /// <summary>Округление как <c>Double.rounded()</c> в Swift: половина — от нуля (в C# по умолчанию — к чётному).</summary>
    internal static double R(double v) => Math.Round(v, MidpointRounding.AwayFromZero);

    public static TrackAnalysis Analyze(string path, double? start = null, double? end = null, CancellationToken ct = default)
    {
        using var source = AudioDecoding.Open(path, start, end, ct);
        return Analyze(ReadMono(source, ct), AnalysisRate, ct);
    }

    // ── Чтение ────────────────────────────────────────────────────────────────

    /// <summary>Моно с частотой 22 050 Гц: среднее каналов и прореживание средним по окну шага (как на Mac).</summary>
    public static float[] ReadMono(IFrameSource source, CancellationToken ct = default)
    {
        var channels = source.Channels;
        double sourceRate = source.SampleRate;
        var step = sourceRate / AnalysisRate;
        var seconds = source.LengthFrames / sourceRate;
        if (seconds > MaxAnalysisSeconds) throw new TooLongException(seconds);
        const int chunk = 131072;
        // Сразу массив нужного размера: у микса на часы список и его копия занимали бы вдвое больше (до 3 ГБ).
        var output = new float[(int)Math.Clamp(source.LengthFrames / step, 0, MaxAnalysisSeconds * AnalysisRate) + 2];
        var filled = 0;
        var buffer = new float[chunk * channels];
        var mono = new float[chunk];
        var position = 0.0;
        long consumed = 0;
        var window = Math.Max(1, (int)R(step));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var length = source.Read(buffer);
            if (length <= 0) break;
            for (var i = 0; i < length; i++)
            {
                var sum = buffer[i * channels];
                for (var c = 1; c < channels; c++) sum += buffer[i * channels + c];
                mono[i] = channels > 1 ? sum * (1f / channels) : sum;
            }
            while (position < consumed + length)
            {
                var start = (int)((long)position - consumed);
                float s = 0;
                var count = 0;
                for (var index = start; index < Math.Min(start + window, length); index++)
                {
                    if (index < 0) continue;
                    s += mono[index];
                    count++;
                }
                if (filled == output.Length) Array.Resize(ref output, output.Length + Math.Max(output.Length / 2, chunk));
                output[filled++] = count > 0 ? s / count : 0;
                position += step;
            }
            consumed += length;
        }
        if (source.LengthFrames > 0 && source.LengthFrames - consumed > Math.Max(sourceRate, source.LengthFrames * 0.01))
            throw new TruncatedException();
        if (output.Length - filled > 2) Array.Resize(ref output, filled);
        return filled == output.Length ? output : output[..filled];
    }

    // ── Анализ отсчётов ───────────────────────────────────────────────────────

    public static TrackAnalysis Analyze(float[] samples, double sampleRate, CancellationToken ct = default)
    {
        var duration = samples.Length / sampleRate;
        var (cueIn, cueOut) = SoundBounds(samples, sampleRate);
        var loudness = RmsDecibels(samples);
        ct.ThrowIfCancellationRequested();
        var (envelope, lowEnvelope, highEnvelope) = OnsetEnvelopes(samples);
        var envelopeRate = sampleRate / Hop;
        ct.ThrowIfCancellationRequested();
        double? bpm = null, offset = null, grid = null;
        var confidence = 0.0;
        var neuralDownbeat = false;
        if (EstimateTempo(envelope, envelopeRate) is { } tempo)
        {
            confidence = tempo.Confidence;
            var coarse = BeatPhase(lowEnvelope, envelopeRate, tempo.Bpm, cueIn);
            coarse = ResolveOffbeat(coarse, lowEnvelope, highEnvelope, envelopeRate, tempo.Bpm, cueIn);
            var precise = tempo.Bpm;
            var phase = RefinePhase(samples, sampleRate, precise, coarse, cueIn);
            var length = cueOut - cueIn;
            if (length > 60)
            {
                for (var iteration = 0; iteration < 2; iteration++)
                {
                    ct.ThrowIfCancellationRequested();
                    var period = 60 / precise;
                    var early = RefinePhase(samples, sampleRate, precise, phase, 0, (cueIn, cueIn + length * 0.35));
                    var late = RefinePhase(samples, sampleRate, precise, early, 0, (cueOut - length * 0.35, cueOut), period * 0.3);
                    var drift = (late - early) % period;
                    if (drift > period / 2) drift -= period;
                    if (drift < -period / 2) drift += period;
                    var beatsBetween = length * 0.65 / period;
                    if (beatsBetween <= 8) break;
                    var corrected = period + drift / beatsBetween;
                    precise = 60 / corrected;
                    phase = RefinePhase(samples, sampleRate, precise, phase, cueIn);
                }
            }
            bpm = R(precise * 100) / 100;
            offset = AttackPhase(samples, sampleRate, precise, phase, cueIn);
            // Mac 1.1.14: доли и первые доли такта — нейросетью Beat This! (если модель есть и сработала): фаза и такт —
            // по ней, темп — наш с уточнением по её долям. Не вышло — остаётся наш анализ.
            if (UseBeatThis && sampleRate == BeatThisTracker.SampleRate && duration >= 10)
            {
                try
                {
                    var tracked = BeatThisTracker.Track(samples, ct);
                    var ours = GridConfidence(samples, sampleRate, precise, offset.Value, cueIn, cueOut);
                    if (BeatThisTracker.Hybrid(tracked, precise, TempoMin, TempoMax, cueIn, offset, ours) is { } mixed)
                    {
                        // Mac 1.1.18: целый темп, если ложится на доли не хуже; темп хранится тем же, по которому построена сетка
                        // (до сотых — к концу 5-минутного трека сетка уплывала на ~12 мс). Показ его округляет сам.
                        (precise, offset) = BeatThisTracker.RoundedTempo(mixed.Bpm, mixed.Offset, tracked.Beats, cueIn);
                        neuralDownbeat = tracked.Downbeats.Count >= 4;
                    }
                    bpm = precise;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    BeatThisTracker.ReportFailure(e);
                }
            }
            grid = GridConfidence(samples, sampleRate, precise, offset.Value, cueIn, cueOut);
        }
        ct.ThrowIfCancellationRequested();
        var key = EstimateKey(samples, sampleRate);
        ct.ThrowIfCancellationRequested();
        // Строение трека для автосведения (Mac 1.1.5): такты, фразы, вступление, «дроп», энергия.
        var structure = MixStructureAnalyzer.Analyze(samples, sampleRate, bpm, offset,
            Math.Min(cueIn, duration), Math.Max(Math.Min(cueOut, duration), cueIn), loudness, neuralDownbeat);
        return new TrackAnalysis(bpm, offset, key, Math.Min(cueIn, duration), Math.Max(Math.Min(cueOut, duration), cueIn),
            loudness, confidence, grid, structure);
    }

    // ── Громкость и тишина ────────────────────────────────────────────────────

    public static double RmsDecibels(float[] samples)
    {
        if (samples.Length == 0) return -120;
        double sum = 0;
        foreach (var s in samples) sum += s * s;
        var rms = (float)Math.Sqrt(sum / samples.Length);
        return 20 * Math.Log10(Math.Max(rms, 1e-6f));
    }

    /// <summary>Начало и конец звучания: первый и последний блок 50 мс громче −45 dBFS.</summary>
    public static (double, double) SoundBounds(float[] samples, double sampleRate)
    {
        var block = Math.Max(1, (int)(sampleRate * 0.05));
        var blocks = samples.Length / block;
        if (blocks <= 0) return (0, samples.Length / sampleRate);
        var threshold = MathF.Pow(10, SilenceThreshold / 20);
        int? first = null;
        var last = 0;
        for (var b = 0; b < blocks; b++)
        {
            double sum = 0;
            for (var i = b * block; i < (b + 1) * block; i++) sum += samples[i] * samples[i];
            if ((float)Math.Sqrt(sum / block) > threshold)
            {
                first ??= b;
                last = b;
            }
        }
        var start = (first ?? 0) * block / sampleRate;
        var end = (last + 1) * block / sampleRate;
        return (start, first == null ? samples.Length / sampleRate : end);
    }

    // ── Огибающая атак ────────────────────────────────────────────────────────

    /// <summary>Спектральный поток: весь спектр (темп), до ~220 Гц (бочка) и от 3 кГц (хэты).</summary>
    public static (float[] Full, float[] Low, float[] High) OnsetEnvelopes(float[] samples)
    {
        const int n = FluxWindow;
        var frames = samples.Length >= n ? (samples.Length - n) / Hop + 1 : 0;
        if (frames <= 2) return ([], [], []);
        var fft = new Fft(n);
        var lowBins = Math.Max(2, (int)(220 / (AnalysisRate / n)));
        var highFirstBin = (int)(3000 / (AnalysisRate / n));
        var previous = new float[n / 2];
        var envelope = new float[frames];
        var low = new float[frames];
        var high = new float[frames];
        var magnitudes = new float[n / 2];
        for (var frame = 0; frame < frames; frame++)
        {
            fft.Magnitudes(samples.AsSpan(frame * Hop, n), magnitudes);
            float flux = 0, lowFlux = 0, highFlux = 0;
            for (var bin = 1; bin < n / 2; bin++)
            {
                var value = MathF.Log(1 + magnitudes[bin] * 10);
                var difference = value - previous[bin];
                if (difference > 0)
                {
                    flux += difference;
                    if (bin <= lowBins) lowFlux += difference;
                    if (bin >= highFirstBin) highFlux += difference;
                }
                previous[bin] = value;
            }
            envelope[frame] = flux;
            low[frame] = lowFlux;
            high[frame] = highFlux;
        }
        return (Detrend(envelope), Detrend(low), Detrend(high));
    }

    /// <summary>Убирает медленный тренд (скользящее среднее ~0,5 с) и отрицательные значения.</summary>
    public static float[] Detrend(float[] input)
    {
        var frames = input.Length;
        var envelope = (float[])input.Clone();
        const int span = 43;
        var smoothed = new float[frames];
        float running = 0;
        for (var i = 0; i < frames; i++)
        {
            running += envelope[i];
            if (i >= span) running -= envelope[i - span];
            smoothed[i] = running / Math.Min(i + 1, span);
        }
        for (var i = 0; i < frames; i++) envelope[i] = MathF.Max(envelope[i] - smoothed[i], 0);
        return envelope;
    }

    // ── Темп ──────────────────────────────────────────────────────────────────

    /// <summary>Автокорреляция с предпочтением ~125 BPM, затем точный поиск «гребёнкой».</summary>
    public static (double Bpm, double Confidence)? EstimateTempo(float[] envelope, double rate)
    {
        if (envelope.Length <= (int)(rate * 4)) return null;
        var minLag = (int)Math.Floor(rate * 60 / TempoMax);
        var maxLag = (int)Math.Ceiling(rate * 60 / TempoMin);
        if (maxLag >= envelope.Length / 2) return null;
        double meanSum = 0;
        foreach (var v in envelope) meanSum += v;
        var mean = (float)(meanSum / envelope.Length);
        var centered = new float[envelope.Length];
        for (var i = 0; i < envelope.Length; i++) centered[i] = envelope[i] - mean;

        var scores = new double[maxLag + 1];
        for (var lag = minLag; lag <= maxLag; lag++)
        {
            double dot = 0;
            for (var i = 0; i < centered.Length - lag; i++) dot += centered[i] * centered[i + lag];
            var bpm = rate * 60 / lag;
            var prior = Math.Exp(-0.5 * Math.Pow(Math.Log2(bpm / 125) / 0.9, 2));
            scores[lag] = (float)dot / (double)(centered.Length - lag) * prior;
        }
        var bestLag = minLag;
        for (var lag = minLag; lag <= maxLag; lag++) if (scores[lag] > scores[bestLag]) bestLag = lag; // как max(by:) в Swift — первый из равных
        if (scores[bestLag] <= 0) return null;
        double positiveSum = 0;
        for (var lag = minLag; lag <= maxLag; lag++) positiveSum += Math.Max(scores[lag], 0);
        var average = positiveSum / (maxLag - minLag + 1);
        var confidence = average > 0 ? Math.Min(1, (scores[bestLag] / average - 1) / 4) : 0;

        var coarse = rate * 60 / bestLag;
        var result = RefineTempo(envelope, rate, coarse);
        while (result < TempoMin) result *= 2;
        while (result > TempoMax) result /= 2;
        return (R(result * 100) / 100, Math.Max(confidence, 0));
    }

    public static double RefineTempo(float[] envelope, double rate, double coarse)
    {
        double Search(double lo, double hi, double step)
        {
            var best = lo;
            var bestScore = double.NegativeInfinity;
            for (var bpm = lo; bpm <= hi; bpm += step)
            {
                var score = CombScore(envelope, rate, bpm).Score;
                if (score > bestScore) { bestScore = score; best = bpm; }
            }
            return best;
        }
        var rough = Search(coarse * 0.97, coarse * 1.03, 0.1);
        return Search(rough - 0.12, rough + 0.12, 0.01);
    }

    /// <summary>Огибающая, сложенная по периоду доли в 48 фаз: сила лучшей фазы и её положение (секунды).</summary>
    public static (double Score, double Phase) CombScore(float[] envelope, double rate, double bpm)
    {
        var period = rate * 60 / bpm;
        const int bins = 48;
        var histogram = new double[bins];
        for (var i = 0; i < envelope.Length; i++)
        {
            var value = envelope[i];
            if (value <= 0) continue;
            var phase = i % period / period;
            histogram[Math.Min(bins - 1, (int)(phase * bins))] += value;
        }
        var best = 0;
        var bestValue = double.NegativeInfinity;
        for (var bin = 0; bin < bins; bin++)
        {
            var value = histogram[bin] + 0.5 * (histogram[(bin + 1) % bins] + histogram[(bin + bins - 1) % bins]);
            if (value > bestValue) { bestValue = value; best = bin; }
        }
        double total = 0;
        foreach (var h in histogram) total += h;
        return (total > 0 ? bestValue / total : 0, (best + 0.5) / bins * period / rate);
    }

    public static double PhaseStrength(float[] envelope, double rate, double bpm, double phase)
    {
        var periodFrames = rate * 60 / bpm;
        var width = Math.Max(1.0, periodFrames / 24);
        var center = phase * rate;
        double inside = 0, total = 0;
        for (var i = 0; i < envelope.Length; i++)
        {
            var value = envelope[i];
            if (value <= 0) continue;
            total += value;
            var distance = (i - center) % periodFrames;
            if (distance < 0) distance += periodFrames;
            if (Math.Min(distance, periodFrames - distance) <= width) inside += value;
        }
        return total > 0 ? inside / total : 0;
    }

    /// <summary>Доля или слабая доля: при сомнении по басу решают хэты (в танцевальной музыке — между долями).</summary>
    public static double ResolveOffbeat(double coarse, float[] low, float[] high, double rate, double bpm, double start)
    {
        var period = 60 / bpm;
        var latency = FluxWindow / 2 / AnalysisRate;
        var beat = (coarse - latency) % period;
        var offbeat = (beat + period / 2) % period;
        var lowBeat = PhaseStrength(low, rate, bpm, beat);
        var lowOff = PhaseStrength(low, rate, bpm, offbeat);
        if (lowOff < lowBeat * 0.15) return coarse;
        var highAtBeat = PhaseStrength(high, rate, bpm, beat);
        var highAtOff = PhaseStrength(high, rate, bpm, offbeat);
        if (!(highAtBeat > highAtOff * 2)) return coarse;
        var shifted = coarse + period / 2;
        while (shifted - period >= start) shifted -= period;
        return shifted;
    }

    public static double BeatPhase(float[] envelope, double rate, double bpm, double start)
    {
        var period = 60 / bpm;
        var phase = CombScore(envelope, rate, bpm).Phase;
        var latency = FluxWindow / 2 / AnalysisRate;
        var offset = (phase + latency) % period;
        while (offset + period <= start) offset += period;
        if (offset < start - period * 0.5) offset += period;
        return Math.Max(offset, 0);
    }

    /// <summary>Точное положение удара бочки: огибающая ~150 Гц с шагом 32 отсчёта, максимум рядом с грубой оценкой.</summary>
    public static double RefinePhase(float[] samples, double sampleRate, double bpm, double coarse, double start,
        (double Lo, double Hi)? range = null, double searchWindow = 0.04)
    {
        var period = 60 / bpm;
        const int hopSize = 32;
        var alpha = (float)(1 - Math.Exp(-2 * Math.PI * 150 / sampleRate));
        var firstFrame = range is { } r1 ? Math.Max(0, (int)(r1.Lo * sampleRate) / hopSize) : 0;
        var frames = range is { } r2 ? Math.Min(samples.Length / hopSize, (int)(r2.Hi * sampleRate) / hopSize) : samples.Length / hopSize;
        if (frames - firstFrame <= 16) return coarse;
        float lowPassed = 0, previous = 0;
        const double binWidth = 0.001;
        var bins = (int)(period / binWidth);
        if (bins <= 8) return coarse;
        var histogram = new double[bins];
        for (var frame = firstFrame; frame < frames; frame++)
        {
            float energy = 0;
            var b = frame * hopSize;
            for (var i = b; i < b + hopSize; i++)
            {
                lowPassed += alpha * (samples[i] - lowPassed);
                energy += lowPassed * lowPassed;
            }
            var rise = MathF.Max(energy - previous, 0);
            previous = energy;
            if (rise <= 0) continue;
            var time = b / sampleRate;
            var phase = time % period;
            histogram[Math.Min(bins - 1, (int)(phase / binWidth))] += rise;
        }
        var coarsePhase = coarse % period;
        var center = (int)(coarsePhase / binWidth);
        var search = Math.Min((int)(searchWindow / binWidth), bins / 2 - 4);
        var bestBin = center;
        var bestValue = double.NegativeInfinity;
        for (var off = -search; off <= search; off++)
        {
            var bin = ((center + off) % bins + bins) % bins;
            double value = 0;
            for (var k = -3; k <= 3; k++) value += histogram[((bin + k) % bins + bins) % bins] * (4 - Math.Abs(k));
            if (value > bestValue) { bestValue = value; bestBin = bin; }
        }
        var result = (bestBin + 0.5) * binWidth - hopSize / 2.0 / sampleRate;
        if (result < 0) result += period;
        while (result + period <= start) result += period;
        if (result < start - period * 0.5) result += period;
        return Math.Max(result, 0);
    }

    public static double AttackPhase(float[] samples, double sampleRate, double bpm, double lowPhase, double start) =>
        AttackPhaseCore(samples, sampleRate, bpm, lowPhase, start, null, -90, 15, earliest: true) ?? lowPhase;

    /// <summary>Атака удара: нарастание энергии выше ~800 Гц, сложенное по периоду доли; окно — мс вокруг фазы по басу.</summary>
    public static double? AttackPhaseCore(float[] samples, double sampleRate, double bpm, double lowPhase, double start,
        (double Lo, double Hi)? range, int windowFrom, int windowTo, bool earliest, double clarity = 2)
    {
        var period = 60 / bpm;
        const int hopSize = 32;
        const double binWidth = 0.001;
        var bins = (int)(period / binWidth);
        var totalFrames = samples.Length / hopSize;
        var firstFrame = range is { } r1 ? Math.Max(0, (int)(r1.Lo * sampleRate) / hopSize) : 0;
        var lastFrame = range is { } r2 ? Math.Min(totalFrames, (int)(r2.Hi * sampleRate) / hopSize) : totalFrames;
        if (bins <= 16 || lastFrame - firstFrame <= 16) return null;
        var rc = 1 / (2 * Math.PI * 800);
        var alpha = (float)(rc / (rc + 1 / sampleRate));
        var histogram = new double[bins];
        float previousInput = 0, highPassed = 0, previousEnergy = 0;
        for (var frame = firstFrame; frame < lastFrame; frame++)
        {
            float energy = 0;
            var b = frame * hopSize;
            for (var i = b; i < b + hopSize; i++)
            {
                var input = samples[i];
                highPassed = alpha * (highPassed + input - previousInput);
                previousInput = input;
                energy += highPassed * highPassed;
            }
            var rise = frame == firstFrame ? 0 : MathF.Max(energy - previousEnergy, 0);
            previousEnergy = energy;
            if (rise <= 0) continue;
            var phase = b / sampleRate % period;
            histogram[Math.Min(bins - 1, (int)(phase / binWidth))] += rise;
        }
        double total = 0;
        foreach (var h in histogram) total += h;
        if (total <= 0) return null;
        var center = (int)(lowPhase % period / binWidth);
        var count = windowTo - windowFrom + 1;
        var values = new double[count];
        for (var j = 0; j < count; j++)
        {
            var bin = ((center + windowFrom + j) % bins + bins) % bins;
            double value = 0;
            for (var k = -2; k <= 2; k++) value += histogram[((bin + k) % bins + bins) % bins] * (3 - Math.Abs(k));
            values[j] = value;
        }
        var maxValue = values.Max();
        var average = total / bins * 9;
        if (!(maxValue > average * clarity)) return null;
        var chosen = Array.IndexOf(values, maxValue);
        if (earliest)
        {
            for (var j = 0; j < count; j++)
            {
                var isPeak = (j == 0 || values[j] >= values[j - 1]) && (j == count - 1 || values[j] >= values[j + 1]);
                if (isPeak && values[j] >= maxValue * 0.5) { chosen = j; break; }
            }
        }
        var bestBin = ((center + windowFrom + chosen) % bins + bins) % bins;
        var result = (bestBin + 0.5) * binWidth - hopSize / 2.0 / sampleRate;
        if (result < 0) result += period;
        while (result + period <= start) result += period;
        if (result < start - period * 0.5) result += period;
        return Math.Max(result, 0);
    }

    /// <summary>Надёжность сетки: разброс положения ударов между четвертями трека; 1 — до 8 мс, 0 — от 33 мс.</summary>
    public static double? GridConfidence(float[] samples, double sampleRate, double bpm, double offset, double cueIn, double cueOut)
    {
        var length = cueOut - cueIn;
        if (length < 40 || bpm <= 0) return null;
        var period = 60 / bpm;
        var deviations = new List<double>();
        for (var part = 0; part < 4; part++)
        {
            var range = (cueIn + length * part / 4, cueIn + length * (part + 1) / 4);
            if (AttackPhaseCore(samples, sampleRate, bpm, offset, 0, range, -40, 40, earliest: false, clarity: 1.3) is not { } phase) continue;
            var deviation = (phase - offset) % period;
            if (deviation > period / 2) deviation -= period;
            if (deviation < -period / 2) deviation += period;
            deviations.Add(deviation);
        }
        if (deviations.Count < 2) return null;
        var spread = deviations.Max() - deviations.Min();
        return Math.Min(Math.Max(1 - (spread - 0.008) / 0.025, 0), 1);
    }

    // ── Тональность ───────────────────────────────────────────────────────────

    private static readonly double[] MajorProfile = [6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88];
    private static readonly double[] MinorProfile = [6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17];
    private static readonly string[] NoteNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    public static string? EstimateKey(float[] samples, double sampleRate)
    {
        var tuning = EstimateTuning(samples, sampleRate);
        var chroma = Chromagram(samples, sampleRate, tuning);
        if (chroma.Sum() <= 0) return null;
        var bestScore = double.NegativeInfinity;
        int bestRoot = 0;
        var bestMinor = false;
        for (var root = 0; root < 12; root++)
        {
            foreach (var minor in new[] { false, true })
            {
                var profile = minor ? MinorProfile : MajorProfile;
                var rotated = Enumerable.Range(0, 12).Select(i => profile[(i - root + 12) % 12]).ToArray();
                var score = Correlation(chroma, rotated);
                if (score > bestScore) { bestScore = score; bestRoot = root; bestMinor = minor; }
            }
        }
        return NoteNames[bestRoot] + (bestMinor ? "m" : "");
    }

    /// <summary>Отклонение строя от A = 440 Гц, полутоны (−0,5…0,5): по пикам спектра 100 Гц – 2 кГц.</summary>
    public static double EstimateTuning(float[] samples, double sampleRate)
    {
        const int n = ChromaWindow;
        if (samples.Length < n) return 0;
        var fft = new Fft(n);
        var binHz = sampleRate / n;
        int low = Math.Max(2, (int)(100 / binHz)), high = Math.Min(n / 2 - 2, (int)(2000 / binHz));
        var histogram = new double[50];
        var magnitudes = new float[n / 2];
        for (var frame = 0; frame + n <= samples.Length; frame += n)
        {
            fft.Magnitudes(samples.AsSpan(frame, n), magnitudes);
            for (var bin = low; bin <= high; bin++)
            {
                if (!(magnitudes[bin] > magnitudes[bin - 1] && magnitudes[bin] >= magnitudes[bin + 1])) continue;
                double a = magnitudes[bin - 1], b = magnitudes[bin], c = magnitudes[bin + 1];
                var denominator = a - 2 * b + c;
                var delta = denominator != 0 ? 0.5 * (a - c) / denominator : 0;
                var midi = 69 + 12 * Math.Log2((bin + delta) * binHz / 440);
                var cents = (midi - R(midi)) * 100;
                histogram[Math.Min(49, Math.Max(0, (int)((cents + 50) / 2)))] += b;
            }
        }
        var best = 0;
        for (var i = 1; i < 50; i++) if (histogram[i] > histogram[best]) best = i;
        return histogram[best] > 0 ? (best * 2 - 50 + 1) / 100.0 : 0;
    }

    /// <summary>Средняя хромаграмма 80 Гц – 5 кГц по 12 нотам с поправкой на строй.</summary>
    public static double[] Chromagram(float[] samples, double sampleRate, double tuning = 0)
    {
        const int n = ChromaWindow;
        const int step = n / 2;
        if (samples.Length < n) return new double[12];
        var fft = new Fft(n);
        var binHz = sampleRate / n;
        int low = (int)(80 / binHz), high = Math.Min(n / 2 - 1, (int)(5000 / binHz));
        var pitchClass = new int[n / 2];
        for (var bin = 1; bin < n / 2; bin++)
        {
            var midi = 69 + 12 * Math.Log2(bin * binHz / 440) - tuning;
            pitchClass[bin] = ((int)R(midi) % 12 + 12) % 12;
        }
        var chroma = new double[12];
        var magnitudes = new float[n / 2];
        var frameChroma = new double[12];
        for (var frame = 0; frame + n <= samples.Length; frame += step)
        {
            fft.Magnitudes(samples.AsSpan(frame, n), magnitudes);
            Array.Clear(frameChroma);
            for (var bin = low; bin <= high; bin++) frameChroma[pitchClass[bin]] += magnitudes[bin] * magnitudes[bin];
            var total = frameChroma.Sum();
            if (total > 1e-9) for (var i = 0; i < 12; i++) chroma[i] += frameChroma[i] / total;
        }
        return chroma;
    }

    public static double Correlation(double[] a, double[] b)
    {
        var meanA = a.Average();
        var meanB = b.Average();
        double num = 0, da = 0, db = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var x = a[i] - meanA;
            var y = b[i] - meanB;
            num += x * y;
            da += x * x;
            db += y * y;
        }
        var den = Math.Sqrt(da * db);
        return den > 0 ? num / den : 0;
    }
}

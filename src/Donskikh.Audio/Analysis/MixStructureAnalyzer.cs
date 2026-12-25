using Donskikh.Core.Mixing;

namespace Donskikh.Audio.Analysis;

/// <summary>
/// Расчёт строения трека (<see cref="MixStructure"/>) по звуку и сетке — построчный перенос <c>MixStructureAnalyzer</c>
/// (Mac 1.1.5). Идеи — из открытого автосведения Songate (MIT): сильная доля — по смене гармонии, бочке на 1 и малому
/// на 2 и 4; фразы — со сдвига, на котором громкость тактов меняется чаще всего; «дроп» — первый скачок баса на 8 дБ,
/// после которого бас держится 4 такта.
/// </summary>
public static class MixStructureAnalyzer
{
    public const int Window = 1024;
    public const int Hop = 512;
    /// <summary>Полос для «формы спектра» (смена гармонии на сильной доле): логарифмически 60 Гц…4 кГц.</summary>
    public const int BandCount = 24;
    /// <summary>Вес признака «смены частей на начале такта» при поиске сильной доли.</summary>
    public static double SectionWeight { get; set; } = 2.0;

    public sealed class Frames
    {
        public double Rate;       // кадров в секунду
        public float[] Db = [];   // громкость кадра, дБ
        public float[] BassShare = []; // доля энергии ниже 150 Гц
        public float[] Kick = [];  // атаки ниже 150 Гц
        public float[] Snare = []; // атаки 1,5–5 кГц
        public float[] Flux = [];  // атаки по всему спектру
        public float[] Shape = []; // BandCount значений на кадр
    }

    public static MixStructure? Analyze(float[] samples, double sampleRate, double? bpm, double? beatOffset, double cueIn, double cueOut, double loudness,
        bool trustsDownbeat = false)
    {
        if (ComputeFrames(samples, sampleRate) is not { } frames || frames.Db.Length <= (int)(frames.Rate * 5)) return null;
        return Analyze(frames, bpm, beatOffset, cueIn, cueOut, loudness, trustsDownbeat);
    }

    // ── Кадры ─────────────────────────────────────────────────────────────────

    public static Frames? ComputeFrames(float[] samples, double sampleRate, CancellationToken ct = default)
    {
        const int n = Window;
        var count = samples.Length >= n ? (samples.Length - n) / Hop + 1 : 0;
        if (count <= 2) return null;
        var fft = new Fft(n);
        var binHz = sampleRate / n;
        var bassTop = Math.Max(1, (int)(150 / binHz));
        int snareLow = (int)(1500 / binHz), snareHigh = Math.Min(n / 2 - 1, (int)(5000 / binHz));
        var edges = new int[BandCount + 1];
        for (var k = 0; k <= BandCount; k++)
        {
            var hz = 60 * Math.Pow(4000.0 / 60, (double)k / BandCount);
            edges[k] = Math.Min(n / 2 - 1, Math.Max(1, (int)(hz / binHz)));
        }
        var f = new Frames
        {
            Rate = sampleRate / Hop, Db = new float[count], BassShare = new float[count], Kick = new float[count],
            Snare = new float[count], Flux = new float[count], Shape = new float[count * BandCount],
        };
        var magnitudes = new float[n / 2];
        var previous = new float[n / 2];
        var norm = (float)n * n / 16;
        for (var j = 0; j < count; j++)
        {
            if ((j & 1023) == 0) ct.ThrowIfCancellationRequested();
            fft.Magnitudes(samples.AsSpan(j * Hop, n), magnitudes);
            float total = 0, low = 0, fullFlux = 0, kickFlux = 0, snareFlux = 0;
            for (var bin = 1; bin < n / 2; bin++)
            {
                var m = magnitudes[bin];
                var power = m * m;
                total += power;
                if (bin <= bassTop) low += power;
                var value = MathF.Log(1 + m * 10);
                var difference = value - previous[bin];
                previous[bin] = value;
                if (difference > 0)
                {
                    fullFlux += difference;
                    if (bin <= bassTop) kickFlux += difference;
                    if (bin >= snareLow && bin <= snareHigh) snareFlux += difference;
                }
            }
            f.Db[j] = 10 * MathF.Log10(Math.Max(total / norm, 1e-12f));
            f.BassShare[j] = total > 0 ? low / total : 0;
            f.Kick[j] = kickFlux;
            f.Snare[j] = snareFlux;
            f.Flux[j] = fullFlux;
            for (var k = 0; k < BandCount; k++)
            {
                float sum = 0;
                int lo = edges[k], hi = Math.Max(edges[k + 1], lo + 1);
                for (var bin = lo; bin < hi; bin++) sum += magnitudes[bin] * magnitudes[bin];
                f.Shape[j * BandCount + k] = MathF.Log(1 + sum / (hi - lo));
            }
        }
        return f;
    }

    // ── Строение ──────────────────────────────────────────────────────────────

    public static MixStructure? Analyze(Frames f, double? bpm, double? beatOffset, double cueIn, double cueOut, double loudness,
        bool trustsDownbeat = false)
    {
        var count = f.Db.Length;
        var rate = f.Rate;
        int Index(double t) => Math.Clamp((int)Math.Floor(t * rate), 0, count);
        double Time(int j) => j / rate;

        // Сглаживание громкости за 1 с (по мощности).
        var span = Math.Max(1, (int)rate);
        var power = f.Db.Select(d => MathF.Pow(10, d / 10)).ToArray();
        var smooth = Enumerable.Repeat(-120f, count).ToArray();
        float running = 0;
        for (var j = 0; j < count; j++)
        {
            running += power[j];
            if (j >= span) running -= power[j - span];
            var centre = j - span / 2;
            if (centre >= 0) smooth[centre] = 10 * MathF.Log10(Math.Max(running / Math.Min(j + 1, span), 1e-12f));
        }
        for (var j = Math.Max(0, count - span / 2); j < count; j++) smooth[j] = smooth[Math.Max(0, count - span / 2 - 1)];

        int a = Index(cueIn), b = Math.Max(a, Math.Min(Index(cueOut), count - 1));
        var loud = smooth[a..(b + 1)].Where(v => v > -70).OrderBy(v => v).ToArray();
        if (loud.Length <= (int)(rate * 3)) return null;
        var body = loud[loud.Length / 2];

        // Вступление и затухание.
        var ie = a;
        while (ie < b && smooth[ie] < body - 5) ie++;
        var fs = b;
        while (fs > a && smooth[fs] < body - 5) fs--;
        var introEnd = Time(ie);
        var fadeStart = cueOut - Time(fs) < 2 ? cueOut : Time(fs);

        var energy = Energy(f, a, b, body, bpm, loudness);

        if (bpm is not { } tempo || tempo <= 0 || beatOffset is not { } offset0 || cueOut - cueIn <= 30)
            return new MixStructure(bpm ?? 0, -1, 0, 0, introEnd, fadeStart, null, energy, [], []);
        var period = 60 / tempo;
        var bar = 4 * period;

        // Сильная доля: на каждой доле — смена формы спектра (гармония), бочка, малый барабан.
        float Peak(float[] v, double t)
        {
            var j = (int)Math.Round(t * rate, MidpointRounding.AwayFromZero);
            float m = 0;
            for (var i = Math.Max(0, j - 1); i <= Math.Min(count - 1, Math.Max(0, j + 1)); i++) m = Math.Max(m, v[i]);
            return m;
        }
        float[] MeanShape(double t0, double t1)
        {
            var output = new float[BandCount];
            int j0 = Index(t0), j1 = Index(t1);
            if (j1 <= j0) return output;
            for (var j = j0; j < j1; j++) for (var k = 0; k < BandCount; k++) output[k] += f.Shape[j * BandCount + k];
            return output;
        }
        var change = new List<double>();
        var kicks = new List<double>();
        var snares = new List<double>();
        var beatIndex = new List<int>();
        var firstBeat = offset0 + Math.Ceiling((cueIn + period - offset0) / period) * period;
        for (var t = firstBeat; t <= cueOut - period && change.Count < 4000; t += period)
        {
            var x = MeanShape(t - period, t);
            var y = MeanShape(t, t + period);
            float dot = 0, nx = 0, ny = 0;
            for (var k = 0; k < BandCount; k++) { dot += x[k] * y[k]; nx += x[k] * x[k]; ny += y[k] * y[k]; }
            change.Add(nx > 0 && ny > 0 ? 1 - dot / MathF.Sqrt(nx * ny) : 0);
            kicks.Add(Peak(f.Kick, t));
            snares.Add(Peak(f.Snare, t));
            beatIndex.Add((int)Math.Round((t - offset0) / period, MidpointRounding.AwayFromZero));
        }
        var downbeat = offset0;
        var sure = 0.0;
        if (change.Count >= 16)
        {
            static double[] Z(List<double> v)
            {
                var m = v.Sum() / v.Count;
                var s = Math.Sqrt(v.Sum(x => (x - m) * (x - m)) / v.Count) + 1e-9;
                return v.Select(x => (x - m) / s).ToArray();
            }
            var hc = Z(change);
            var kk = Z(kicks);
            var sn = Z(snares);
            var score = new double[4];
            var counts = new double[4];
            for (var i = 0; i < hc.Length; i++)
            {
                var q = ((beatIndex[i] % 4) + 4) % 4;
                score[q] += hc[i] + 0.5 * kk[i] - 0.5 * sn[i];
                counts[q] += 1;
            }
            for (var q = 0; q < 4; q++) score[q] = counts[q] > 0 ? score[q] / counts[q] : -1e9;
            // Смены частей трека приходятся на начало такта: при верной сильной доле громкость и бас тактов меняются резко.
            var sections = Enumerable.Range(0, 4).Select(q => SectionSharpness(f, offset0 + q * period, bar, cueOut, Index)).ToArray();
            var meanSharp = sections.Sum() / 4;
            if (meanSharp > 0)
                for (var q = 0; q < 4; q++) score[q] += SectionWeight * (sections[q] / meanSharp - 1);
            var best = 0;
            for (var q = 1; q < 4; q++) if (score[q] > score[best]) best = q;
            var second = Enumerable.Range(0, 4).Where(q => q != best).Select(q => score[q]).DefaultIfEmpty(-1e9).Max();
            // Mac 1.1.18: первая доля, найденная нейросетью, остаётся (эталон автора: такт верен у 32 треков из 40 против 24,
            // когда правило по звуку её перебивало); «sure» по-прежнему говорит, насколько ясен такт по звуку.
            if (!trustsDownbeat) downbeat = offset0 + best * period;
            sure = Math.Clamp((score[best] - second) / 0.5, 0, 1);
        }
        downbeat += Math.Ceiling((cueIn - downbeat) / bar) * bar;

        // Громкость и бас каждого такта.
        var levels = new List<byte>();
        var bassDb = new List<double>();
        for (var start = downbeat; start + bar <= cueOut + 0.01 && levels.Count < 4000; start += bar)
        {
            int j0 = Index(start), j1 = Index(start + bar);
            double pw = 0, pb = 0;
            for (var j = j0; j < j1; j++)
            {
                pw += power[j];
                pb += power[j] * f.BassShare[j];
            }
            var k = (double)Math.Max(j1 - j0, 1);
            var level = 10 * Math.Log10(pw / k + 1e-12);
            levels.Add((byte)Math.Clamp(Math.Round((level - body + 12) / 1.5, MidpointRounding.AwayFromZero), 0, 9));
            bassDb.Add(10 * Math.Log10(pb / k + 1e-12));
        }
        var bass = Array.Empty<byte>();
        double? drop = null;
        var loudBass = levels.Select((l, i) => (l, i)).Where(x => x.l >= 6).Select(x => bassDb[x.i]).OrderBy(v => v).ToArray();
        if (loudBass.Length > 0)
        {
            var bodyBass = loudBass[loudBass.Length / 2];
            bass = bassDb.Select(v => (byte)Math.Clamp(Math.Round((v - bodyBass + 18) / 2, MidpointRounding.AwayFromZero), 0, 9)).ToArray();
            // «Дроп»: первые 4 такта с полным басом после тактов без него; точная доля — где бас прыгает на 8 дБ
            // и держится все 4 такта после (постепенное нарастание — не дроп).
            var full = -1;
            for (var i = 0; i + 3 < bass.Length && i <= 64 && full < 0; i++)
                if (Math.Min(Math.Min(bass[i], bass[i + 1]), Math.Min(bass[i + 2], bass[i + 3])) >= 7) full = i;
            if (full > 0)
            {
                double BassOver(double t0, double t1)
                {
                    int j0 = Index(t0), j1 = Index(t1);
                    if (j1 <= j0) return -120;
                    double pb = 0;
                    for (var j = j0; j < j1; j++) pb += MathF.Pow(10, f.Db[j] / 10) * f.BassShare[j];
                    return 10 * Math.Log10(pb / (j1 - j0) + 1e-12);
                }
                var upTo = downbeat + (full + 6) * bar;
                double Jump(double beatAt) => BassOver(beatAt, beatAt + 2 * period) - BassOver(beatAt - 2 * period, beatAt);
                bool Stays(double beatAt) => Enumerable.Range(0, 4).All(q => BassOver(beatAt + q * bar, beatAt + (q + 1) * bar) >= bodyBass - 6);
                var beat = offset0 + Math.Ceiling((cueIn + 2 * period - offset0) / period) * period;
                while (beat <= upTo && drop == null)
                {
                    if (Jump(beat) >= 8 && Stays(beat))
                    {
                        // Первая подходящая доля может быть на долю раньше настоящей: из неё и трёх следующих — где скачок больше.
                        var candidates = Enumerable.Range(0, 4).Select(q => beat + q * period).Where(Stays).ToList();
                        drop = candidates.Count == 0 ? beat : candidates.MaxBy(Jump);
                    }
                    beat += period;
                }
            }
        }

        // Фразы: сдвиг (0…7 тактов), на котором громкость тактов меняется чаще всего.
        var novelty = new double[8];
        for (var i = 1; i < levels.Count; i++) novelty[i % 8] += Math.Abs(levels[i] - levels[i - 1]);
        var phrase = 0;
        for (var q = 1; q < 8; q++) if (novelty[q] > novelty[phrase]) phrase = q; // при равенстве — меньший сдвиг

        return new MixStructure(tempo, downbeat, sure, phrase, introEnd, fadeStart, drop, energy, [.. levels], bass);
    }

    /// <summary>Насколько резко меняются громкость и бас между соседними тактами при начале тактов в <paramref name="from"/>.</summary>
    public static double SectionSharpness(Frames f, double from, double bar, double end, Func<double, int> index)
    {
        var start = from;
        while (start - bar >= 0) start -= bar;
        (double Level, double Bass)? previous = null;
        var total = 0.0;
        while (start + bar <= end)
        {
            int j0 = index(start), j1 = index(start + bar);
            if (j1 <= j0) break;
            double pw = 0, pb = 0;
            for (var j = j0; j < j1; j++)
            {
                double p = MathF.Pow(10, f.Db[j] / 10);
                pw += p;
                pb += p * f.BassShare[j];
            }
            var level = 10 * Math.Log10(pw / (j1 - j0) + 1e-12);
            var bassLevel = 10 * Math.Log10(pb / (j1 - j0) + 1e-12);
            if (previous is { } prev)
            {
                var d = Math.Abs(level - prev.Level) + 0.5 * Math.Abs(bassLevel - prev.Bass);
                total += d > 3 ? d * d : 0;
            }
            previous = (level, bassLevel);
            start += bar;
        }
        return total;
    }

    public static double Energy(Frames f, int a, int b, float body, double? bpm, double loudness)
    {
        if (b <= a + 10) return 1;
        // Атаки в секунду: пики потока выше медианы + полтора разброса.
        var slice = f.Flux[a..(b + 1)];
        var sorted = slice.OrderBy(v => v).ToArray();
        var median = sorted[sorted.Length / 2];
        var mad = sorted.Select(v => Math.Abs(v - median)).OrderBy(v => v).ToArray()[sorted.Length / 2];
        var threshold = median + 1.5f * mad;
        var onsets = 0;
        for (var j = 1; j < slice.Length - 1; j++)
            if (slice[j] > threshold && slice[j] >= slice[j - 1] && slice[j] > slice[j + 1]) onsets++;
        var seconds = slice.Length / f.Rate;
        var perSecond = onsets / Math.Max(seconds, 1);
        double bassSum = 0, bassCount = 0;
        for (var j = a; j <= b; j++)
            if (f.Db[j] > body - 6) { bassSum += f.BassShare[j]; bassCount++; }
        var bassShare = bassCount > 0 ? bassSum / bassCount : 0;
        static double N(double v, double lo, double hi) => Math.Clamp((v - lo) / (hi - lo), 0, 1);
        var tempo = bpm ?? 100;
        if (tempo > 150) tempo = Math.Max(tempo / 2, 130); // драм-н-бейс 174 ощущается как 87 с быстрыми хэтами
        var score = 0.35 * N(perSecond, 1.5, 7) + 0.25 * N(tempo, 75, 140) + 0.25 * N(loudness, -24, -7) + 0.15 * N(bassShare, 0.05, 0.45);
        return Math.Round((1 + 9 * score) * 10, MidpointRounding.AwayFromZero) / 10;
    }
}

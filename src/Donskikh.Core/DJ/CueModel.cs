using System.Text.Json;

namespace Donskikh.Core.DJ;

/// <summary>
/// Места hot cue выбирает модель, обученная на метках автора в Serato (перенос <c>CueModel</c> Mac 1.1.18; деревья решений).
/// Кандидаты — начала тактов; для каждого — вероятность, что автор поставил бы здесь метку. Файл модели общий с Mac
/// (<c>models/CueModel.json</c>), признаки повторяют обучение: порядок и формулы менять только вместе с моделью
/// (сверка — <c>CueModelTests</c> по эталонам обучения).
/// </summary>
public sealed class CueModel
{
    /// <summary>F — номер признака (−1 — лист), T — порог: признак ≤ порога — влево, V — значение листа.</summary>
    internal sealed record Tree(int[]? F, double[]? T, int[]? L, int[]? R, double[]? V)
    {
        public double Value(double[] x)
        {
            var node = 0;
            while (F![node] >= 0) node = x[F[node]] <= T![node] ? L![node] : R![node];
            return V![node];
        }

        /// <summary>Повреждённый файл не должен увести за границы массивов или зациклить обход: дети — всегда дальше родителя.</summary>
        public bool IsValid => F is { Length: > 0 } && T?.Length == F.Length && L?.Length == F.Length && R?.Length == F.Length && V?.Length == F.Length
            && Enumerable.Range(0, F.Length).All(i => F[i] < 0 || F[i] < FeatureCount && L[i] > i && R[i] > i && L[i] < F.Length && R[i] < F.Length);
    }

    internal sealed record Ensemble(double Base, Tree[]? Trees);
    private sealed record Contents(int Version, int Features, double Threshold, int GapBars, Ensemble[]? Ensembles);

    public const int FeatureCount = 70;
    /// <summary>Короче — мало тактов для признаков; длиннее (миксы на час и больше) модель не училась — там прежние правила.</summary>
    public const int MinBars = 20, MaxBars = 1_000;

    private static readonly Lazy<CueModel?> Loaded = new(() =>
    {
        try
        {
            using var stream = typeof(CueModel).Assembly.GetManifestResourceStream("CueModel.json");
            if (stream != null)
            {
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                if (Parse(memory.ToArray()) is { } model) return model;
            }
        }
        catch (IOException) { }
        AppLog.Warn("Модель меток не загружена — метки по прежним правилам");
        return null;
    });

    /// <summary>Модель из программы; null — файл не подходит (метки ставятся прежними правилами).</summary>
    public static CueModel? Shared => Loaded.Value;

    private readonly Contents _contents;
    private CueModel(Contents contents) => _contents = contents;

    public int GapBars => _contents.GapBars;

    public static CueModel? Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var c = JsonSerializer.Deserialize<Contents>(json, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            return c is { Version: 1, Features: FeatureCount, GapBars: > 0, Ensembles.Length: > 0 } && double.IsFinite(c.Threshold)
                && c.Ensembles.All(e => e?.Trees != null && e.Trees.All(t => t is { IsValid: true })) ? new CueModel(c) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Вероятность метки на такте с признаками <paramref name="x"/>.</summary>
    public double Probability(double[] x)
    {
        var sum = 0.0;
        foreach (var ensemble in _contents.Ensembles!)
        {
            var total = ensemble.Base;
            foreach (var tree in ensemble.Trees!) total += tree.Value(x);
            sum += 1 / (1 + Math.Exp(-total));
        }
        return sum / _contents.Ensembles.Length;
    }

    /// <summary>Такты для меток: от самых вероятных, не ближе <see cref="GapBars"/> друг к другу; <paramref name="allowed"/> — можно ли сюда.</summary>
    public IReadOnlyList<int> Choose(IReadOnlyList<double> probabilities, int limit = CuePoint.SlotCount, Func<int, bool>? allowed = null)
    {
        var result = new List<int>();
        foreach (var bar in Enumerable.Range(0, probabilities.Count).OrderByDescending(i => probabilities[i])) // равные — по порядку тактов
        {
            if (result.Count >= limit || !(probabilities[bar] >= _contents.Threshold)) break;
            if (result.All(x => Math.Abs(x - bar) >= GapBars) && (allowed?.Invoke(bar) ?? true)) result.Add(bar);
        }
        result.Sort();
        return result;
    }

    // ── Признаки ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Всё, что нужно модели о треке. <paramref name="PerBar"/> — по тактам от <paramref name="Downbeat"/>: громкость, доля баса,
    /// бочка, малый барабан, атаки и полосы спектра; <paramref name="Chroma"/> — 12 нот; <paramref name="Rules"/> — метки прежних
    /// правил на пустом треке, секунды.
    /// </summary>
    public sealed record Input(double Bpm, double Downbeat, double BarLength, int PhraseBar, double Energy, bool HasMap,
        IReadOnlyList<(string Kind, double Start)> Sections, double[][] PerBar, double[][] Chroma, IReadOnlyList<double> Rules);

    private static readonly string[] Kinds = ["intro", "main", "breakdown", "buildup", "drop", "outro"];

    /// <summary>Признаки каждого такта; пусто — тактов слишком мало или слишком много.</summary>
    public static double[][] Rows(Input input)
    {
        var n = input.PerBar.Length;
        if (n is < MinBars or > MaxBars || input.PerBar[0].Length is not (> 5 and var width) || !(input.BarLength > 0)) return [];
        var z = Standardized(input.PerBar);
        var silent = new double[12];
        var chroma = Enumerable.Range(0, n).Select(i => i < input.Chroma.Length ? input.Chroma[i] : silent).ToArray();
        var main = z.Select(r => r[..5]).ToArray();
        var bands = z.Select(r => r[5..]).ToArray();
        double[][] changes = [Novelty(main, 2), Novelty(main, 4), Novelty(main, 8), Novelty(bands, 4), Novelty(bands, 8), Novelty(chroma, 8)];
        var ranked = new[] { changes[1], changes[2], changes[4] }.Select(v => (Values: v, Ranks: Ranks(v))).ToArray();
        var (best, count) = Repetition(chroma);
        var starts = input.Sections.Select(s => (s.Kind, Bar: (s.Start - input.Downbeat) / input.BarLength)).ToArray();
        var rules = input.Rules.Select(t => (t - input.Downbeat) / input.BarLength).ToArray();
        // Суммы с начала — среднее любого отрезка тактов за одно вычитание.
        var sums = new double[n + 1][];
        sums[0] = new double[width];
        for (var i = 0; i < n; i++) sums[i + 1] = sums[i].Zip(z[i], (a, b) => a + b).ToArray();
        double[] Mean(int a, int b)
        {
            int from = Math.Max(a, 0), to = Math.Min(b, n);
            return to > from ? sums[to].Zip(sums[from], (x, y) => (x - y) / (to - from)).ToArray() : new double[width];
        }
        static double Modulo(int a, int q) => (a % q + q) % q;
        static double Nearest(int k, IEnumerable<double> places) => places.Aggregate(99.0, (m, p) => Math.Min(m, Math.Abs(k - p)));
        static double Top(double[] v, int from, int to) => from < to ? v[from..to].Max() : -9;

        return Enumerable.Range(0, n).Select(k =>
        {
            List<double> x = [k, n - k, (double)k / n, n, input.Bpm, input.Energy, input.HasMap ? 1 : 0];
            foreach (var q in (int[])[2, 4, 8, 16, 32]) x.Add(Modulo(k, q));
            foreach (var q in (int[])[4, 8, 16]) x.Add(Modulo(k - input.PhraseBar, q));
            foreach (var c in changes) x.Add(c[k]);
            foreach (var (values, ranks) in ranked)
            {
                x.Add(values[k] - Math.Max(Math.Max(Top(values, Math.Max(0, k - 4), k), Top(values, k + 1, Math.Min(n, k + 5))), -9));
                x.Add(ranks[k]);
            }
            foreach (var w in (int[])[1, 4, 8])
            {
                var next = Mean(k, k + w);
                var difference = next.Zip(Mean(k - w, k), (a, b) => a - b).ToArray();
                x.AddRange(difference[..5]);
                x.AddRange(next[..5]);
                x.Add(difference[5..].Sum(Math.Abs) / (width - 5));
            }
            x.Add(best[k]);
            x.Add(count[k] / n);
            foreach (var kind in Kinds) x.Add(Nearest(k, starts.Where(s => s.Kind == kind).Select(s => s.Bar)));
            x.Add(Nearest(k, starts.Select(s => s.Bar)));
            x.Add(Nearest(k, rules));
            return x.ToArray();
        }).ToArray();
    }

    /// <summary>Каждый столбец — к нулю и единичному разбросу.</summary>
    private static double[][] Standardized(double[][] rows)
    {
        if (rows.Length == 0) return rows;
        var result = rows.Select(r => new double[r.Length]).ToArray();
        for (var j = 0; j < rows[0].Length; j++)
        {
            double mean = 0, square = 0;
            foreach (var row in rows) mean += row[j];
            mean /= rows.Length;
            foreach (var row in rows) square += (row[j] - mean) * (row[j] - mean);
            var spread = Math.Sqrt(square / rows.Length) + 1e-9;
            for (var i = 0; i < rows.Length; i++) result[i][j] = (rows[i][j] - mean) / spread;
        }
        return result;
    }

    private static double[][] Unit(double[][] rows) => rows.Select(row =>
    {
        var norm = Math.Sqrt(row.Sum(v => v * v)) + 1e-9;
        return row.Select(v => v / norm).ToArray();
    }).ToArray();

    private static double Dot(double[] a, double[] b)
    {
        var sum = 0.0;
        for (var i = 0; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }

    /// <summary>Новизна на начале такта: <paramref name="w"/> тактов до него похожи между собой, после — тоже, а друг на друга — нет.</summary>
    private static double[] Novelty(double[][] rows, int w)
    {
        var u = Unit(Standardized(rows));
        var n = rows.Length;
        var result = new double[n];
        for (var b = w; b <= Math.Min(n - w, n - 1); b++)
        {
            var sum = 0.0;
            for (var i = b - w; i < b + w; i++)
            {
                sum += Dot(u[i], u[i]);
                for (var j = i + 1; j < b + w; j++) sum += (i < b == j < b ? 2 : -2) * Dot(u[i], u[j]);
            }
            result[b] = sum / (4 * w * w);
        }
        return result;
    }

    /// <summary>Место по убыванию (0 — самое большое; равные — по порядку тактов).</summary>
    private static double[] Ranks(double[] values)
    {
        var result = new double[values.Length];
        var rank = 0;
        foreach (var i in Enumerable.Range(0, values.Length).OrderByDescending(i => values[i])) result[i] = rank++;
        return result;
    }

    /// <summary>Повтор гармонии: насколько 8 тактов с этого места похожи на какие-нибудь 8 дальше и сколько таких мест.</summary>
    private static (double[] Best, double[] Count) Repetition(double[][] chroma)
    {
        const int length = 8;
        var u = Unit(chroma);
        var n = chroma.Length;
        double[] best = new double[n], count = new double[n];
        for (var lag = length; lag <= n - length; lag++)
        {
            var similar = new double[n - lag];
            for (var i = 0; i < similar.Length; i++) similar[i] = Dot(u[i], u[i + lag]);
            for (var start = 0; start <= similar.Length - length; start++)
            {
                var sum = 0.0;
                for (var i = start; i < start + length; i++) sum += similar[i];
                best[start] = Math.Max(best[start], sum / length);
                if (sum / length > 0.95) count[start]++;
            }
        }
        return (best, count);
    }
}

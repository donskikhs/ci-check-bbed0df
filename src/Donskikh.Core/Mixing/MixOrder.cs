using Donskikh.Core.Models;

namespace Donskikh.Core.Mixing;

/// <summary>
/// Порядок очереди для автосведения — перенос <c>MixOrder</c> (Mac 1.1.5): каждой паре треков — оценка перехода (темп,
/// тональность, энергия, строение), затем порядок с наибольшей суммой оценок соседних пар. Способ — как у автоматического
/// диджея Vande Veire &amp; De Bie и в Songate (MIT): жадный путь, затем перенос трека туда, где сумма растёт больше всего.
/// </summary>
public static class MixOrder
{
    public sealed record Item(double? Bpm, string? Camelot, double? Energy, bool ReliableGrid, bool HasDrop, bool HasBars)
    {
        public static Item From(Track track)
        {
            var structure = track.Analysis?.Structure;
            return new Item(
                track.MixTempo is { } b && b > 0 && double.IsFinite(b) ? b : null,
                TransitionPlanner.Key(track) is { } k ? Core.Camelot.FromKey(k) : null,
                structure?.Energy, track.Analysis?.HasReliableGrid ?? false, structure?.DropAt != null, structure?.HasBars ?? false);
        }
    }

    /// <summary>Насколько хорош переход a → b: больше — лучше.</summary>
    public static double Score(Item a, Item b, double maxTempoChange = 0.08)
    {
        var s = 0.0;
        if (a.Bpm is { } ta && b.Bpm is { } tb)
        {
            // Двойной и половинный темп сводятся (87 и 174).
            var gap = new[] { 1.0, 2.0, 0.5 }.Min(f => Math.Abs(tb * f / ta - 1));
            if (gap <= maxTempoChange)
            {
                s += 3 - 25 * gap;
                if (a.ReliableGrid && b.ReliableGrid) s += 0.5;
                if (b.HasDrop) s += 1;
                else if (a.HasBars && b.HasBars) s += 0.5;
            }
            else
            {
                s -= Math.Min(3, 10 * gap);
            }
            s -= 0.01 * Math.Abs(tb - ta);
        }
        if (a.Camelot is { } ka && b.Camelot is { } kb && PlanCurves.KeyDistance(ka, kb) is { } d)
            s += d == 0 ? 0.75 : d == 1 ? 0.5 : d == 2 ? 0 : -0.5;
        if (a.Energy is { } ea && b.Energy is { } eb)
        {
            // Энергия лучше растёт понемногу, чем прыгает.
            var step = eb - ea;
            if (step is >= 0 and <= 1.5) s += 0.2;
            s -= 0.15 * Math.Max(0, Math.Abs(step) - 1.5);
        }
        return s;
    }

    /// <summary>До скольких треков — точный поиск по полной таблице оценок «каждый с каждым».</summary>
    public const int ExactLimit = 300;
    /// <summary>Сколько ближайших по темпу соседей рассматривается для длинной очереди.</summary>
    public const int NeighbourWindow = 48;

    /// <summary>Сумма удачности переходов, если играть подряд.</summary>
    public static double Total(IReadOnlyList<Item> items, double maxTempoChange = 0.08)
    {
        var sum = 0.0;
        for (var i = 0; i + 1 < items.Count; i++) sum += Score(items[i], items[i + 1], maxTempoChange);
        return sum;
    }

    /// <summary>Порядок, который лучше нынешнего; null — нынешний уже не хуже найденного, и трогать его незачем.</summary>
    public static int[]? Better(IReadOnlyList<Item> items, int? first, double maxTempoChange = 0.08) =>
        Order(items, first, maxTempoChange) is { } order
        && Total(order.Select(i => items[i]).ToList(), maxTempoChange) > Total(items, maxTempoChange) + 1e-9 ? order : null;

    /// <summary>
    /// Порядок индексов; null — расчёт отменён. <paramref name="first"/> — трек, с которого путь начинается (играющий),
    /// он остаётся первым. Короткая очередь — таблица n², длинная — O(n) (только соседи по темпу).
    /// </summary>
    public static int[]? Order(IReadOnlyList<Item> items, int? first = null, double maxTempoChange = 0.08, Func<bool>? isCancelled = null)
    {
        var cancelled = isCancelled ?? (() => false);
        var n = items.Count;
        if (n < 3) return Enumerable.Range(0, n).ToArray();
        if (cancelled()) return null;
        return n <= ExactLimit ? ExactOrder(items, first, maxTempoChange, cancelled) : NeighbourOrder(items, first, maxTempoChange, cancelled);
    }

    /// <summary>Темп, приведённый к одной октаве (87 и 174 — рядом).</summary>
    public static double FoldedTempo(double? bpm) =>
        bpm is { } b && b > 0 && double.IsFinite(b) ? Math.Log2(b) % 1 : -1;

    public static int[]? NeighbourOrder(IReadOnlyList<Item> items, int? first, double maxTempoChange, Func<bool> cancelled)
    {
        var n = items.Count;
        var keys = items.Select(i => FoldedTempo(i.Bpm)).ToArray();
        var sorted = Enumerable.Range(0, n).OrderBy(i => keys[i]).ThenBy(i => i).ToArray();
        var position = new int[n];
        for (var p = 0; p < n; p++) position[sorted[p]] = p;
        var next = Enumerable.Range(0, n).Select(i => i + 1 < n ? i + 1 : -1).ToArray();
        var previous = Enumerable.Range(0, n).Select(i => i - 1).ToArray();
        var head = 0;
        void Take(int p)
        {
            if (previous[p] >= 0) next[previous[p]] = next[p]; else head = next[p];
            if (next[p] >= 0) previous[next[p]] = previous[p];
        }
        var path = new List<int>(n);
        var current = first ?? sorted[0];
        var candidates = new List<int>(NeighbourWindow);
        while (true)
        {
            path.Add(current);
            var p = position[current];
            Take(p);
            if (path.Count == n) break;
            if (path.Count % 256 == 0 && cancelled()) return null;
            candidates.Clear();
            int up = next[p], down = previous[p];
            while (candidates.Count < NeighbourWindow && (up >= 0 || down >= 0))
            {
                if (up >= 0) { candidates.Add(sorted[up]); up = next[up]; }
                if (down >= 0 && candidates.Count < NeighbourWindow) { candidates.Add(sorted[down]); down = previous[down]; }
            }
            if (candidates.Count == 0) candidates.Add(sorted[head]);
            var from = items[current];
            int best = candidates[0];
            var bestScore = double.NegativeInfinity;
            foreach (var c in candidates)
            {
                var value = Score(from, items[c], maxTempoChange);
                if (value > bestScore) { bestScore = value; best = c; }
            }
            current = best;
        }
        return [.. path];
    }

    public static int[]? ExactOrder(IReadOnlyList<Item> items, int? first, double maxTempoChange, Func<bool> cancelled)
    {
        var n = items.Count;
        var w = new double[n * n];
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < n; j++) w[i * n + j] = i == j ? -1e9 : Score(items[i], items[j], maxTempoChange);
            if (cancelled()) return null;
        }
        double W(int i, int j) => w[i * n + j];
        double Total(List<int> p) { var t = 0.0; for (var k = 0; k + 1 < p.Count; k++) t += W(p[k], p[k + 1]); return t; }

        var tries = first != null ? 1 : Math.Min(n, 32);
        var best = Enumerable.Range(0, n).ToList();
        var bestScore = double.NegativeInfinity;
        var from0 = first != null ? 1 : 0;
        for (var t = 0; t < tries; t++)
        {
            var start = first ?? t * n / tries;
            var path = new List<int> { start };
            var used = new bool[n];
            used[start] = true;
            for (var step = 1; step < n; step++)
            {
                var arg = -1;
                for (var j = 0; j < n; j++)
                    if (!used[j] && (arg < 0 || W(path[^1], j) > W(path[^1], arg))) arg = j;
                path.Add(arg);
                used[arg] = true;
            }
            var better = true;
            var passes = 0;
            while (better && passes < 50)
            {
                if (cancelled()) return null;
                better = false;
                passes++;
                for (var i = from0; i < n; i++)
                {
                    var x = path[i];
                    var outGain = (i > 0 ? W(path[i - 1], x) : 0) + (i + 1 < n ? W(x, path[i + 1]) : 0)
                                  - (i > 0 && i + 1 < n ? W(path[i - 1], path[i + 1]) : 0);
                    var rest = new List<int>(path);
                    rest.RemoveAt(i);
                    double gain = 0;
                    var at = -1;
                    for (var k = from0; k <= n - 1; k++)
                    {
                        var gained = (k > 0 ? W(rest[k - 1], x) : 0) + (k < n - 1 ? W(x, rest[k]) : 0)
                                     - (k > 0 && k < n - 1 ? W(rest[k - 1], rest[k]) : 0);
                        if (gained - outGain > gain + 1e-9) { gain = gained - outGain; at = k; }
                    }
                    if (at >= 0)
                    {
                        rest.Insert(at, x);
                        path = rest;
                        better = true;
                    }
                }
            }
            var value = Total(path);
            if (value > bestScore) { bestScore = value; best = path; }
            if (cancelled()) return null;
        }
        return [.. best];
    }
}

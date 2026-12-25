using Donskikh.Core.Mixing;

namespace Donskikh.Core.DJ;

/// <summary>
/// Где в треке меняется звук — по тактам (перенос <c>PhraseNovelty</c> Mac 1.1.18, метод Фута): граница части — такт, до
/// которого такты похожи между собой, после — тоже, а друг на друга — нет. По ней уточняются метки, поставленные правилами.
/// </summary>
public static class PhraseNovelty
{
    public const int KernelBars = 8, SearchBars = 4, PhraseStep = 4;
    public const double Minimum = 0.2;
    /// <summary>Метка на 9-м такте; ещё две — на 17-м и 25-м, если на 9-м метка есть и звук на этом такте меняется.</summary>
    public const int PhraseCueBars = 8;
    private static readonly int[] LaterCueBars = [16, 24];
    public const double LaterMinimum = 0.1;

    /// <summary>Новизна на начале каждого такта по их признакам (средние по такту); пусто — тактов мало.</summary>
    public static double[] Novelty(double[][] perBar)
    {
        const int w = KernelBars;
        if (perBar.Length < 2 * w) return [];
        var bars = perBar.Select(b => (double[])b.Clone()).ToArray();
        for (var j = 0; j < bars[0].Length; j++)
        {
            var mean = bars.Average(b => b[j]);
            var spread = Math.Sqrt(bars.Average(b => (b[j] - mean) * (b[j] - mean)));
            foreach (var b in bars) b[j] = spread > 0 ? (b[j] - mean) / spread : 0;
        }
        var norms = bars.Select(b => Math.Sqrt(b.Sum(v => v * v))).ToArray();
        double Similarity(int i, int j)
        {
            if (norms[i] <= 0 || norms[j] <= 0) return 0;
            var sum = 0.0;
            for (var k = 0; k < bars[i].Length; k++) sum += bars[i][k] * bars[j][k];
            return sum / (norms[i] * norms[j]);
        }
        var result = new double[bars.Length + 1];
        for (var boundary = w; boundary <= bars.Length - w; boundary++)
        {
            var sum = 0.0;
            for (var i = boundary - w; i < boundary + w; i++)
                for (var j = boundary - w; j < boundary + w; j++) sum += (i < boundary == j < boundary ? 1 : -1) * Similarity(i, j);
            result[boundary] = sum / (4 * w * w);
        }
        return result;
    }

    /// <summary>
    /// Метки сдвигаются к самой сильной границе на начале 4-тактовой фразы в пределах ±4 тактов; слабее <see cref="Minimum"/> —
    /// метка остаётся. Две метки, попавшие в одно место, — одна (первая по номеру кнопки).
    /// </summary>
    public static List<CuePoint> Refined(IReadOnlyList<CuePoint> cues, IReadOnlyList<double> novelty, double downbeat, double barLength, double duration)
    {
        if (novelty.Count == 0 || !(barLength > 0)) return [.. cues];
        var result = new List<CuePoint>();
        foreach (var source in cues.OrderBy(c => c.Slot))
        {
            var position = (source.Start - downbeat) / barLength;
            var best = -1;
            for (var k = Math.Max(0, (int)Math.Floor(position - SearchBars)); k <= Math.Min(novelty.Count - 1, (int)Math.Ceiling(position + SearchBars)); k++)
                if (k % PhraseStep == 0 && Math.Abs(k - position) <= SearchBars && novelty[k] >= Minimum && (best < 0 || novelty[k] > novelty[best])) best = k;
            var time = downbeat + best * barLength;
            var cue = best >= 0 && time >= 0 && time < duration ? source with { Start = time } : source;
            if (!result.Any(c => Math.Abs(c.Start - cue.Start) < 0.01)) result.Add(cue);
        }
        return result;
    }

    public static List<CuePoint> AddingPhraseCues(IReadOnlyList<CuePoint> planned, IReadOnlyList<CuePoint> existing, MixStructure structure,
        IReadOnlyList<TrackSections.Section> sections, long trackId, double duration, IReadOnlyList<double> novelty, (double Start, double End)? bounds = null)
    {
        List<CuePoint> result = [.. planned];
        if (!structure.HasBars || !(structure.BarLength > 0)) return result;
        Add(PhraseCueBars);
        var ninth = structure.BarTime(PhraseCueBars);
        if (!existing.Concat(result).Any(c => c.Kind == CueKind.Hot && Math.Abs(c.Start - ninth) < structure.BarLength / 4)) return result;
        foreach (var bar in LaterCueBars)
            if (bar < novelty.Count && novelty[bar] >= LaterMinimum) Add(bar);
        return result;

        // Метка на начале такта, если ближе 4 тактов нет другой и есть свободная кнопка.
        void Add(int bar)
        {
            var time = structure.BarTime(bar);
            var hot = existing.Concat(result).Where(c => c.Kind == CueKind.Hot).ToList();
            if (!(time < duration) || bounds is { } b && (time < b.Start || time > b.End)
                || hot.Any(c => Math.Abs(c.Start - time) < 4 * structure.BarLength)) return;
            var slot = Enumerable.Range(0, CuePoint.SlotCount).Except(hot.Select(c => c.Slot)).DefaultIfEmpty(-1).First();
            if (slot < 0) return;
            result.Add(AutoHotCues.Cue(trackId, slot, time, sections.LastOrDefault(s => s.Start <= time + 0.01)?.Kind ?? TrackSections.Kind.Main));
            result.Sort((x, y) => x.Slot.CompareTo(y.Slot));
        }
    }
}

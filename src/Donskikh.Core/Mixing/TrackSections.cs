namespace Donskikh.Core.Mixing;

/// <summary>
/// Части трека для показа на волне (перенос <c>TrackSections</c> Mac 1.1.14): вступление, основная часть, брейк, подъём,
/// дроп, концовка. Строятся из уже посчитанного <see cref="MixStructure"/>, файл заново не читается. Плюс правка руками:
/// граница тянется, часть делится, меняет вид; разметка руками хранится в строении целиком.
/// </summary>
public static class TrackSections
{
    public enum Kind { Intro, Main, Breakdown, Buildup, Drop, Outro }

    public sealed record Section(Kind Kind, double Start, double End);

    /// <summary>Имя в строке базы — как на Mac (rawValue).</summary>
    public static string Code(Kind kind) => kind switch
    {
        Kind.Intro => "intro", Kind.Main => "main", Kind.Breakdown => "breakdown",
        Kind.Buildup => "buildup", Kind.Drop => "drop", _ => "outro",
    };

    public static Kind? FromCode(string code) => code switch
    {
        "intro" => Kind.Intro, "main" => Kind.Main, "breakdown" => Kind.Breakdown,
        "buildup" => Kind.Buildup, "drop" => Kind.Drop, "outro" => Kind.Outro, _ => null,
    };

    public static string Title(Kind kind) => kind switch
    {
        Kind.Intro => Localizer.T("Вступление"),
        Kind.Main => Localizer.T("Основная часть"),
        Kind.Breakdown => Localizer.T("Брейк"),
        Kind.Buildup => Localizer.T("Подъём"),
        Kind.Drop => Localizer.T("Дроп"),
        _ => Localizer.T("Концовка"),
    };

    /// <summary>Бас такта (0…9) не выше этого — «без баса».</summary>
    public const byte LowBass = 5;
    /// <summary>Бас такта не ниже этого — полный.</summary>
    public const byte FullBass = 7;
    public const int MinBreakBars = 4;
    public const int DropBars = 8;
    /// <summary>Самая короткая часть после правки, секунды.</summary>
    public const double MinLength = 0.5;

    /// <summary>Части от <paramref name="cueIn"/> до <paramref name="cueOut"/> подряд; null — строения нет.</summary>
    public static IReadOnlyList<Section>? Sections(MixStructure? s, double cueIn, double cueOut)
    {
        if (s == null || !(cueOut > cueIn)) return null;
        if (s.Manual is { Count: > 0 } manual) return Fitted(manual, cueIn, cueOut);
        var introEnd = Math.Min(Math.Max(s.IntroEnd, cueIn), cueOut);
        var fadeStart = Math.Min(Math.Max(s.FadeStart, introEnd), cueOut);
        var kinds = new List<(Kind, double, double)>();
        if (introEnd - cueIn >= 1) kinds.Add((Kind.Intro, cueIn, introEnd));
        if (s.HasBars && s.BarLength > 0 && (s.Bars.Length == s.Bass.Length || s.Bass.Length == 0))
            kinds.AddRange(Body(s, introEnd, fadeStart));
        else if (fadeStart > introEnd)
        {
            if (s.DropAt is { } dropAt && dropAt > introEnd && dropAt < fadeStart)
            {
                var length = s.GridBpm > 0 ? DropBars * 240 / s.GridBpm : 16;
                var dropEnd = Math.Min(dropAt + length, fadeStart);
                kinds.Add((Kind.Main, introEnd, dropAt));
                kinds.Add((Kind.Drop, dropAt, dropEnd));
                if (dropEnd < fadeStart) kinds.Add((Kind.Main, dropEnd, fadeStart));
            }
            else kinds.Add((Kind.Main, introEnd, fadeStart));
        }
        if (cueOut - fadeStart >= 1) kinds.Add((Kind.Outro, fadeStart, cueOut));
        return Merged(kinds.Select(k => new Section(k.Item1, k.Item2, k.Item3)).ToList());
    }

    private static List<(Kind, double, double)> Body(MixStructure s, double from, double to)
    {
        if (!(to > from)) return [];
        var bar = s.BarLength;
        var count = s.Bars.Length;
        int BarIndex(double t) => (int)Math.Round((t - s.Downbeat) / bar, MidpointRounding.AwayFromZero);
        var first = Math.Max(BarIndex(from), 0);
        var last = Math.Min(BarIndex(to), count);
        var labels = Enumerable.Repeat(Kind.Main, Math.Max(count, 0)).ToArray();
        if (s.Bass.Length > 0 && first < last)
        {
            var i = first;
            while (i < last)
            {
                if (s.Bass[i] > LowBass) { i++; continue; }
                var j = i;
                while (j < last && s.Bass[j] <= LowBass) j++;
                if (j - i >= MinBreakBars)
                {
                    for (var k = i; k < j; k++) labels[k] = Kind.Breakdown;
                    var length = j - i;
                    if (length >= 8)
                    {
                        var head = 0; for (var k = i; k < i + 4; k++) head += s.Bars[k];
                        var tail = 0; for (var k = j - 4; k < j; k++) tail += s.Bars[k];
                        if (tail >= head + 4)
                            for (var k = j - (length >= 16 ? 8 : 4); k < j; k++) labels[k] = Kind.Buildup;
                    }
                    if (j < last && s.Bass[j] >= FullBass)
                        for (var k = j; k < Math.Min(j + DropBars, last); k++) labels[k] = Kind.Drop;
                }
                i = j;
            }
        }
        if (s.DropAt is { } dropAt && dropAt >= from && dropAt < to)
        {
            var d = Math.Max(BarIndex(dropAt), first);
            if (d < last) for (var k = d; k < Math.Min(d + DropBars, last); k++) labels[k] = Kind.Drop;
        }
        var result = new List<(Kind Kind, double Start, double End)>();
        double Time(int index) => Math.Min(Math.Max(s.BarTime(index), from), to);
        var cursor = from;
        var b = first;
        while (b < last)
        {
            var e = b;
            while (e < last && labels[e] == labels[b]) e++;
            var start = b == first ? from : Time(b);
            var end = e == last ? to : Time(e);
            if (start > cursor) result.Add((Kind.Main, cursor, start));
            if (end > start) result.Add((labels[b], start, end));
            cursor = Math.Max(cursor, end);
            b = e;
        }
        if (cursor < to) result.Add((Kind.Main, cursor, to));
        if (s.DropAt is { } drop && drop > from && drop < to)
        {
            var index = result.FindIndex(r => r.Kind == Kind.Drop && Math.Abs(r.Start - drop) < bar / 2);
            if (index > 0)
            {
                result[index] = result[index] with { Start = drop };
                result[index - 1] = result[index - 1] with { End = drop };
            }
        }
        return result.Select(r => (r.Kind, r.Start, r.End)).ToList();
    }

    private static List<Section> Merged(IEnumerable<Section> sections, bool joining = true)
    {
        var output = new List<Section>();
        foreach (var section in sections.Where(x => x.End - x.Start >= 0.05))
        {
            if (joining && output.Count > 0 && output[^1].Kind == section.Kind && Math.Abs(output[^1].End - section.Start) < 0.05)
                output[^1] = output[^1] with { End = section.End };
            else output.Add(section);
        }
        return output;
    }

    /// <summary>Начала 8-тактовых фраз в участке (линии на волне); больше <paramref name="maxLines"/> — не показываются.</summary>
    public static IReadOnlyList<double> PhraseStarts(MixStructure? s, double from, double to, int maxLines)
    {
        if (s is not { HasBars: true } || s.BarLength <= 0 || !(to > from)) return [];
        var phrase = 8 * s.BarLength;
        var origin = s.BarTime(s.PhraseBar);
        var first = (int)Math.Ceiling((from - origin) / phrase);
        var last = (int)Math.Floor((to - origin) / phrase);
        if (last < first || last - first + 1 > maxLines) return [];
        return Enumerable.Range(first, last - first + 1).Select(n => origin + n * phrase).ToList();
    }

    /// <summary>Ближайшее начало такта в пределах <paramref name="lo"/>…<paramref name="hi"/>; нет тактов — как есть.</summary>
    public static double SnapToBar(double time, MixStructure? s, double lo, double hi, bool enabled)
    {
        var clamped = Math.Min(Math.Max(time, lo), hi);
        if (!enabled || s is not { HasBars: true } || s.BarLength <= 0) return clamped;
        var snapped = s.Downbeat + Math.Round((clamped - s.Downbeat) / s.BarLength, MidpointRounding.AwayFromZero) * s.BarLength;
        return Math.Min(Math.Max(snapped, lo), hi);
    }

    /// <summary>Части подряд от cueIn до cueOut: края подтянуты, пустые убраны; одинаковые соседи не сливаются.</summary>
    public static IReadOnlyList<Section> Fitted(IEnumerable<Section> sections, double cueIn, double cueOut)
    {
        var output = sections.OrderBy(x => x.Start)
            .Select(x => new Section(x.Kind, Math.Min(Math.Max(x.Start, cueIn), cueOut), Math.Min(Math.Max(x.End, cueIn), cueOut)))
            .Where(x => x.End > x.Start).ToList();
        if (output.Count == 0) return [new Section(Kind.Main, cueIn, cueOut)];
        // Подряд: каждая начинается там, где кончилась предыдущая; целиком внутри предыдущей — выпадает (аудит 08.12:
        // раньше её конец становился началом следующей, и части наезжали друг на друга — «0–100, 20–200»).
        var chained = new List<Section>();
        var cursor = cueIn;
        foreach (var x in output)
        {
            if (x.End <= cursor) continue;
            chained.Add(x with { Start = cursor });
            cursor = x.End;
        }
        chained[^1] = chained[^1] with { End = cueOut };
        return Merged(chained.Where(x => x.End > x.Start), joining: false);
    }

    private static List<Section> JoiningNeighbours(IReadOnlyList<Section> sections, double time)
    {
        var output = sections.ToList();
        var i = output.FindIndex(x => Math.Abs(x.Start - time) < 0.05);
        if (i < 0) return output;
        if (i + 1 < output.Count && output[i + 1].Kind == output[i].Kind)
        {
            output[i] = output[i] with { End = output[i + 1].End };
            output.RemoveAt(i + 1);
        }
        if (i > 0 && output[i - 1].Kind == output[i].Kind)
        {
            output[i - 1] = output[i - 1] with { End = output[i].End };
            output.RemoveAt(i);
        }
        return output;
    }

    /// <summary>
    /// Части, поправленные на звучании cueIn…cueOut, вставляются в прежнюю разметку (она шире — например, сделана на
    /// полной версии трека): вне окна — прежние части; разрезанная краем часть продолжается, если вид у края тот же.
    /// </summary>
    public static IReadOnlyList<Section> Merging(IReadOnlyList<Section> visible, IReadOnlyList<Section> stored, double cueIn, double cueOut)
    {
        if (visible.Count == 0 || stored.Count == 0) return visible.Count == 0 ? stored : visible;
        var left = new List<Section>();
        var right = new List<Section>();
        foreach (var part in stored.OrderBy(x => x.Start))
        {
            if (part.Start < cueIn) left.Add(part with { End = Math.Min(part.End, cueIn) });
            if (part.End > cueOut) right.Add(part with { Start = Math.Max(part.Start, cueOut) });
        }
        var output = visible.ToList();
        if (left.Count > 0 && left[^1].End >= cueIn - 0.05 && output[0].Kind == left[^1].Kind
            && stored.Any(x => x.Kind == left[^1].Kind && x.Start < cueIn - 0.05 && x.End > cueIn + 0.05))
        {
            output[0] = output[0] with { Start = left[^1].Start };
            left.RemoveAt(left.Count - 1);
        }
        if (right.Count > 0 && right[0].Start <= cueOut + 0.05 && output[^1].Kind == right[0].Kind
            && stored.Any(x => x.Kind == right[0].Kind && x.Start < cueOut - 0.05 && x.End > cueOut + 0.05))
        {
            output[^1] = output[^1] with { End = right[0].End };
            right.RemoveAt(0);
        }
        return left.Concat(output).Concat(right).Where(x => x.End - x.Start >= 0.05).ToList();
    }

    /// <summary>Граница между частями index−1 и index — на time (не ближе MinLength к соседним границам).</summary>
    public static IReadOnlyList<Section> MovingBoundary(IReadOnlyList<Section> sections, int index, double time)
    {
        if (index <= 0 || index >= sections.Count) return sections;
        var lo = sections[index - 1].Start + MinLength;
        var hi = sections[index].End - MinLength;
        if (hi < lo) return sections;
        var t = Math.Min(Math.Max(time, lo), hi);
        var output = sections.ToList();
        output[index - 1] = output[index - 1] with { End = t };
        output[index] = output[index] with { Start = t };
        return output;
    }

    /// <summary>Часть, в которую попадает time (на границе — правая).</summary>
    public static int? IndexAt(double time, IReadOnlyList<Section> sections)
    {
        for (var i = sections.Count - 1; i >= 0; i--) if (sections[i].Start <= time) return i;
        return sections.Count == 0 ? null : 0;
    }

    /// <summary>Участок from…to становится частью kind (соседние укорачиваются, внутри — заменяются).</summary>
    public static IReadOnlyList<Section> Setting(Kind kind, double from, double to, IReadOnlyList<Section> sections)
    {
        if (sections.Count == 0) return sections;
        var a = Math.Max(Math.Min(from, to), sections[0].Start);
        var b = Math.Min(Math.Max(from, to), sections[^1].End);
        if (b - a < MinLength / 2) return sections;
        var output = new List<Section>();
        foreach (var x in sections)
        {
            if (x.End <= a || x.Start >= b) { output.Add(x); continue; }
            if (x.Start < a) output.Add(x with { End = a });
            if (x.End > b) output.Add(x with { Start = b });
        }
        output.Add(new Section(kind, a, b));
        return JoiningNeighbours(Fitted(output, sections[0].Start, sections[^1].End), a);
    }

    /// <summary>Часть index — другого вида (сливается с соседями того же вида).</summary>
    public static IReadOnlyList<Section> ChangingKind(IReadOnlyList<Section> sections, int index, Kind kind)
    {
        if (index < 0 || index >= sections.Count) return sections;
        var output = sections.ToList();
        output[index] = output[index] with { Kind = kind };
        var start = output[index].Start;
        return JoiningNeighbours(Fitted(output, sections[0].Start, sections[^1].End), start);
    }

    /// <summary>Часть, в которую попадает time, делится на две того же вида (выделяется вторая).</summary>
    public static (IReadOnlyList<Section> Sections, int Selected)? Splitting(IReadOnlyList<Section> sections, double time)
    {
        if (IndexAt(time, sections) is not { } i) return null;
        var x = sections[i];
        if (time - x.Start < MinLength || x.End - time < MinLength) return null;
        var output = sections.ToList();
        output[i] = x with { End = time };
        output.Insert(i + 1, new Section(x.Kind, time, x.End));
        return (output, i + 1);
    }

    /// <summary>Границы для автосведения из частей: конец вступления, начало концовки, первый дроп.</summary>
    public static MixStructure.Marks MarksOf(IReadOnlyList<Section> sections, double cueIn, double cueOut)
    {
        var introEnd = sections.Count > 0 && sections[0].Kind == Kind.Intro ? sections[0].End : cueIn;
        var fadeStart = sections.Count > 0 && sections[^1].Kind == Kind.Outro ? sections[^1].Start : cueOut;
        var drop = sections.FirstOrDefault(x => x.Kind == Kind.Drop)?.Start;
        return new MixStructure.Marks(introEnd, fadeStart, drop);
    }
}

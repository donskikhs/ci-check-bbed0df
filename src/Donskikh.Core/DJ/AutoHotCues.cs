using Donskikh.Core.Mixing;

namespace Donskikh.Core.DJ;

/// <summary>
/// Hot cue на начала частей трека (перенос <c>AutoHotCues</c> Mac 1.1.17–1.1.18, идея автора № 13). Метки автора не трогаются
/// никогда: новые занимают только пустые ячейки, а начало части, где уже стоит метка (ближе одной доли), пропускается.
/// </summary>
public static class AutoHotCues
{
    /// <summary>
    /// Цвета по номеру ячейки — как у автора в Serato, но синий и жёлтый разведены: 4 — зелёный, 5 — жёлтый
    /// (в <see cref="CuePoint.DefaultColors"/> наоборот).
    /// </summary>
    public static readonly IReadOnlyList<string> Colors = ["CC0000", "CC8800", "0000CC", "00CC00", "CCCC00", "CC00CC", "00CCCC", "8800CC"];

    /// <summary>Частей больше, чем пустых ячеек, — сначала эти.</summary>
    private static readonly TrackSections.Kind[] Priority =
        [TrackSections.Kind.Drop, TrackSections.Kind.Breakdown, TrackSections.Kind.Intro, TrackSections.Kind.Outro, TrackSections.Kind.Buildup, TrackSections.Kind.Main];

    /// <summary>Новые метки для пустых ячеек. <paramref name="existing"/> — метки трека, в том числе прочитанные из тегов Serato.</summary>
    public static IReadOnlyList<CuePoint> Plan(IReadOnlyList<TrackSections.Section> sections, IReadOnlyList<CuePoint> existing, long trackId,
        double? bpm, double? beatOffset, double duration) => Planned(sections, existing, trackId, bpm, beatOffset, duration).Select(p => p.Cue).ToList();

    /// <summary>Метка раньше начала звучания не больше чем на это — не ошибка (первый удар на волосок раньше).</summary>
    private const double SoundLead = 0.1;

    private static bool IsAudible(double time, (double Start, double End)? bounds, double duration) =>
        double.IsFinite(time) && time >= 0 && time < duration && (bounds is not { } b || time >= b.Start - SoundLead && time <= b.End);

    internal static CuePoint Cue(long trackId, int slot, double time, TrackSections.Kind kind) => new()
    {
        TrackId = trackId, Kind = CueKind.Hot, Slot = slot, Start = time, Name = TrackSections.Title(kind), Color = Colors[slot],
    };

    /// <summary>
    /// Метки по правилам (Mac 1.1.18): начала частей → сдвиг к смене звука на фразе → 9-й, 17-й и 25-й такты. Части, поправленные
    /// руками, не сдвигаются и ничем не дополняются. Метка, ушедшая за край звучания, встаёт ровно на начало своей части, а если и
    /// оно за краем — не ставится.
    /// </summary>
    public static IReadOnlyList<CuePoint> ByRules(IReadOnlyList<TrackSections.Section> sections, MixStructure? structure, IReadOnlyList<double> novelty,
        IReadOnlyList<CuePoint> existing, long trackId, double? bpm, double? beatOffset, double duration, (double Start, double End)? bounds = null)
    {
        var plan = Planned(sections, existing, trackId, bpm, beatOffset, duration);
        var origins = plan.ToDictionary(p => p.Cue.Slot, p => p.Origin);
        var planned = plan.Select(p => p.Cue).ToList();
        if (structure is { Manual: null })
        {
            if (structure.HasBars) planned = PhraseNovelty.Refined(planned, novelty, structure.Downbeat, structure.BarLength, duration);
            var left = planned.Select(c => c.Slot).ToHashSet();
            foreach (var slot in origins.Keys.Where(s => !left.Contains(s)).ToList()) origins.Remove(slot); // кнопку убранного дубля займёт другая метка
            planned = PhraseNovelty.AddingPhraseCues(planned, existing, structure, sections, trackId, duration, novelty, bounds);
        }
        var inside = new List<CuePoint>();
        foreach (var cue in planned)
            if (IsAudible(cue.Start, bounds, duration)) inside.Add(cue);
            else if (origins.TryGetValue(cue.Slot, out var origin) && IsAudible(origin, bounds, duration)) inside.Add(cue with { Start = origin });
        return WithoutDuplicates(inside, existing, bpm);
    }

    /// <summary>Метки по обученной модели: на пустые кнопки, не ближе 4 тактов к уже стоящим, в границах звучания.</summary>
    public static IReadOnlyList<CuePoint> ByModel(CueModel model, IReadOnlyList<double> probabilities, MixStructure structure,
        IReadOnlyList<TrackSections.Section> sections, IReadOnlyList<CuePoint> existing, long trackId, double duration, (double Start, double End)? bounds = null)
    {
        var hot = existing.Where(c => c.Kind == CueKind.Hot).ToList();
        var free = Enumerable.Range(0, CuePoint.SlotCount).Except(hot.Select(c => c.Slot)).ToList();
        // Полтакта запаса: своя метка на слове или на соседней доле не должна открыть место рядом с собой.
        var near = (model.GapBars - 0.5) * structure.BarLength;
        var bars = model.Choose(probabilities, free.Count, bar =>
            structure.BarTime(bar) is var time && IsAudible(time, bounds, duration) && hot.All(c => Math.Abs(c.Start - time) >= near));
        return free.Zip(bars, (slot, bar) =>
        {
            var time = structure.BarTime(bar);
            return Cue(trackId, slot, time, (sections.LastOrDefault(s => s.Start <= time + 0.01) ?? sections.FirstOrDefault())?.Kind ?? TrackSections.Kind.Main);
        }).ToList();
    }

    /// <summary>После всех сдвигов: новая метка не встаёт на уже стоящую и на соседнюю новую. Ближе одной доли — лишняя.</summary>
    public static IReadOnlyList<CuePoint> WithoutDuplicates(IReadOnlyList<CuePoint> planned, IReadOnlyList<CuePoint> existing, double? bpm)
    {
        var tolerance = bpm is > 0 and var tempo && double.IsFinite(tempo) ? 60 / tempo : 0.5;
        var taken = existing.Where(c => c.Kind == CueKind.Hot).Select(c => c.Start).ToList();
        var result = new List<CuePoint>();
        foreach (var cue in planned)
        {
            if (taken.Any(t => Math.Abs(t - cue.Start) < tolerance)) continue;
            taken.Add(cue.Start);
            result.Add(cue);
        }
        return result;
    }

    /// <summary>Origin — начало части до привязки к доле.</summary>
    private static List<(CuePoint Cue, double Origin)> Planned(IReadOnlyList<TrackSections.Section> sections, IReadOnlyList<CuePoint> existing, long trackId,
        double? bpm, double? beatOffset, double duration)
    {
        var hot = existing.Where(c => c.Kind == CueKind.Hot).ToList();
        var free = Enumerable.Range(0, CuePoint.SlotCount).Except(hot.Select(c => c.Slot)).ToList();
        if (free.Count == 0 || !(duration > 0)) return [];
        double? period = bpm is { } tempo && double.IsFinite(tempo) && tempo > 0 ? 60 / tempo : null;
        var tolerance = period ?? 0.5;
        var candidates = new List<(TrackSections.Kind Kind, double Time, double Origin)>();
        foreach (var section in sections.OrderBy(s => s.Start))
        {
            if (!double.IsFinite(section.Start) || section.Start < 0 || section.Start >= duration) continue;
            var time = section.Start;
            if (period is { } beat && beatOffset is { } offset && double.IsFinite(offset))
                time = offset + Math.Round((time - offset) / beat, MidpointRounding.AwayFromZero) * beat;
            time = Math.Clamp(time, 0, Math.Max(duration - 0.001, 0));
            if (hot.Any(c => Math.Abs(c.Start - time) < tolerance) || candidates.Any(c => Math.Abs(c.Time - time) < tolerance)) continue;
            candidates.Add((section.Kind, time, section.Start));
        }
        if (candidates.Count > free.Count)
            candidates = candidates.OrderBy(c => Array.IndexOf(Priority, c.Kind)).ThenBy(c => c.Time).Take(free.Count).OrderBy(c => c.Time).ToList();
        return free.Zip(candidates, (slot, c) => (Cue(trackId, slot, c.Time, c.Kind), c.Origin)).ToList();
    }
}

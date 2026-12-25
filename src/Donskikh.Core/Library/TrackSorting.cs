using Donskikh.Core.Models;

namespace Donskikh.Core.Library;

/// <summary>
/// Сортировки для сведения — как <c>TrackSortPreset</c> macOS-версии (14.11.2026): по возрастанию
/// и по убыванию; второй признак идёт в том же направлении; треки без тональности или BPM —
/// в конце при любом направлении.
/// </summary>
public static class TrackSorting
{
    /// <summary>Темп для сортировки; <c>null</c> — нет BPM.</summary>
    public static double? TempoKey(Track t) => t.Bpm is > 0 ? t.Bpm.Value : null;

    /// <summary>Позиция на круге (1A=2, 1B=3 … 12B=25); <c>null</c> — нет тональности.</summary>
    public static double? HarmonicKey(Track t)
    {
        var key = Camelot.HarmonicSortKey(t.CamelotKey);
        return key >= 1_000 ? null : key;
    }

    /// <summary>Сначала тональность по кругу (1A, 1B, 2A…), внутри — по BPM.</summary>
    public static IEnumerable<Track> KeyThenTempo(IEnumerable<Track> tracks, bool descending = false) =>
        By(By(tracks.OrderBy(t => 0), HarmonicKey, descending), TempoKey, descending);

    /// <summary>Сначала BPM, при равном темпе — по тональности.</summary>
    public static IEnumerable<Track> TempoThenKey(IEnumerable<Track> tracks, bool descending = false) =>
        By(By(tracks.OrderBy(t => 0), TempoKey, descending), HarmonicKey, descending);

    private static IOrderedEnumerable<Track> By(IOrderedEnumerable<Track> source, Func<Track, double?> key, bool descending)
    {
        var withMissingLast = source.ThenBy(t => key(t) is null ? 1 : 0);
        return descending ? withMissingLast.ThenByDescending(key) : withMissingLast.ThenBy(key);
    }
}

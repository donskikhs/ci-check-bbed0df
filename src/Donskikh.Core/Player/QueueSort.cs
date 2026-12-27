using Donskikh.Core.Models;

namespace Donskikh.Core.Player;

/// <summary>Порядок сортировки очереди (просьба тестера 27.12).</summary>
public enum QueueSortKey { Bpm, Key, Title, Artist }

/// <summary>Сортировка следующих треков очереди: сыгранное и играющий остаются на местах.</summary>
public static class QueueSort
{
    /// <summary>
    /// Новый порядок следующих треков для <see cref="PlaybackQueue.ReorderUpcoming"/>. Выделено две строки и больше —
    /// сортируются они между собой на своих местах, иначе всё, что после играющего. null — менять нечего.
    /// </summary>
    public static IReadOnlyList<int>? Order(IReadOnlyList<Track> queue, int? current, IReadOnlyCollection<int> selected, QueueSortKey key)
    {
        var start = (current ?? -1) + 1;
        var places = Places(queue.Count, current, selected);
        if (places.Count < 2) return null;
        var sorted = Sorted(places, i => queue[i], key);
        if (sorted.SequenceEqual(places)) return null;
        var order = Enumerable.Range(0, queue.Count - start).ToArray();
        for (var n = 0; n < places.Count; n++) order[places[n] - start] = sorted[n] - start;
        return order;
    }

    /// <summary>Какие строки будут отсортированы.</summary>
    public static IReadOnlyList<int> Places(int count, int? current, IReadOnlyCollection<int> selected)
    {
        var start = (current ?? -1) + 1;
        return selected.Count > 1
            ? selected.Where(i => i >= start && i < count).Distinct().Order().ToList()
            : Enumerable.Range(start, Math.Max(0, count - start)).ToList();
    }

    /// <summary>Равные — в прежнем порядке, без темпа или тональности — в конце.</summary>
    private static List<int> Sorted(IReadOnlyList<int> places, Func<int, Track> track, QueueSortKey key) => (key switch
    {
        QueueSortKey.Bpm => places.OrderBy(i => track(i).MixBpm is > 0 and var bpm ? Math.Round(bpm) : double.MaxValue),
        QueueSortKey.Key => places.OrderBy(i => KeyRank(track(i).CamelotKey)),
        QueueSortKey.Artist => places.OrderBy(i => track(i).DisplayArtist, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(i => track(i).DisplayTitle, StringComparer.CurrentCultureIgnoreCase),
        _ => places.OrderBy(i => track(i).DisplayTitle, StringComparer.CurrentCultureIgnoreCase),
    }).ToList();

    /// <summary>По кругу Camelot: 1A, 1B, 2A … 12B.</summary>
    internal static int KeyRank(string? camelot) =>
        camelot is { Length: 2 or 3 } && int.TryParse(camelot.AsSpan(0, camelot.Length - 1), out var n) && n is >= 1 and <= 12
            ? n * 2 + (char.ToUpperInvariant(camelot[^1]) == 'B' ? 1 : 0) : int.MaxValue;
}

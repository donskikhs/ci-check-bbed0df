using Donskikh.Core.Models;

namespace Donskikh.Core.Player;

/// <summary>
/// Очередь из списка, в котором трек может стоять несколько раз. В очереди он один, и важно, который: начинается она со
/// строки, по которой щёлкнули, а дальше идёт то, что под ней. Поэтому из повторов остаётся ближайший вниз от неё, а если
/// ниже его нет — первый сверху. В списке без повторов порядок тот же, что на экране.
/// </summary>
public static class QueueFromList
{
    public static (List<Track> Tracks, int Index) Build(IReadOnlyList<Track> list, int at)
    {
        var kept = new Dictionary<long, int>();
        for (var i = at; i < list.Count; i++) kept.TryAdd(list[i].Id, i);
        for (var i = 0; i < at; i++) kept.TryAdd(list[i].Id, i);
        var places = kept.Values.Order().ToList();
        return (places.Select(i => list[i]).ToList(), places.IndexOf(at));
    }

    /// <summary>
    /// Очередь собрана из этого списка: тот же порядок, каждый трек один раз (какой из повторов остался, зависит от строки
    /// запуска), и не хватает в ней разве что пропавших на диске.
    /// </summary>
    public static bool IsFrom(IReadOnlyList<Track> list, IReadOnlyList<Track> queue)
    {
        var at = 0;
        foreach (var track in list)
            if (at < queue.Count && queue[at].Id == track.Id) at++;
        if (at < queue.Count) return false;
        var queued = queue.Select(t => t.Id).ToHashSet();
        return queued.Count == queue.Count && list.All(t => t.IsMissing || queued.Contains(t.Id));
    }

    /// <summary>
    /// Очередь для изменившегося плейлиста: дальше играет то, что стоит в нём под играющим треком. Играющего в плейлисте больше
    /// нет — он остаётся там, где стоял: после ближайшего сыгранного соседа. null — играть нечего.
    /// </summary>
    public static (List<Track> Tracks, int Index)? Follow(IReadOnlyList<Track> list, IReadOnlyList<Track> queue, int current)
    {
        if (list.Count == 0 || current < 0 || current >= queue.Count) return null;
        var (row, place) = PlaceOfPlaying(list, queue, current);
        return row is { } at ? Build(list, at) : Build([.. list.Take(place), queue[current], .. list.Skip(place)], place);
    }

    /// <summary>
    /// Где играющий трек в списке: его строка и место сразу за ним. Строки нет (трек играет не из этого списка или его убрали) —
    /// null и место после ближайшего сыгранного соседа.
    /// </summary>
    public static (int? Row, int After) PlaceOfPlaying(IReadOnlyList<Track> list, IReadOnlyList<Track> queue, int current)
    {
        var playing = queue[current];
        var before = current > 0 ? queue[current - 1].Id : (long?)null;
        var after = current + 1 < queue.Count ? queue[current + 1].Id : (long?)null;
        // Трек стоит в плейлисте не раз — играет та строка, у которой прежние соседи.
        var at = Enumerable.Range(0, list.Count).Where(i => list[i].Id == playing.Id)
            .OrderByDescending(i => (i > 0 && list[i - 1].Id == before ? 1 : 0) + (i + 1 < list.Count && list[i + 1].Id == after ? 1 : 0))
            .Cast<int?>().FirstOrDefault();
        if (at is { } row) return (row, row + 1);
        var place = 0;
        for (var q = current - 1; q >= 0 && place == 0; q--)
            for (var i = list.Count - 1; i >= 0; i--)
                if (list[i].Id == queue[q].Id) { place = i + 1; break; }
        return (null, place);
    }
}

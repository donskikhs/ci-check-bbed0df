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
    /// Очередь для изменившегося плейлиста: дальше играет то, что стоит в нём под играющим треком. Играющего в плейлисте больше
    /// нет — он остаётся там, где стоял: после ближайшего сыгранного соседа. null — играть нечего.
    /// </summary>
    public static (List<Track> Tracks, int Index)? Follow(IReadOnlyList<Track> list, IReadOnlyList<Track> queue, int current)
    {
        if (list.Count == 0 || current < 0 || current >= queue.Count) return null;
        var playing = queue[current];
        var before = current > 0 ? queue[current - 1].Id : (long?)null;
        var after = current + 1 < queue.Count ? queue[current + 1].Id : (long?)null;
        // Трек стоит в плейлисте не раз — играет та строка, у которой прежние соседи.
        var at = Enumerable.Range(0, list.Count).Where(i => list[i].Id == playing.Id)
            .OrderByDescending(i => (i > 0 && list[i - 1].Id == before ? 1 : 0) + (i + 1 < list.Count && list[i + 1].Id == after ? 1 : 0))
            .Cast<int?>().FirstOrDefault();
        if (at is { } row) return Build(list, row);
        var place = 0;
        for (var q = current - 1; q >= 0 && place == 0; q--)
            for (var i = list.Count - 1; i >= 0; i--)
                if (list[i].Id == queue[q].Id) { place = i + 1; break; }
        return Build([.. list.Take(place), playing, .. list.Skip(place)], place);
    }
}

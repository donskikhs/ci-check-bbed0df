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
}

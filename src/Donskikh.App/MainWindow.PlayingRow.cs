using Donskikh.Core.Models;

namespace Donskikh.App;

public partial class MainWindow
{
    /// <summary>Строка, на которой список стоял у прошлого играющего трека.</summary>
    private int? _playingRow;

    /// <summary>
    /// Строка играющего трека. Трек стоит в списке несколько раз — берётся копия, которую включили, иначе ближайшая к месту
    /// прошлого трека; раньше всегда первая, и список уезжал наверх (Mac 1.1.18, жалоба дона 17.12).
    /// </summary>
    private TrackRow? PlayingRow(long trackId)
    {
        var copies = Enumerable.Range(0, _visible.Count).Where(i => _visible[i].Track.Id == trackId).ToList();
        if (copies.Count == 0) return null;
        // Очередь — весь этот список по порядку: играет строка с её номером.
        if (_player is { QueueIndex: { } at } p && p.QueueTracks.Count == _visible.Count && copies.Contains(at)) return _visible[(_playingRow = at).Value];
        var selected = TrackGrid.SelectedItem is TrackRow row ? _visible.IndexOf(row) : -1;
        _playingRow = copies.Contains(selected) ? selected : Nearest(copies, _playingRow ?? (selected >= 0 ? selected : 0));
        return _visible[_playingRow.Value];
    }

    internal static int Nearest(IReadOnlyList<int> copies, int near) => 
        copies.OrderBy(i => Math.Abs(i - near)).ThenByDescending(i => i).First(); // поровну — нижняя: список играет вниз
}

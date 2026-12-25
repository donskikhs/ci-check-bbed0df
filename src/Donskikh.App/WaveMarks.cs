using Avalonia.Media;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>Флажок метки на волне: место 0…1, номер ячейки (1…8), цвет, имя.</summary>
public sealed record WaveMarker(double Position, int Number, Color Color, string? Name);

/// <summary>Петля на волне: начало и конец 0…1, цвет, идёт ли сейчас.</summary>
public sealed record WaveLoop(double Start, double End, Color Color, bool Active);

/// <summary>Метки и петли звучащего трека для волны (как на Mac: флажки hot cue, полосы сохранённых петель, идущая петля).</summary>
public static class WaveMarks
{
    public static (IReadOnlyList<WaveMarker> Markers, IReadOnlyList<WaveLoop> Loops) For(PlayerController player)
    {
        var markers = new List<WaveMarker>();
        var loops = new List<WaveLoop>();
        foreach (var cue in player.Cues)
        {
            if (player.WaveFraction(cue.Start) is not { } start) continue;
            var color = ParseColor(cue.DisplayColor);
            if (cue.Kind == CueKind.Hot) markers.Add(new WaveMarker(start, cue.Slot + 1, color, cue.Name));
            else if (cue.End is { } end && player.WaveFraction(end) is { } stop) loops.Add(new WaveLoop(start, stop, color, false));
        }
        if (player.ActiveLoop is { } active && player.WaveFraction(active.Start) is { } a && player.WaveFraction(active.End) is { } b)
            loops.Add(new WaveLoop(a, b, ParseColor(CuePoint.LoopColor), true));
        return (markers.OrderBy(m => m.Position).ToList(), loops);
    }

    public static Color ParseColor(string hex) =>
        uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var v)
            ? Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v) : Colors.Gray;
}

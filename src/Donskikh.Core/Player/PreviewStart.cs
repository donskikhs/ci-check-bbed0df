using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.Core.Player;

/// <summary>
/// С какого места слушать трек из списка (как <c>previewStartTime</c> на Mac 1.1.15): с дропа (поправленного руками или
/// найденного анализом), иначе с 30-й секунды (не дальше четверти трека) — в пределах границ воспроизведения.
/// Время — секунды трека (у трека CUE — от начала его отрезка).
/// </summary>
public static class PreviewStart
{
    public static double Time(Track track)
    {
        var duration = track.Duration;
        if (!(duration > 0)) return 0;
        var lower = Math.Max(track.PlayStart ?? 0, 0);
        var upper = Math.Min(track.PlayEnd ?? duration, duration);
        double? start = null;
        if (track.CueIn is { } cueIn && track.CueOut is { } cueOut && cueOut > cueIn
            && TrackSections.Sections(track.MixStructure, cueIn, cueOut) is { } sections)
            start = sections.FirstOrDefault(s => s.Kind == TrackSections.Kind.Drop)?.Start;
        if (start == null && track.MixStructure?.DropAt is { } drop && double.IsFinite(drop)) start = drop;
        var time = start ?? Math.Min(30, duration * 0.25);
        if (!(upper > lower)) return lower;
        return Math.Min(Math.Max(time, lower), Math.Max(upper - 1, lower));
    }

    /// <summary>Время по доле длины трека (щелчок по мини-волне): 0…0,999 длины.</summary>
    public static double AtFraction(Track track, double fraction) =>
        track.Duration > 0 && double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 0.999) * track.Duration : 0;
}

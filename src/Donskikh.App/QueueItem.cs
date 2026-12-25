using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Строка списка «Далее в очереди».</summary>
public sealed record QueueItem(int Index, Track Track, bool IsCurrent)
{
    public string Title => (IsCurrent ? "▶ " : "") + Track.DisplayTitle;
    public string Subtitle => Track.WithArtist(Track.DurationText) + (Track.MixBpm is > 0 ? $" · {Track.BpmText} BPM" : "") +
                              (Track.DisplayKey.Length > 0 ? $" · {Track.DisplayKey}" : "");
}

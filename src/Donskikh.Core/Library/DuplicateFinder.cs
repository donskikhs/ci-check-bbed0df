using System.Text;
using Donskikh.Core.Models;

namespace Donskikh.Core.Library;

/// <summary>
/// Поиск дубликатов — перенос <c>DuplicateFinder.swift</c> 1:1. Дубликаты — треки с одинаковыми
/// исполнителем и названием (без учёта регистра, «ё/е», пунктуации, «feat.» и пометки «Original Mix»)
/// и длительностью, отличающейся не больше чем на 3 с. Ремиксы с другим названием или длиной — не дубликаты.
/// </summary>
public static class DuplicateFinder
{
    public const double DurationTolerance = 3;

    /// <summary>Группы дубликатов (в каждой минимум два трека): по исполнителю и названию, внутри — по длительности и пути.</summary>
    public static IReadOnlyList<IReadOnlyList<Track>> Groups(IEnumerable<Track> tracks)
    {
        var byKey = new Dictionary<string, List<Track>>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            var title = NormalizedTitle(track.Title);
            if (title.Length == 0) continue;
            var key = NormalizedArtist(track.Artist ?? track.AlbumArtist ?? "") + "\u001F" + title;
            if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = [];
            list.Add(track);
        }

        var result = new List<(string Key, List<Track> Tracks)>();
        foreach (var (key, candidates) in byKey)
        {
            if (candidates.Count < 2) continue;
            var sorted = candidates.OrderBy(t => t.Duration).ThenBy(t => t.FilePath, StringComparer.Ordinal).ToList();
            var cluster = new List<Track> { sorted[0] };
            foreach (var track in sorted.Skip(1))
            {
                if (track.Duration - cluster[^1].Duration <= DurationTolerance)
                {
                    cluster.Add(track);
                }
                else
                {
                    if (cluster.Count > 1) result.Add((key, cluster));
                    cluster = [track];
                }
            }
            if (cluster.Count > 1) result.Add((key, cluster));
        }
        return result
            .OrderBy(g => g.Key, StringComparer.Ordinal).ThenBy(g => g.Tracks[0].Duration)
            .Select(g => (IReadOnlyList<Track>)g.Tracks).ToList();
    }

    public static string NormalizedTitle(string title)
    {
        var value = NormalizeBase(title);
        foreach (var noise in new[] { "(original mix)", "[original mix]", "- original mix", "original mix" })
        {
            if (value.EndsWith(noise, StringComparison.Ordinal)) { value = value[..^noise.Length]; break; }
        }
        return Collapse(value);
    }

    public static string NormalizedArtist(string artist)
    {
        var value = NormalizeBase(artist);
        // «Artist feat. Guest» и «Artist ft. Guest» — тот же исполнитель.
        foreach (var marker in new[] { " feat. ", " feat ", " ft. ", " ft ", " featuring " })
        {
            var i = value.IndexOf(marker, StringComparison.Ordinal);
            if (i >= 0) value = value[..i];
        }
        return Collapse(value);
    }

    private static string NormalizeBase(string text) =>
        text.Normalize(NormalizationForm.FormC).ToLowerInvariant().Replace('ё', 'е').Trim();

    /// <summary>Оставляет только буквы и цифры, пробелы между словами сводит к одному.</summary>
    private static string Collapse(string text)
    {
        var chars = text.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}

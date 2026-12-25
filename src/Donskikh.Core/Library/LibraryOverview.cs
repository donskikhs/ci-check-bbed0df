using Donskikh.Core.Models;

namespace Donskikh.Core.Library;

/// <summary>Альбом в сетке «Альбомы» (как <c>AlbumGroup</c> на Mac).</summary>
public sealed record AlbumGroup(string Key, string Title, string Artist, int? Year, int TrackCount, Track Representative);

/// <summary>Сводка медиатеки для раздела «Обзор» (как <c>LibraryOverviewView</c> на Mac).</summary>
public sealed record LibraryOverview(int Tracks, int Albums, int Artists, double TotalSeconds, long TotalBytes,
    IReadOnlyList<(string Format, int Count)> Formats)
{
    public static LibraryOverview Make(IReadOnlyList<Track> all)
    {
        var present = all.Where(t => !t.IsMissing).ToList();
        var formats = present.GroupBy(t => string.IsNullOrEmpty(t.Format) ? "?" : t.Format)
            .Select(g => (g.Key, g.Count())).OrderByDescending(x => x.Item2).ThenBy(x => x.Key, StringComparer.Ordinal).ToList();
        return new LibraryOverview(present.Count, AlbumGroups(present).Count,
            present.Select(t => t.Artist ?? t.AlbumArtist).OfType<string>().Distinct(StringComparer.CurrentCultureIgnoreCase).Count(),
            present.Sum(t => t.Duration),
            // Трек из CUE-образа делит файл с соседями — объём файла считается один раз.
            present.DistinctBy(t => t.AudioPath, StringComparer.OrdinalIgnoreCase).Sum(t => t.FileSize),
            formats);
    }

    /// <summary>Ключ альбома: название + исполнитель альбома (у сборников разные исполнители треков).</summary>
    public static string AlbumKey(Track t) => (t.Album ?? "").Trim().ToLowerInvariant() + "\u0001" + (t.AlbumArtist ?? t.Artist ?? "").Trim().ToLowerInvariant();

    /// <summary>Альбомы — только треки с названием альбома; по исполнителю, затем году и названию.</summary>
    public static IReadOnlyList<AlbumGroup> AlbumGroups(IReadOnlyList<Track> all) =>
        all.Where(t => !string.IsNullOrWhiteSpace(t.Album))
            .GroupBy(AlbumKey)
            .Select(g =>
            {
                var first = g.OrderBy(t => t.DiscNumber ?? 0).ThenBy(t => t.TrackNumber ?? 0).First();
                var artists = g.Select(t => t.AlbumArtist ?? t.Artist).OfType<string>().Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
                var artist = first.AlbumArtist ?? (artists.Count > 1 ? Localizer.T("Разные исполнители") : first.DisplayArtist);
                return new AlbumGroup(g.Key, first.Album!.Trim(), artist, g.Select(t => t.Year).Max(), g.Count(), first);
            })
            .OrderBy(a => a.Artist, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.Year ?? int.MaxValue).ThenBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
}

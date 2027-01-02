using System.Text;
using Donskikh.Core.Models;

namespace Donskikh.Core.Library;

/// <summary>
/// Порядок строк списка по колонке — как <c>TrackSortIndex</c> на Mac: без регистра и диакритики, числа — по значению
/// («Трек 2» раньше «Трек 10»), тональность — по кругу Camelot; строки без значения — в конце при любом направлении.
/// </summary>
public static class ListOrder
{
    private static readonly string[] CyrillicLanguages = ["ru", "uk", "be", "bg", "sr", "mk", "kk", "ky", "tg", "mn"];

    /// <summary>Ключ текста: знаки и цифры, затем письменность языка плеера, затем другая. <c>null</c> — пусто.</summary>
    public static string? TextKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var cyrillicFirst = Array.IndexOf(CyrillicLanguages, Localizer.Culture.TwoLetterISOLanguageName) >= 0;
        var folded = TextFold.Fold(text);
        var key = new StringBuilder(folded.Length + 12);
        for (var i = 0; i < folded.Length; i++)
        {
            var c = folded[i];
            if (char.IsAsciiDigit(c))
            {
                var end = i;
                while (end < folded.Length && char.IsAsciiDigit(folded[end])) end++;
                var number = folded.AsSpan(i, end - i).TrimStart('0');
                key.Append('0', Math.Max(0, 12 - number.Length)).Append(number);
                i = end - 1;
            }
            else key.Append(Place(c, cyrillicFirst));
        }
        return key.ToString();
    }

    private static char Place(char c, bool cyrillicFirst) => c switch
    {
        // Две письменности — рядом, в нужном порядке; остальные алфавиты — после них, как в Юникоде.
        >= 'a' and <= 'z' => cyrillicFirst ? (char)(0x200 + c) : c,
        >= (char)0xC0 and < (char)0x250 => cyrillicFirst ? (char)(0x200 + c) : c,
        >= (char)0x400 and < (char)0x530 => cyrillicFirst ? (char)(c - 0x400 + 0x80) : c,
        > (char)0x7F when !char.IsLetter(c) && !char.IsSurrogate(c) => '!', // «, –, … — вместе со знаками
        _ => c,
    };

    /// <summary>Чем сортируется колонка: текст или число (<c>null</c> — значения нет).</summary>
    public readonly record struct Key(Func<TrackRow, string?>? Text, Func<TrackRow, double?>? Number);

    public static Key For(string column) => column switch
    {
        "Track.DisplayTitle" => Text(t => t.DisplayTitle),
        "Track.DisplayArtist" => Text(t => t.DisplayArtist),
        "Track.DisplayAlbum" => Text(t => t.Album),
        "Track.Genre" => Text(t => t.Genre),
        "Track.Format" => Text(t => t.Format),
        "Track.Comment" => Text(t => t.Comment),
        "Track.Composer" => Text(t => t.Composer),
        "Track.Grouping" => Text(t => t.Grouping),
        "Track.Label" => Text(t => t.Label),
        "Track.FileName" => Text(t => t.FileName),
        "Track.FolderText" => Text(t => t.FolderText),
        "Track.IsFavorite" => Number(t => t.IsFavorite ? 1 : 0),
        "Track.Bpm" => Number(TrackSorting.TempoKey),
        "Track.CamelotKey" => Number(TrackSorting.HarmonicKey),
        "Track.Duration" => Number(t => t.Duration),
        "Track.Rating" => Number(t => t.Rating),
        "Track.PlayCount" => Number(t => t.PlayCount),
        "Track.Year" => Number(t => t.Year),
        "Track.RgTrackGain" => Number(t => t.RgTrackGain),
        "Track.Bitrate" => Number(t => t.Bitrate),
        "Track.SampleRate" => Number(t => t.SampleRate),
        "Track.QualityKey" => Number(t => t.QualityKey),
        "Track.DateAdded" => Number(t => t.DateAdded),
        "Track.LastPlayed" => Number(t => t.LastPlayed),
        "Track.FileSize" => Number(t => t.FileSize),
        "PlayedAt" => new(null, r => r.PlayedAt),
        "DuplicateGroup" => new(null, r => r.DuplicateGroup),
        "Track.Id" => Number(t => t.Id),
        _ => throw new ArgumentOutOfRangeException(nameof(column), column, null),
    };

    private static Key Text(Func<Track, string?> value) => new(r => TextKey(value(r.Track)), null);
    private static Key Number(Func<Track, double?> value) => new(null, r => value(r.Track) is { } n && !double.IsNaN(n) ? n : null);
}

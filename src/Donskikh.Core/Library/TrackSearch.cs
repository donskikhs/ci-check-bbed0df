using System.Globalization;
using System.Text.RegularExpressions;
using Donskikh.Core.Models;

namespace Donskikh.Core.Library;

/// <summary>Где искать (Mac 1.1.12, «Поиск с выбором поля»).</summary>
public enum SearchScope { All, Title, Artist, Album, Genre, Comment, File, Bpm, Key }

/// <summary>Поиск в одном поле — перенос <c>TrackFilter.matches(_:tokens:in:)</c> Mac 1.1.12.</summary>
public static partial class TrackSearch
{
    public static readonly SearchScope[] Scopes = Enum.GetValues<SearchScope>();

    /// <summary>Название поля для списка (ключ перевода — как на Mac).</summary>
    public static string Title(SearchScope scope) => scope switch
    {
        SearchScope.All => "Везде", SearchScope.Title => "Название", SearchScope.Artist => "Исполнитель",
        SearchScope.Album => "Альбом", SearchScope.Genre => "Жанр", SearchScope.Comment => "Комментарий",
        SearchScope.File => "Файл", SearchScope.Bpm => "BPM", _ => "Тональность",
    };

    /// <summary>Без учёта регистра и диакритики, как на Mac: «ё» = «е», «é» = «e».</summary>
    public static string Fold(string text) => TextFold.Fold(text);

    /// <summary>Слова запроса; управляющие символы (вставка из буфера) — тоже разделители.</summary>
    public static string[] Tokens(string text) =>
        new string(Fold(text).Select(c => char.IsControl(c) ? ' ' : c).ToArray())
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Каждое слово — в поле <paramref name="scope"/> (для «Везде» поиск идёт по общему индексу окна).</summary>
    public static bool Matches(Track track, IReadOnlyList<string> tokens, SearchScope scope)
    {
        if (scope == SearchScope.Bpm)
        {
            if ((track.Analysis?.Bpm ?? track.Bpm) is not { } bpm || !double.IsFinite(bpm) || bpm <= 0) return false;
            var rounded = (int)Math.Round(bpm, MidpointRounding.AwayFromZero);
            return tokens.All(t => BpmMatches(bpm, rounded, t));
        }
        string?[] fields = scope switch
        {
            SearchScope.Title => [track.Title, track.DisplayTitle],
            SearchScope.Artist => [track.Artist, track.DisplayArtist, track.AlbumArtist],
            SearchScope.Album => [track.Album],
            SearchScope.Genre => [track.Genre],
            SearchScope.Comment => [track.Comment],
            SearchScope.File => [track.FilePath],
            SearchScope.Key => [track.MusicalKey, track.DisplayKey, track.CamelotKey],
            _ => [track.Title, track.Artist, track.Album, track.Genre, track.Comment, track.FilePath],
        };
        var folded = fields.OfType<string>().Select(Fold).ToList();
        if (scope == SearchScope.Key)
            // С начала и до границы числа: «1A» не находит «11A», «1» — «1A»/«1B», но не «10A».
            return tokens.All(t => folded.Any(f => f.StartsWith(t, StringComparison.Ordinal)
                                                   && !(char.IsDigit(t[^1]) && f.Length > t.Length && char.IsDigit(f[t.Length]))));
        return tokens.All(t => folded.Any(f => f.Contains(t, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Запрос BPM целиком: целое — начало темпа («12» — 120–129, «124» — 124); дробное («124,5», «124.0») — с точностью
    /// 0,05; диапазон — два числа через один дефис («120-125», «125-120»). Остальное ничего не находит.
    /// </summary>
    public static bool BpmMatches(double bpm, int rounded, string token)
    {
        static double? Number(string text) =>
            NumberPattern().IsMatch(text) ? double.Parse(text.Replace(',', '.'), CultureInfo.InvariantCulture) : null;
        var parts = token.Split('-');
        switch (parts.Length)
        {
            case 1:
                if (Number(parts[0]) is not { } value) return false;
                if (parts[0].Contains('.') || parts[0].Contains(',')) return Math.Abs(bpm - value) < 0.05;
                return rounded.ToString(CultureInfo.InvariantCulture).StartsWith(parts[0], StringComparison.Ordinal);
            case 2:
                if (Number(parts[0]) is not { } low || Number(parts[1]) is not { } high) return false;
                return bpm >= Math.Min(low, high) - 0.5 && bpm < Math.Max(low, high) + 0.5;
            default:
                return false;
        }
    }

    [GeneratedRegex(@"^[0-9]{1,3}([.,][0-9]{1,2})?$")]
    private static partial Regex NumberPattern();
}

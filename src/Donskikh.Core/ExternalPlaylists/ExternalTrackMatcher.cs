using System.Text;
using System.Text.RegularExpressions;
using Donskikh.Core.Models;

namespace Donskikh.Core.ExternalPlaylists;

/// <summary>
/// Чем закончился поиск трека другого сервиса в медиатеке: найден (один id), похожие (выбирает человек, лучшие первыми)
/// или не найден.
/// </summary>
public sealed record ExternalMatch(ExternalMatch.Kind Result, IReadOnlyList<long> Ids)
{
    public enum Kind { Found, Similar, NotFound }
    public static readonly ExternalMatch NotFound = new(Kind.NotFound, []);
    public static ExternalMatch Found(long id) => new(Kind.Found, [id]);
    public static ExternalMatch Similar(IEnumerable<long> ids) => new(Kind.Similar, ids.ToList());
}

/// <summary>Нормализованные части одной записи — считаются один раз, сравнение идёт по готовым множествам.</summary>
public sealed class RecordingKey
{
    /// <summary>Название без версии, гостей, регистра, диакритики и знаков.</summary>
    public string Core { get; }
    /// <summary>Основной исполнитель — первый в списке (без гостей и исполнителя альбома).</summary>
    public string? Primary { get; }
    /// <summary>Остальные исполнители и «feat.»; ремиксёр, названный в версии («X Remix»), сюда не входит.</summary>
    public IReadOnlySet<string> Guests { get; }
    /// <summary>Все исполнители и гости — для «похожих».</summary>
    public IReadOnlySet<string> Names { get; }
    /// <summary><see cref="Names"/> и исполнитель альбома: только для «похожих», точного совпадения не даёт.</summary>
    public IReadOnlySet<string> Pool { get; }
    /// <summary>Версия как множество слов («(Live) [Remastered]» = «Remastered» + «Live»).</summary>
    public IReadOnlySet<string> Version { get; }
    /// <summary>Секунды; 0 — неизвестна.</summary>
    public double Duration { get; }
    public string? Isrc { get; }

    public RecordingKey(IReadOnlyList<string> artists, string title, string? version = null, double duration = 0, string? isrc = null,
        string? albumArtist = null)
    {
        var parts = ExternalTrackMatcher.Split(title, version);
        var list = ExternalTrackMatcher.ArtistList(artists);
        Core = parts.Core;
        Primary = list.Count > 0 ? list[0] : null;
        var names = new HashSet<string>(list);
        names.UnionWith(parts.Featured);
        Names = names;
        Guests = names.Where(n => n != Primary && !n.Split(' ').All(parts.RawVersionWords.Contains)).ToHashSet();
        Pool = albumArtist == null ? names : new HashSet<string>(names.Concat(ExternalTrackMatcher.ArtistList([albumArtist])));
        Version = parts.VersionSet;
        Duration = double.IsFinite(duration) ? Math.Max(0, duration) : 0;
        Isrc = Models.Isrc.Normalize(isrc);
    }

    public RecordingKey(ExternalTrack track) : this(track.Artists, track.Title, track.Version, track.Duration, track.Isrc) { }

    public RecordingKey(Track track) : this(track.Artist == null ? [] : [track.Artist], track.Title, null, track.Duration, track.Isrc, track.AlbumArtist) { }
}

/// <summary>
/// Ищет треки другого сервиса в медиатеке — перенос <c>ExternalTrackMatcher.swift</c> (Mac 1.1.17), правила один в один.
/// Одно правило «та же запись» для плейлистов и одного трека — <see cref="IsSameRecording"/>. Отличие от Mac —
/// <see cref="Distance"/>: там запись без длительности встаёт впереди измеренных и может стать «найденной».
/// </summary>
public sealed partial class ExternalTrackMatcher
{
    public sealed record Entry(int Index, long Id, RecordingKey Key);

    public const double DurationTolerance = 3;
    private readonly Dictionary<string, List<Entry>> _byCore;

    /// <summary>Указатель по названию; отсутствующие на диске треки не предлагаются. Вызывать в фоне.</summary>
    public ExternalTrackMatcher(IReadOnlyList<Track> library, CancellationToken ct = default)
    {
        _byCore = new Dictionary<string, List<Entry>>(library.Count);
        for (var i = 0; i < library.Count; i++)
        {
            if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            var track = library[i];
            if (track.IsMissing) continue;
            var key = new RecordingKey(track);
            if (key.Core.Length == 0) continue;
            var entry = new Entry(i, track.Id, key);
            if (_byCore.TryGetValue(key.Core, out var same)) same.Add(entry); else _byCore[key.Core] = [entry];
        }
    }

    // ── Одно правило «та же запись» ──────────────────────────────────────────

    /// <summary>
    /// Та же запись: то же основное название и версия, тот же основной исполнитель и те же гости, длительность ±3 с —
    /// обе известны. ISRC: оба есть и равны (и название, версия совпали) — точное, даже если исполнитель записан иначе;
    /// оба есть и разные — никогда. Исполнитель альбома и «Various Artists» точного совпадения не дают.
    /// <paramref name="durationRequired"/> = false — для плейлиста из текста/CSV: длительность сверяется, только если
    /// известна с обеих сторон; решение тогда принимает <see cref="Match"/> — лишь если такой кандидат единственный.
    /// </summary>
    /// <param name="isrcForbids">false — для плейлиста: разные коды совпадение не отменяют (у сингла и альбома они разные).</param>
    public static bool IsSameRecording(RecordingKey wanted, RecordingKey candidate, bool durationRequired = true, bool isrcForbids = true)
    {
        if (wanted.Core.Length == 0 || wanted.Core != candidate.Core || !wanted.Version.SetEquals(candidate.Version)) return false;
        var bothKnown = wanted.Duration > 0 && candidate.Duration > 0;
        var agree = Math.Abs(wanted.Duration - candidate.Duration) <= DurationTolerance;
        if (wanted.Isrc != null && candidate.Isrc != null && (isrcForbids || wanted.Isrc == candidate.Isrc))
            return wanted.Isrc == candidate.Isrc && (!bothKnown || agree);
        if (bothKnown ? !agree : durationRequired) return false;
        return wanted.Primary is { } primary && primary == candidate.Primary && !CompilationArtists.Contains(primary)
            && wanted.Guests.SetEquals(candidate.Guests);
    }

    private static readonly HashSet<string> CompilationArtists =
        ["various artists", "various artist", "various", "va", "v a", "разные исполнители", "сборник"];

    /// <summary>То же основное название и общий исполнитель (или его нет с одной из сторон) либо тот же ISRC.</summary>
    public IReadOnlyList<Entry> Candidates(RecordingKey wanted) =>
        (_byCore.GetValueOrDefault(wanted.Core) ?? []).Where(e =>
            wanted.Names.Count == 0 || e.Key.Pool.Count == 0 || e.Key.Pool.Overlaps(wanted.Names) ||
            (wanted.Isrc != null && e.Key.Isrc == wanted.Isrc)).ToList();

    /// <summary>
    /// Насколько запись далека по длительности — одно правило для порядка и для «одинаково близких». Длительность
    /// искомого неизвестна — сравнивать не с чем, все равны; неизвестна у записи — она после всех измеренных.
    /// </summary>
    private static double Distance(RecordingKey wanted, Entry e) =>
        wanted.Duration <= 0 ? 0 : e.Key.Duration > 0 ? Math.Abs(e.Key.Duration - wanted.Duration) : double.PositiveInfinity;

    /// <summary>
    /// Порядок «похожих»: сначала та же версия, затем ближняя длительность; длительность искомого неизвестна — по близости
    /// версии и исполнителей, а не по длине трека медиатеки.
    /// </summary>
    private static int CompareSimilar(RecordingKey wanted, Entry a, Entry b)
    {
        static (int SameVersion, double Overlap, int Primary, int Guests) Closeness(RecordingKey wanted, RecordingKey k)
        {
            var common = k.Version.Count(wanted.Version.Contains);
            var union = k.Version.Count + wanted.Version.Count - common;
            return (common == union ? 0 : 1, union == 0 ? -1 : -(double)common / union,
                k.Primary != null && k.Primary == wanted.Primary ? 0 : 1, k.Guests.SetEquals(wanted.Guests) ? 0 : 1);
        }
        var ca = Closeness(wanted, a.Key);
        var cb = Closeness(wanted, b.Key);
        if (ca.SameVersion != cb.SameVersion) return ca.SameVersion.CompareTo(cb.SameVersion);
        var byDuration = Distance(wanted, a).CompareTo(Distance(wanted, b));
        if (byDuration != 0) return byDuration;
        var order = (ca.Overlap, ca.Primary, ca.Guests).CompareTo((cb.Overlap, cb.Primary, cb.Guests));
        return order != 0 ? order : a.Index.CompareTo(b.Index);
    }

    /// <summary>Точные (ближние по длительности первыми) и похожие.</summary>
    private (List<Entry> Exact, List<Entry> Similar) Rank(RecordingKey wanted, bool strict)
    {
        var all = Candidates(wanted);
        var exact = all.Where(e => IsSameRecording(wanted, e.Key, isrcForbids: strict)).OrderBy(e => Distance(wanted, e)).ThenBy(e => e.Index).ToList();
        // Тот же код записи сильнее совпадения по названию: остальные — похожие.
        if (wanted.Isrc != null && exact.Any(e => e.Key.Isrc == wanted.Isrc)) exact.RemoveAll(e => e.Key.Isrc != wanted.Isrc);
        var similar = all.Except(exact).ToList();
        similar.Sort((a, b) => CompareSimilar(wanted, a, b));
        return (exact, similar);
    }

    /// <summary>
    /// Сначала строгое правило; строгих нет (в тексте и CSV обычно нет длительности) — «найден» даёт и единственный
    /// кандидат с тем же исполнителем, гостями и версией. Две одинаково близкие копии — выбирает человек.
    /// <paramref name="strict"/> — один трек по ссылке: только строгое правило (как на Mac), похожих — до пяти.
    /// </summary>
    public ExternalMatch Match(ExternalTrack item, bool strict = false)
    {
        var limit = strict ? 5 : 3;
        var wanted = new RecordingKey(item);
        var (exact, similar) = Rank(wanted, strict);
        if (exact.Count == 0 && similar.Count == 0) return ExternalMatch.NotFound;
        if (exact.Count > 0)
        {
            var best = Distance(wanted, exact[0]);
            // Равенство — отдельно: у двух неизвестных (∞) разности нет.
            return exact.Count(e => Distance(wanted, e) is var d && (d.Equals(best) || d - best < 0.5)) == 1
                ? ExternalMatch.Found(exact[0].Id)
                : ExternalMatch.Similar(exact.Concat(similar).Take(limit).Select(e => e.Id));
        }
        if (strict) return ExternalMatch.Similar(similar.Take(limit).Select(e => e.Id));
        var lenient = similar.Where(e => IsSameRecording(wanted, e.Key, durationRequired: false, isrcForbids: false)).ToList();
        return lenient.Count == 1
            ? ExternalMatch.Found(lenient[0].Id)
            : ExternalMatch.Similar(lenient.Concat(similar.Except(lenient)).Take(limit).Select(e => e.Id));
    }

    // ── Нормализация ─────────────────────────────────────────────────────────

    /// <param name="Version">Версия строкой: слова по порядку без «mix», «version», «original».</param>
    /// <param name="VersionSet">Слова версии, синонимы сведены («rmx» = «remix»).</param>
    /// <param name="RawVersionWords">Слова версии как написано — для «ремиксёр назван в версии».</param>
    public sealed record TitleParts(string Core, string Version, IReadOnlySet<string> Featured, IReadOnlySet<string> VersionSet,
        IReadOnlySet<string> RawVersionWords);

    private static readonly HashSet<string> None = [];
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Feat = @"(featuring|feat\.|feat(?=\s)|ft\.|ft(?=\s)";
    private const string FeatRu = Feat + @"|при уч\.|при участии(?=\s))";

    [GeneratedRegex(@"\s" + Feat + @")\s*\S.*$", Options)] private static partial Regex FeatTail();
    [GeneratedRegex(@"^\s*" + FeatRu + @"\s*", Options)] private static partial Regex FeatHead();
    [GeneratedRegex(@"(^|\s)" + FeatRu + @"\s*\S.*$", Options)] private static partial Regex FeatAnywhere();
    [GeneratedRegex(@"^(featuring\s|feat\.|feat\s|ft\.|ft\s|with\s|при уч\.|при участии\s)\s*", Options)] private static partial Regex Featured();
    [GeneratedRegex(@"\s+(featuring|feat\.?|ft\.?|vs\.?|x|при уч\.?)\s+", Options)] private static partial Regex ArtistSeparator();

    /// <summary>
    /// «Track (feat. B) [Extended Mix]» → core «track», version «extended», featured {«b»}; «Track - Extended Mix» тоже,
    /// если хвост похож на версию. <paramref name="extra"/> — поле версии Яндекса: «feat. X» из него уходит в гости.
    /// </summary>
    public static TitleParts Split(string title, string? extra = null)
    {
        var text = title;
        HashSet<string>? featured = null;
        List<string>? versions = null;
        TakeBrackets(ref text, ref versions, ref featured);
        if (MayHaveFeat(text) && FeatTail().Match(text) is { Success: true } tail)
        {
            AddGuests(ref featured, FeatHead().Replace(tail.Value, "", 1));
            text = text.Remove(tail.Index);
        }
        // «Track - Extended Mix»: первый « - » (« – », « — »), хвост похож на версию.
        var dash = new[] { " - ", " – ", " — " }.Select(d => text.IndexOf(d, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
        if (dash >= 0 && dash + 3 < text.Length && LooksLikeVersion(text[(dash + 3)..]))
        {
            (versions ??= []).Add(text[(dash + 3)..]);
            text = text[..dash];
        }
        if (!string.IsNullOrWhiteSpace(extra))
        {
            var rest = extra;
            TakeBrackets(ref rest, ref versions, ref featured);
            if (MayHaveFeat(rest) && FeatAnywhere().Match(rest) is { Success: true } any)
            {
                AddGuests(ref featured, FeatHead().Replace(any.Value, "", 1));
                rest = rest.Remove(any.Index);
            }
            if (Normalize(rest).Length > 0) (versions ??= []).Add(rest);
        }
        var guests = featured ?? None;
        if (versions == null) return new TitleParts(Normalize(text), "", guests, None, None);
        var words = Words(string.Join(' ', versions));
        return new TitleParts(Normalize(text), string.Join(' ', words.Where(w => !FillerWords.Contains(w)).Distinct()), guests,
            VersionSet(words), words.ToHashSet());
    }

    private static void AddGuests(ref HashSet<string>? featured, string names) => (featured ??= []).UnionWith(ArtistList([names]));

    /// <summary>Скобки (…) и […]: внутри «feat.» — соисполнители, иначе — версия. Начиная с внутренних.</summary>
    private static void TakeBrackets(ref string text, ref List<string>? versions, ref HashSet<string>? featured)
    {
        while (true)
        {
            int open = -1, close = -1;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] is '(' or '[') open = i;
                else if (text[i] is ')' or ']' && open >= 0) { close = i; break; }
            }
            if (close < 0) return;
            var inner = text[(open + 1)..close].Trim();
            if (FeaturedNames(inner) is { } names) (featured ??= []).UnionWith(names);
            else if (inner.Length > 0) (versions ??= []).Add(inner);
            text = string.Concat(text.AsSpan(0, open), " ", text.AsSpan(close + 1));
        }
    }

    private static IReadOnlyList<string>? FeaturedNames(string text)
    {
        if (Featured().Match(text) is not { Success: true } m) return null;
        // «(With Love Mix)» — версия, а не гость.
        if (text.StartsWith("with", StringComparison.OrdinalIgnoreCase) && LooksLikeVersion(text)) return null;
        return ArtistList([text[m.Length..]]);
    }

    private static bool MayHaveFeat(string text) =>
        text.Contains("feat", StringComparison.OrdinalIgnoreCase) || text.Contains("ft", StringComparison.OrdinalIgnoreCase)
        || text.Contains("при уч", StringComparison.OrdinalIgnoreCase);

    /// <summary>Слова, по которым хвост «- …» считается версией.</summary>
    private static readonly HashSet<string> VersionWords =
    [
        "mix", "remix", "rmx", "edit", "version", "dub", "vip", "rework", "bootleg", "mashup", "remaster", "remastered",
        "extended", "radio", "original", "instrumental", "acoustic", "live", "club", "flip", "sped", "slowed", "reverb",
        "reprise", "demo", "mono", "stereo", "unplugged", "cover", "remixed", "nightcore",
        "ремикс", "версия", "микс", "акустика", "акустическая", "инструментал", "инструментальная", "концертная", "лайв",
        "демо", "ремастер", "ремастеринг", "радио", "кавер", "замедленная", "ускоренная", "мэшап", "мешап", "бутлег",
        "оригинал", "клубная", "расширенная", "эдит",
    ];

    /// <summary>Слова, которые версию не различают: «Original Mix», «Extended Mix» = «Extended».</summary>
    private static readonly HashSet<string> FillerWords =
        ["mix", "version", "original", "микс", "версия", "оригинал", "оригинальная", "оригинальный"];

    private static readonly Dictionary<string, string> Synonyms = new()
    {
        ["rmx"] = "remix", ["remixed"] = "remix", ["ремикс"] = "remix",
        ["remastered"] = "remaster", ["ремастер"] = "remaster", ["ремастеринг"] = "remaster",
        ["лайв"] = "live", ["концертная"] = "live", ["акустика"] = "acoustic", ["акустическая"] = "acoustic",
        ["инструментал"] = "instrumental", ["инструментальная"] = "instrumental", ["демо"] = "demo", ["радио"] = "radio",
        ["кавер"] = "cover", ["замедленная"] = "slowed", ["speed"] = "sped", ["ускоренная"] = "sped",
        ["мэшап"] = "mashup", ["мешап"] = "mashup", ["бутлег"] = "bootleg", ["клубная"] = "club", ["расширенная"] = "extended",
        ["эдит"] = "edit",
    };

    private static string[] Words(string text) => Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static bool LooksLikeVersion(string text) => Words(text).Any(VersionWords.Contains);

    public static IReadOnlySet<string> VersionSet(string text) => VersionSet(Words(text));

    private static HashSet<string> VersionSet(IEnumerable<string> list)
    {
        var words = list.Select(w => Synonyms.GetValueOrDefault(w, w)).ToHashSet();
        words.ExceptWith(FillerWords);
        if (words.Contains("sped")) words.Remove("up"); // «sped up» = «sped»
        return words;
    }

    /// <summary>
    /// Исполнители по отдельности и по порядку (первый — основной): делятся по «,», «&amp;», «;», «/», « x », «feat.», «vs»;
    /// «и», «and» не делится (названия групп).
    /// </summary>
    public static IReadOnlyList<string> ArtistList(IEnumerable<string> names)
    {
        var result = new List<string>();
        foreach (var name in names)
            foreach (var piece in ArtistSeparator().Replace(name, ",").Split(',', '&', ';', '/'))
                if (Normalize(piece) is { Length: > 0 } n && !result.Contains(n)) result.Add(n);
        return result;
    }

    /// <summary>Без регистра, диакритики, «ё», знаков препинания; пробелы схлопнуты.</summary>
    public static string Normalize(string text)
    {
        string folded;
        try { folded = TextFold.Fold(text); }
        // Половинка знака (битый текст) не приводится к форме Unicode — такие знаки заменяются.
        catch (ArgumentException) { folded = TextFold.Fold(string.Concat(text.EnumerateRunes())); }
        var sb = new StringBuilder(folded.Length);
        var gap = false;
        foreach (var rune in folded.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || Rune.IsNumber(rune) || IsMark(rune))
            {
                if (gap && sb.Length > 0) sb.Append(' ');
                gap = false;
                if (rune.IsBmp) sb.Append(rune.Value == 'ё' ? 'е' : (char)rune.Value); else sb.Append(rune.ToString());
            }
            else gap = true;
        }
        return sb.ToString();
    }

    private static bool IsMark(Rune rune) => Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.NonSpacingMark
        or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.EnclosingMark;
}

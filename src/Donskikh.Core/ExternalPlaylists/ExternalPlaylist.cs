using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Donskikh.Core.Playlists;

namespace Donskikh.Core.ExternalPlaylists;

/// <summary>
/// Трек из плейлиста другого сервиса (Яндекс Музыка, список текстом, CSV): только описание, без звука — перенос
/// <c>ExternalTrack</c> Mac 1.1.16. По нему такой же трек ищется в своей медиатеке.
/// </summary>
public sealed class ExternalTrack : IEquatable<ExternalTrack>
{
    /// <summary>Длиннее названий не бывает; предел защищает разбор строк от мусора во вставленном тексте и ответе.</summary>
    internal const int MaxText = 1000;

    public ExternalTrack(IEnumerable<string> artists, string title, string? version = null, double duration = 0, string? isrc = null)
    {
        Artists = artists.Select(Clean).Where(a => a.Length > 0).ToList();
        Title = Clean(title);
        Version = version == null || Clean(version) is not { Length: > 0 } v ? null : v;
        Duration = double.IsFinite(duration) ? Math.Max(0, duration) : 0;
        Isrc = Models.Isrc.Normalize(isrc);
    }

    /// <summary>Исполнители по отдельности (у Яндекса — список; из текста — как написано, делится при сравнении).</summary>
    public IReadOnlyList<string> Artists { get; }
    public string Title { get; }
    /// <summary>Версия отдельно от названия, если сервис её так отдаёт («Extended Mix»).</summary>
    public string? Version { get; }
    /// <summary>Секунды; 0 — неизвестна.</summary>
    public double Duration { get; }
    /// <summary>Код записи, если сервис его отдал (трек или плейлист по ссылке).</summary>
    public string? Isrc { get; }

    /// <summary>«Исполнитель — Название (Версия)» — для списка в окне и ненайденных.</summary>
    public string DisplayName
    {
        get
        {
            var name = Version == null ? Title : $"{Title} ({Version})";
            return Artists.Count == 0 ? name : string.Join(", ", Artists) + " — " + name;
        }
    }

    private static string Clean(string text)
    {
        text = text.Trim();
        return text.Length <= MaxText ? text : text[..MaxText];
    }

    public bool Equals(ExternalTrack? other) => other != null && Artists.SequenceEqual(other.Artists) && Title == other.Title
        && Version == other.Version && Duration.Equals(other.Duration) && Isrc == other.Isrc;
    public override bool Equals(object? obj) => Equals(obj as ExternalTrack);
    public override int GetHashCode() => HashCode.Combine(Title, Version, Duration, Artists.Count);
    public override string ToString() => $"{DisplayName} [{Duration.ToString(CultureInfo.InvariantCulture)}]";
}

/// <param name="DeclaredCount">Сколько треков сервис насчитал в плейлисте; отдал меньше — показать предупреждение.</param>
/// <param name="IsSingleTrack">Ссылка на один трек, а не на плейлист: «найден» — только по строгому правилу.</param>
public sealed record ExternalPlaylist(string Name, IReadOnlyList<ExternalTrack> Tracks, int? DeclaredCount = null, bool IsSingleTrack = false)
{
    public bool IsIncomplete => (DeclaredCount ?? 0) > Tracks.Count;
}

/// <summary>
/// Список треков текстом или в CSV (например, выгрузка из Spotify) — перенос <c>TrackListText</c>.
/// Строки «Исполнитель — Название», «12. Исполнитель - Название (3:45)», «Исполнитель⇥Название»; CSV — с заголовком,
/// столбцы ищутся по имени («Track Name», «Artist Name(s)», «Duration (ms)», «Название»…).
/// </summary>
public static partial class TrackListText
{
    /// <summary>Текст файла: UTF-8, UTF-16 с меткой (Блокнот «Юникод») или Windows-1251 (Excel).</summary>
    public static string Decode(byte[] data)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return M3UPlaylist.Decode(data);
    }

    public static IReadOnlyList<ExternalTrack> Parse(string text)
    {
        var lines = text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');
        return ParseCsv(lines) ?? lines.Select(ParseLine).OfType<ExternalTrack>().ToList();
    }

    // Номер в начале: «12.», «12)», «#12», «12 - ». Просто число с пробелом не номер: «50 Cent — …».
    [GeneratedRegex(@"^#?\d{1,4}[.)]\s*", RegexOptions.CultureInvariant)] private static partial Regex NumberDot();
    [GeneratedRegex(@"^#\d{1,4}\s+", RegexOptions.CultureInvariant)] private static partial Regex NumberHash();
    [GeneratedRegex(@"^\d{1,4}\s+[-–—]\s+(?=.+\s[-–—]\s)", RegexOptions.CultureInvariant)] private static partial Regex NumberDash();
    // Длительность в конце: «(3:45)», «3:45», «1:02:03».
    [GeneratedRegex(@"\s*[\(\[]?\b(\d{1,2}:)?\d{1,2}:\d{2}[\)\]]?\s*$", RegexOptions.CultureInvariant)] private static partial Regex Clock();

    private static readonly string[] Dashes = [" — ", " – ", " - ", " —", "— ", " -- "];

    /// <summary>Одна строка текста; пустая — null.</summary>
    public static ExternalTrack? ParseLine(string raw)
    {
        var line = raw.Trim();
        if (line.Length > ExternalTrack.MaxText * 2) line = line[..(ExternalTrack.MaxText * 2)];
        if (line.Length == 0) return null;
        foreach (var pattern in new[] { NumberDot(), NumberHash(), NumberDash() })
            if (pattern.Match(line) is { Success: true } m) { line = line[m.Length..]; break; }
        double duration = 0;
        if (Clock().Match(line) is { Success: true } clock)
        {
            duration = ParseClock(clock.Value);
            line = line[..clock.Index];
        }
        line = line.Trim();
        if (line.Length == 0) return null;
        if (line.Contains('\t'))
        {
            var parts = line.Split('\t', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2) return new ExternalTrack([parts[0]], parts[1], duration: duration);
        }
        foreach (var dash in Dashes)
        {
            var at = line.IndexOf(dash, StringComparison.Ordinal);
            if (at < 0) continue;
            string artist = line[..at], title = line[(at + dash.Length)..];
            if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title)) return new ExternalTrack([artist], title, duration: duration);
        }
        return new ExternalTrack([], line, duration: duration);
    }

    internal static double ParseClock(string text)
    {
        var parts = string.Concat(text.Where(c => char.IsAsciiDigit(c) || c == ':')).Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => double.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0).ToList();
        return parts.Count < 2 ? 0 : parts.Aggregate(0.0, (sum, p) => sum * 60 + p);
    }

    // ── CSV ──────────────────────────────────────────────────────────────────

    private static readonly string[] TitleColumns = ["track name", "title", "track", "song", "name", "название", "трек", "песня"];
    private static readonly string[] ArtistColumns = ["artist name(s)", "artist names", "artist", "artists", "исполнитель", "исполнители", "артист"];
    private static readonly string[] DurationColumns = ["duration (ms)", "duration_ms", "duration", "length", "длительность", "время"];
    private static readonly string[] VersionColumns = ["version", "mix", "версия"];

    /// <summary>null — это не CSV с заголовком (тогда текст разбирается построчно).</summary>
    private static IReadOnlyList<ExternalTrack>? ParseCsv(string[] lines)
    {
        var start = Array.FindIndex(lines, l => !string.IsNullOrWhiteSpace(l));
        if (start < 0) return null;
        var headerLine = lines[start];
        var delimiter = headerLine.Count(c => c == ';') > headerLine.Count(c => c == ',') ? ';' : ',';
        var header = SplitCsv(headerLine, delimiter).Select(h => h.ToLowerInvariant()).ToList();
        int Column(string[] names) => names.Select(n => header.IndexOf(n)).Where(i => i >= 0).DefaultIfEmpty(-1).First();
        var title = Column(TitleColumns);
        if (header.Count < 2 || title < 0) return null;
        int artist = Column(ArtistColumns), length = Column(DurationColumns), version = Column(VersionColumns);
        var inMs = length >= 0 && header[length].Contains("ms", StringComparison.Ordinal);
        var result = new List<ExternalTrack>();
        foreach (var line in lines.Skip(start + 1).Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var cells = SplitCsv(line, delimiter);
            string Cell(int i) => i >= 0 && i < cells.Count ? cells[i] : "";
            if (Cell(title).Length == 0) continue;
            var raw = Cell(length);
            var duration = raw.Contains(':') ? ParseClock(raw)
                : double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (inMs || v > 10_000 ? v / 1000 : v) : 0;
            // В выгрузках Spotify исполнители через запятую внутри одной ячейки.
            result.Add(new ExternalTrack(Cell(artist).Split(',', ';'), Cell(title), Cell(version), duration));
        }
        return result;
    }

    /// <summary>Ячейки строки CSV с кавычками («"A, B"», «""» внутри кавычек).</summary>
    internal static List<string> SplitCsv(string line, char delimiter)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted && c == '"' && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
            else if (c == '"') quoted = !quoted;
            else if (!quoted && c == delimiter) { cells.Add(current.ToString().Trim()); current.Clear(); }
            else current.Append(c);
        }
        cells.Add(current.ToString().Trim());
        return cells;
    }
}

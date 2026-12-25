using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Donskikh.Core.Models;

namespace Donskikh.Core.Playlists;

/// <summary>
/// Собственный формат плейлиста DONSKIKH (<c>.donskikhplaylist</c>, JSON) — тот же, что у Mac-версии
/// (<c>PortablePlaylist.swift</c>): плейлист переходит между Mac и Windows и к другому пользователю.
/// Кроме пути хранит, по чему трек узнать в чужой медиатеке: исполнитель, название, длительность, BPM,
/// тональность, имя файла. У умного плейлиста — правила. Сами музыкальные файлы в плейлист не входят.
/// </summary>
public sealed record PortablePlaylist
{
    public const string FormatName = "donskikh-playlist";
    public const int CurrentVersion = 1;
    public const string FileExtension = "donskikhplaylist";

    public sealed record Item
    {
        [JsonPropertyName("title")] public string Title { get; init; } = "";
        [JsonPropertyName("artist")] public string? Artist { get; init; }
        [JsonPropertyName("album")] public string? Album { get; init; }
        [JsonPropertyName("duration")] public double Duration { get; init; }
        [JsonPropertyName("bpm")] public double? Bpm { get; init; }
        [JsonPropertyName("key")] public string? Key { get; init; }
        [JsonPropertyName("camelot")] public string? Camelot { get; init; }
        [JsonPropertyName("trackNumber")] public int? TrackNumber { get; init; }
        /// <summary>Абсолютный путь у автора — подсказка для того же компьютера.</summary>
        [JsonPropertyName("path")] public string? Path { get; init; }
        /// <summary>Путь относительно файла плейлиста (папка с музыкой и плейлистом); разделитель «/».</summary>
        [JsonPropertyName("relativePath")] public string? RelativePath { get; init; }
        [JsonPropertyName("fileName")] public string? FileName { get; init; }
        [JsonPropertyName("cueStart")] public double? CueStart { get; init; }
        [JsonPropertyName("cueEnd")] public double? CueEnd { get; init; }
    }

    [JsonPropertyName("format")] public string Format { get; init; } = FormatName;
    [JsonPropertyName("version")] public int Version { get; init; } = CurrentVersion;
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("createdAt"), JsonConverter(typeof(Iso8601SecondsConverter))] public DateTimeOffset CreatedAt { get; init; }
    [JsonPropertyName("application")] public string? Application { get; init; }
    [JsonPropertyName("comment")] public string? Comment { get; init; }
    [JsonPropertyName("smartRules")] public SmartPlaylistDefinition? SmartRules { get; init; }
    [JsonPropertyName("tracks")] public List<Item> Tracks { get; init; } = [];
    [JsonPropertyName("folderNames")] public Dictionary<string, string>? FolderNames { get; init; }

    public sealed class FormatException(string message) : Exception(message);

    /// <summary>Плейлист из треков. <paramref name="filePath"/> — куда будет сохранён (для относительных путей).</summary>
    public static PortablePlaylist Create(string name, IEnumerable<Track> tracks, SmartPlaylistDefinition? smart = null,
        string? filePath = null, string? application = null)
    {
        var baseDir = filePath == null ? null : System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(filePath));
        return new PortablePlaylist
        {
            Name = name,
            CreatedAt = DateTimeOffset.UtcNow,
            Application = application,
            SmartRules = smart,
            Tracks = tracks.Select(t =>
            {
                var media = t.AudioPath;
                return new Item
                {
                    Title = t.Title, Artist = t.Artist, Album = t.Album, Duration = t.Duration, Bpm = t.MixBpm,
                    Key = t.MusicalKey, Camelot = t.CamelotKey, TrackNumber = t.TrackNumber, Path = t.FilePath,
                    RelativePath = baseDir == null ? null : Relative(media, baseDir),
                    FileName = System.IO.Path.GetFileName(media),
                    CueStart = t.IsCueTrack ? t.CueStart : null,
                    CueEnd = t.IsCueTrack ? t.CueEnd : null,
                };
            }).ToList(),
        };
    }

    /// <summary>Версия для передачи: без абсолютных путей отправителя.</summary>
    public PortablePlaylist WithoutAbsolutePaths() => this with { Tracks = Tracks.Select(t => t with { Path = null }).ToList() };

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // кириллица и «/» как есть, как на Mac
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static PortablePlaylist FromJson(string json)
    {
        // Сначала только формат и версия: файл новой версии должен сказать «нужна новая программа», а не «не плейлист».
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // Без поля «format» — не наш файл (иначе подставилось бы значение по умолчанию).
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var f) || f.ValueKind != JsonValueKind.String ||
                f.GetString() != FormatName)
                throw new FormatException(Localizer.T("Файл не является плейлистом DONSKIKH."));
            if (root.TryGetProperty("version", out var v) && v.TryGetInt32(out var version) && version > CurrentVersion)
                throw new FormatException(Localizer.F("Плейлист сохранён более новой версией программы (формат {0}).", version));
        }
        catch (JsonException) { throw new FormatException(Localizer.T("Файл не является плейлистом DONSKIKH.")); }
        PortablePlaylist? playlist;
        try { playlist = JsonSerializer.Deserialize<PortablePlaylist>(json, Options); }
        catch (JsonException) { throw new FormatException(Localizer.T("Файл не является плейлистом DONSKIKH.")); }
        if (playlist == null || playlist.Format != FormatName) throw new FormatException(Localizer.T("Файл не является плейлистом DONSKIKH."));
        return playlist;
    }

    /// <summary>Путь внутри папки (иначе null: «../» между компьютерами ненадёжны); разделитель «/» — как на Mac.</summary>
    public static string? Relative(string path, string directory) =>
        (Library.FolderPath.RestExactly(directory, path)
         // Папка рядом с другой формой тех же букв — чужая, путь от этой папки привёл бы не туда.
         ?? (Library.FolderPath.Rest(directory, path) is { } rest && !Library.FolderPath.HasOwnEntry(directory) ? rest : null))?.Replace('\\', '/');
}

/// <summary>
/// Поиск треков плейлиста в медиатеке (как <c>PortablePlaylistMatcher</c>): путь у автора или рядом с файлом
/// плейлиста → исполнитель + название + длительность (±2 с) → имя файла + длительность, если такой один.
/// </summary>
public sealed class PortablePlaylistMatcher
{
    public const double DurationTolerance = 2;
    private readonly PlaylistPathMatcher _paths;
    private readonly Dictionary<string, List<Track>> _byTags = [];
    private readonly Dictionary<string, List<Track>> _byFileName = [];

    public PortablePlaylistMatcher(IEnumerable<Track> library)
    {
        var list = library.ToList();
        _paths = new PlaylistPathMatcher(list.Select(t => (t.Id, t.FilePath)));
        foreach (var t in list.Where(t => !t.IsMissing))
        {
            if (TagKey(t.Artist, t.Title) is { } key) Add(_byTags, key, t);
            Add(_byFileName, TextFold.Fold(System.IO.Path.GetFileName(t.AudioPath)), t);
        }
    }

    private static void Add(Dictionary<string, List<Track>> map, string key, Track t)
    {
        if (!map.TryGetValue(key, out var l)) map[key] = l = [];
        l.Add(t);
    }

    public long? Match(PortablePlaylist.Item item, string? playlistPath)
    {
        if (item.Path is { } path && _paths.Match(path) is { } byPath) return byPath;
        if (item.RelativePath is { } rel && playlistPath != null && item.CueStart == null)
        {
            var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(playlistPath))!,
                rel.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (_paths.Match(full) is { } near) return near;
        }
        if (TagKey(item.Artist, item.Title) is { } key && _byTags.TryGetValue(key, out var tagged) && Closest(tagged, item) is { } byTags)
            return byTags;
        if (item.FileName is { } name && item.CueStart == null && _byFileName.TryGetValue(TextFold.Fold(name), out var named) &&
            Closest(named, item) is { } byName)
            return byName;
        return null;
    }

    private static long? Closest(List<Track> candidates, PortablePlaylist.Item item)
    {
        var filtered = candidates.Where(t => Math.Abs(t.Duration - item.Duration) <= DurationTolerance || item.Duration <= 0).ToList();
        if (filtered.Count == 0) return null;
        var best = filtered.MinBy(t => Math.Abs(t.Duration - item.Duration))!;
        var distance = Math.Abs(best.Duration - item.Duration);
        return filtered.Count(t => Math.Abs(Math.Abs(t.Duration - item.Duration) - distance) < 0.001) == 1 ? best.Id : null;
    }

    public static string? TagKey(string? artist, string title)
    {
        var t = TextFold.Fold(title.Trim());
        return t.Length == 0 ? null : TextFold.Fold((artist ?? "").Trim()) + "\u001F" + t;
    }
}

/// <summary>Дата как у Swift <c>.iso8601</c>: «2026-11-24T12:00:00Z», без долей секунды (иначе Mac не прочтёт).</summary>
public sealed class Iso8601SecondsConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTimeOffset.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
}

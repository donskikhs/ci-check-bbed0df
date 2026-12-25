using System.Text;
using System.Text.RegularExpressions;

namespace Donskikh.Core.Playlists;

/// <summary>
/// Чтение и запись M3U / M3U8 (перенос <c>M3UPlaylist.swift</c>): Extended M3U,
/// кодировки UTF-8 / UTF-16 / Windows-1251, пути Windows и Mac, относительные пути от файла плейлиста.
/// </summary>
public static partial class M3UPlaylist
{
    public sealed record Entry(string Path, double? Duration = null, string? Title = null);
    public sealed record ExportItem(string Path, double Duration, string? Artist, string Title);

    static M3UPlaylist() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Текст файла: UTF-16 с BOM, UTF-8 (с BOM или без), иначе Windows-1251, иначе Latin-1.</summary>
    public static string Decode(byte[] data)
    {
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        try
        {
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data);
            return text.StartsWith('﻿') ? text[1..] : text;
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1251).GetString(data);
        }
    }

    /// <summary>Разбирает плейлист. Относительные пути — от папки файла плейлиста. Интернет-адреса пропускаются.</summary>
    public static List<Entry> Parse(string text, string? playlistPath)
    {
        var entries = new List<Entry>();
        (double? Duration, string? Title)? pending = null;
        var baseDir = playlistPath == null ? null : System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(playlistPath));
        foreach (var raw in text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('#'))
            {
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase)) pending = ParseInfo(line[8..]);
                continue;
            }
            var path = Resolve(line, baseDir);
            if (path != null) entries.Add(new Entry(path, pending?.Duration, pending?.Title));
            pending = null;
        }
        return entries;
    }

    private static (double?, string?) ParseInfo(string value)
    {
        var comma = value.IndexOf(',');
        static double? Seconds(string s) =>
            double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
            && double.IsFinite(d) && d > 0 ? d : null;
        if (comma < 0) return (Seconds(value.Trim()), null);
        // Между длительностью и запятой бывают атрибуты (`-1 tvg-id="…"`) — берём первое число.
        var head = value[..comma].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var title = value[(comma + 1)..].Trim();
        return (Seconds(head), title.Length == 0 ? null : title);
    }

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://", RegexOptions.IgnoreCase)]
    private static partial Regex UrlScheme();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex DrivePath();

    private static string? Resolve(string line, string? baseDir)
    {
        if (line.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(line, UriKind.Absolute, out var uri) ? uri.LocalPath : Uri.UnescapeDataString(line[7..]);
        if (UrlScheme().IsMatch(line)) return null;
        // Пути с другой системы сохраняем как есть: имя файла и папок пригодится для поиска в медиатеке.
        if (DrivePath().IsMatch(line) || line.StartsWith('/') || line.StartsWith(@"\\", StringComparison.Ordinal))
            return OperatingSystem.IsWindows() ? line.Replace('/', '\\') : line;
        if (baseDir == null) return line;
        var rel = line.Replace('\\', System.IO.Path.DirectorySeparatorChar).Replace('/', System.IO.Path.DirectorySeparatorChar);
        return System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, rel));
    }

    /// <summary>Extended M3U в UTF-8 с абсолютными путями (понимают другие плееры и DJ-программы).</summary>
    public static string Encode(IEnumerable<ExportItem> items)
    {
        var sb = new StringBuilder("#EXTM3U\n");
        foreach (var item in items)
        {
            var seconds = double.IsFinite(item.Duration) && item.Duration >= 0 ? (long)Math.Round(item.Duration) : -1;
            var name = string.Join(" - ", new[] { item.Artist, item.Title }.Where(s => !string.IsNullOrEmpty(s)));
            sb.Append("#EXTINF:").Append(seconds).Append(',').Append(name.Replace('\n', ' ')).Append('\n');
            sb.Append(item.Path).Append('\n');
        }
        return sb.ToString();
    }
}

/// <summary>
/// Поиск треков медиатеки по путям из плейлиста (как <c>PlaylistPathMatcher</c>):
/// 1) точный путь (<see cref="Library.PathIndex{T}"/>: другая запись букв — только если такой путь один); 2) имя файла + папка над ним, если такой один;
/// 3) только имя файла, если такой один. Так находятся плейлисты с другого диска и даже с Mac.
/// </summary>
public sealed class PlaylistPathMatcher
{
    private readonly Library.PathIndex<long> _byPath = new();
    private readonly Dictionary<string, List<long>> _byTail = [];
    private readonly Dictionary<string, List<long>> _byName = [];

    public PlaylistPathMatcher(IEnumerable<(long Id, string Path)> library)
    {
        foreach (var (id, path) in library)
        {
            _byPath.Add(path, id);
            var key = Normalize(path);
            var parts = key.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 1) Add(_byName, parts[^1], id);
            if (parts.Length >= 2) Add(_byTail, parts[^2] + "/" + parts[^1], id);
        }
    }

    private static void Add(Dictionary<string, List<long>> map, string key, long id)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(id);
    }

    public long? Match(string path)
    {
        var found = _byPath.TryGet(path, out var id, out var exact);
        if (exact) return id;
        // Файл именно с таким именем есть на диске, но не в медиатеке — похожее имя там у другого файла.
        if (!path.All(char.IsAscii) && Library.FolderPath.IsAnotherFile(path)) return null;
        if (found) return id;
        var parts = Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && _byTail.TryGetValue(parts[^2] + "/" + parts[^1], out var tail) && tail.Count == 1) return tail[0];
        if (parts.Length >= 1 && _byName.TryGetValue(parts[^1], out var names) && names.Count == 1) return names[0];
        return null;
    }

    /// <summary>Путь без учёта формы Unicode, регистра и вида разделителей. Сам по себе не ключ файла — см. <see cref="Library.PathIndex{T}"/>.</summary>
    public static string Normalize(string path) => path.Normalize(NormalizationForm.FormC).Replace('\\', '/').ToLowerInvariant();
}

using System.Globalization;
using System.Text;
using System.Xml;
using Donskikh.Core.Database;
using Donskikh.Core.Models;

namespace Donskikh.Core.DJ;

/// <summary>Медиатека для выгрузки в DJ-программу: треки, метки, плейлисты деревом (как <c>DJLibrarySnapshot</c> на Mac).</summary>
public sealed record DJLibrarySnapshot(IReadOnlyList<Track> Tracks, IReadOnlyDictionary<long, IReadOnlyList<CuePoint>> Cues,
    IReadOnlyList<DJLibrarySnapshot.Node> Playlists, int SkippedCueTracks)
{
    public sealed record Node(string Name, IReadOnlyList<long> TrackIds, IReadOnlyList<Node> Children);

    public int PlaylistCount => Count(Playlists);
    private static int Count(IReadOnlyList<Node> nodes) => nodes.Sum(n => 1 + Count(n.Children));

    /// <summary>
    /// Снимок медиатеки. <paramref name="includeWholeLibrary"/> — все треки (Rekordbox), иначе только из плейлистов (Serato).
    /// Треки из CUE пропускаются: DJ-программы не умеют ссылаться на часть файла.
    /// </summary>
    public static DJLibrarySnapshot Make(LibraryRepository repo, bool includeWholeLibrary = true)
    {
        var all = repo.Playlists();
        var tracks = repo.AllTracks();
        IReadOnlyList<long> Own(Playlist p) => p.SmartRulesJson is { } json
            ? repo.SmartTrackIds(Core.Playlists.SmartPlaylistDefinition.FromJson(json))
            : repo.PlaylistOwnTrackIds(p.Id);
        List<Node> Children(long? parent) => all.Where(p => p.ParentId == parent).Select(p => new Node(p.Name, Own(p), Children(p.Id))).ToList();
        var roots = Children(null);
        var known = all.Select(p => p.Id).ToHashSet();
        roots.AddRange(all.Where(p => p.ParentId is { } id && !known.Contains(id)).Select(p => new Node(p.Name, Own(p), Children(p.Id))));
        IEnumerable<long> Collect(IEnumerable<Node> nodes) => nodes.SelectMany(n => n.TrackIds.Concat(Collect(n.Children)));
        var used = Collect(roots).ToHashSet();
        var chosen = includeWholeLibrary ? tracks : tracks.Where(t => used.Contains(t.Id)).ToList();
        var exportable = chosen.Where(t => !t.IsCueTrack).ToList();
        var ids = exportable.Select(t => t.Id).ToHashSet();
        List<Node> Prune(IEnumerable<Node> nodes) => nodes.Select(n => new Node(n.Name, n.TrackIds.Where(ids.Contains).ToList(), Prune(n.Children))).ToList();
        return new DJLibrarySnapshot(exportable, repo.Cues(ids), Prune(roots), chosen.Count - exportable.Count);
    }
}

/// <summary>Выгрузка для rekordbox (XML-коллекция) — как <c>RekordboxXML.swift</c>.</summary>
public static class RekordboxXml
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Encode(DJLibrarySnapshot snapshot, string appVersion)
    {
        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<DJ_PLAYLISTS Version=\"1.0.0\">\n");
        xml.Append($"  <PRODUCT Name=\"DONSKIKH Media Player\" Version=\"{Escape(appVersion)}\" Company=\"DONSKIKH\"/>\n");
        xml.Append($"  <COLLECTION Entries=\"{snapshot.Tracks.Count}\">\n");
        foreach (var t in snapshot.Tracks)
        {
            (string, string)[] attributes =
            [
                ("TrackID", t.Id.ToString(Inv)), ("Name", t.Title), ("Artist", t.Artist ?? ""), ("Album", t.Album ?? ""),
                ("Genre", t.Genre ?? ""), ("Kind", Kind(t)), ("Size", t.FileSize.ToString(Inv)),
                ("TotalTime", (double.IsFinite(t.Duration) ? (long)Math.Round(t.Duration, MidpointRounding.AwayFromZero) : 0).ToString(Inv)),
                ("DiscNumber", (t.DiscNumber ?? 0).ToString(Inv)), ("TrackNumber", (t.TrackNumber ?? 0).ToString(Inv)),
                ("Year", t.Year?.ToString(Inv) ?? ""), ("AverageBpm", Bpm(t.MixTempo)),
                ("DateAdded", DateTimeOffset.FromUnixTimeMilliseconds((long)(t.DateAdded * 1000)).UtcDateTime.ToString("yyyy-MM-dd", Inv)),
                ("BitRate", (t.Bitrate ?? 0).ToString(Inv)), ("SampleRate", (t.SampleRate ?? 0).ToString(Inv)),
                ("PlayCount", t.PlayCount.ToString(Inv)), ("Tonality", t.MusicalKey ?? ""), ("Location", Location(t.AudioPath)),
            ];
            xml.Append("    <TRACK ").Append(string.Join(" ", attributes.Select(a => $"{a.Item1}=\"{Escape(a.Item2)}\"")));
            var children = new StringBuilder();
            if (t.Analysis is { Bpm: { } bpm, BeatOffset: { } offset } && double.IsFinite(bpm) && bpm > 0 && double.IsFinite(offset))
                children.Append($"      <TEMPO Inizio=\"{Seconds(Math.Max(offset, 0))}\" Bpm=\"{Bpm(bpm)}\" Metro=\"4/4\" Battito=\"1\"/>\n");
            var cues = snapshot.Cues.TryGetValue(t.Id, out var list) ? list : [];
            foreach (var cue in cues.OrderBy(c => CuePoint.KindText(c.Kind), StringComparer.Ordinal).ThenBy(c => c.Slot))
            {
                if (!double.IsFinite(cue.Start) || cue.Start < 0) continue;
                var name = Escape(cue.Name ?? "");
                if (cue.Kind == CueKind.Hot)
                {
                    var v = int.TryParse(cue.DisplayColor, NumberStyles.HexNumber, Inv, out var x) ? x : 0xCC0000;
                    children.Append($"      <POSITION_MARK Name=\"{name}\" Type=\"0\" Start=\"{Seconds(cue.Start)}\" Num=\"{cue.Slot}\" Red=\"{v >> 16 & 0xFF}\" Green=\"{v >> 8 & 0xFF}\" Blue=\"{v & 0xFF}\"/>\n");
                }
                else if (cue.End is { } end && double.IsFinite(end) && end > cue.Start)
                {
                    children.Append($"      <POSITION_MARK Name=\"{name}\" Type=\"4\" Start=\"{Seconds(cue.Start)}\" End=\"{Seconds(end)}\" Num=\"-1\"/>\n");
                }
            }
            xml.Append(children.Length == 0 ? "/>\n" : ">\n" + children + "    </TRACK>\n");
        }
        xml.Append("  </COLLECTION>\n  <PLAYLISTS>\n");
        xml.Append($"    <NODE Type=\"0\" Name=\"ROOT\" Count=\"{snapshot.Playlists.Count}\">\n");
        foreach (var node in snapshot.Playlists) xml.Append(EncodeNode(node, 6));
        xml.Append("    </NODE>\n  </PLAYLISTS>\n</DJ_PLAYLISTS>\n");
        return xml.ToString();
    }

    private static string EncodeNode(DJLibrarySnapshot.Node node, int indent)
    {
        var pad = new string(' ', indent);
        string Playlist(string name, IReadOnlyList<long> ids)
        {
            var text = $"{pad}<NODE Name=\"{Escape(name)}\" Type=\"1\" KeyType=\"0\" Entries=\"{ids.Count}\"";
            if (ids.Count == 0) return text + "/>\n";
            var sb = new StringBuilder(text + ">\n");
            foreach (var id in ids) sb.Append($"{pad}  <TRACK Key=\"{id}\"/>\n");
            return sb + $"{pad}</NODE>\n";
        }
        if (node.Children.Count == 0) return Playlist(node.Name, node.TrackIds);
        var inner = node.TrackIds.Count == 0 ? [] : new[] { Playlist(node.Name, node.TrackIds).Replace("\n" + pad, "\n" + pad + "  ") };
        var result = new StringBuilder($"{pad}<NODE Type=\"0\" Name=\"{Escape(node.Name)}\" Count=\"{node.Children.Count + inner.Length}\">\n");
        foreach (var item in inner) result.Append("  ").Append(item);
        foreach (var child in node.Children) result.Append(EncodeNode(child, indent + 2));
        return result + $"{pad}</NODE>\n";
    }

    /// <summary>Путь файла → «file://localhost/C:/Music/a%20b.mp3» (и «file://localhost/Users/…» на Mac).</summary>
    public static string Location(string path) =>
        new Uri(Path.GetFullPath(path)).AbsoluteUri.Replace("file:///", "file://localhost/");

    /// <summary>«file://localhost/C:/Music/a%20b.mp3» → путь файла, буквами программы: «й» двумя знаками — другое имя файла.</summary>
    public static string? PathFromLocation(string location)
    {
        if (!Uri.TryCreate(location.Replace("file://localhost/", "file:///"), UriKind.Absolute, out var uri) || !uri.IsFile) return null;
        var path = uri.LocalPath;
        return string.IsNullOrEmpty(path) ? null : path;
    }

    public static string Kind(Track t) => Path.GetExtension(t.AudioPath).ToLowerInvariant() switch
    {
        ".mp3" => "MP3 File", ".flac" => "FLAC File", ".wav" => "WAV File", ".aif" or ".aiff" => "AIFF File",
        ".m4a" or ".m4b" or ".mp4" or ".aac" => "M4A File", _ => $"{t.Format} File",
    };

    public static string Escape(string text)
    {
        var sb = new StringBuilder();
        foreach (var r in text.EnumerateRunes())
        {
            switch (r.Value)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                case '\t' or '\n' or '\r': sb.Append(' '); break;
                default:
                    if (r.Value < 0x20 || r.Value is 0xFFFE or 0xFFFF) continue;
                    sb.Append(r.ToString());
                    break;
            }
        }
        return sb.ToString();
    }

    private static string Seconds(double v) => v.ToString("0.000", Inv);
    private static string Bpm(double? v) => v is { } b && double.IsFinite(b) && b > 0 ? b.ToString("0.00", Inv) : "0.00";
}

/// <summary>Креты Serato DJ (<c>_Serato_/Subcrates/*.crate</c>) — как <c>SeratoCrates.swift</c>.</summary>
public static class SeratoCrates
{
    public sealed record CrateFile(string FileName, byte[] Data, int TrackCount);

    public static List<CrateFile> Crates(DJLibrarySnapshot snapshot)
    {
        var tracks = snapshot.Tracks.ToDictionary(t => t.Id);
        var result = new List<CrateFile>();
        void Walk(IEnumerable<DJLibrarySnapshot.Node> nodes, List<string> prefix)
        {
            foreach (var node in nodes)
            {
                var path = new List<string>(prefix) { SafeName(node.Name) };
                var paths = node.TrackIds.Where(tracks.ContainsKey).Select(id => tracks[id].AudioPath).ToList();
                result.Add(new CrateFile(string.Join("%%", path) + ".crate", Crate(paths), paths.Count));
                Walk(node.Children, path);
            }
        }
        Walk(snapshot.Playlists, []);
        var seen = new Dictionary<string, int>();
        return result.Select(f =>
        {
            var key = f.FileName.ToLowerInvariant();
            if (seen.TryGetValue(key, out var count))
            {
                seen[key] = count + 1;
                return f with { FileName = f.FileName[..^".crate".Length] + $" ({count + 1}).crate" };
            }
            seen[key] = 1;
            return f;
        }).ToList();
    }

    /// <summary>
    /// Путь в крате — от корня диска, без буквы диска и с «/» (как пишет Serato: «Users/…/a.mp3»).
    /// </summary>
    public static string CratePath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        return full[root.Length..].Replace('\\', '/').TrimStart('/');
    }

    public static byte[] Crate(IEnumerable<string> paths)
    {
        var data = new List<byte>(Record("vrsn", Utf16("1.0/Serato ScratchLive Crate")));
        data.AddRange(Record("osrt", [.. Record("tvcn", Utf16("key")), .. Record("brev", [0])]));
        foreach (var column in new[] { "song", "artist", "bpm", "key", "album", "length" })
            data.AddRange(Record("ovct", [.. Record("tvcn", Utf16(column)), .. Record("tvcw", Utf16("0"))]));
        foreach (var path in paths) data.AddRange(Record("otrk", Record("ptrk", Utf16(CratePath(path)))));
        return [.. data];
    }

    public static List<string> TrackPaths(byte[] data)
    {
        var result = new List<string>();
        foreach (var (tag, body) in Records(data))
            if (tag == "otrk")
                foreach (var (inner, value) in Records(body))
                    if (inner == "ptrk") result.Add(Encoding.BigEndianUnicode.GetString(value));
        return result;
    }

    /// <summary>Крет дописан до конца: записи идут ровно до конца файла (оборванный — неполный, Mac 1.1.13).</summary>
    public static bool IsComplete(byte[] b)
    {
        var i = 0;
        while (i + 8 <= b.Length)
        {
            var length = (long)(uint)(b[i + 4] << 24 | b[i + 5] << 16 | b[i + 6] << 8 | b[i + 7]);
            if (i + 8 + length > b.Length) return false;
            i += 8 + (int)length;
        }
        return i == b.Length && b.Length > 0;
    }

    public static List<(string Tag, byte[] Body)> Records(byte[] b)
    {
        var result = new List<(string, byte[])>();
        var i = 0;
        while (i + 8 <= b.Length)
        {
            var tag = Encoding.ASCII.GetString(b, i, 4);
            var length = (long)((uint)(b[i + 4] << 24 | b[i + 5] << 16 | b[i + 6] << 8 | b[i + 7]));
            var start = i + 8;
            if (start + length > b.Length) break;
            result.Add((tag, b[start..(start + (int)length)]));
            i = start + (int)length;
        }
        return result;
    }

    public static string SafeName(string name)
    {
        var text = name.Replace("%%", "%");
        foreach (var c in new[] { "/", ":", "\\", "\n", "\r", "\t" }) text = text.Replace(c, "-");
        text = text.Trim();
        return text.Length == 0 ? "Playlist" : text[..Math.Min(text.Length, 120)];
    }

    public static string SubcratesFolder(string chosen) =>
        Path.GetFileName(chosen.TrimEnd(Path.DirectorySeparatorChar, '/')).Equals("Subcrates", StringComparison.OrdinalIgnoreCase)
            ? chosen : Path.Combine(chosen, "Subcrates");

    public static List<string> Conflicts(IEnumerable<CrateFile> crates, string chosen)
    {
        var folder = SubcratesFolder(chosen);
        return crates.Select(c => c.FileName).Where(n => File.Exists(Path.Combine(folder, n))).ToList();
    }

    /// <summary>Записать креты; одноимённые прежние сначала копируются в «DONSKIKH backup ДАТА» рядом с Subcrates.</summary>
    public static (int Written, int BackedUp) Write(IReadOnlyList<CrateFile> crates, string chosen, DateTime? now = null)
    {
        var folder = SubcratesFolder(chosen);
        Directory.CreateDirectory(folder);
        var existing = crates.Select(c => Path.Combine(folder, c.FileName)).Where(File.Exists).ToList();
        if (existing.Count > 0)
        {
            var backup = Path.Combine(Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar))!,
                $"DONSKIKH backup {(now ?? DateTime.Now).ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)}");
            Directory.CreateDirectory(backup);
            foreach (var f in existing) File.Copy(f, Path.Combine(backup, Path.GetFileName(f)), overwrite: true);
        }
        foreach (var crate in crates)
        {
            var target = Path.Combine(folder, crate.FileName);
            var temp = target + ".tmp";
            File.WriteAllBytes(temp, crate.Data);
            File.Move(temp, target, overwrite: true);
        }
        return (crates.Count, existing.Count);
    }

    /// <summary>Пути треков крата: от корня диска, на котором лежит папка Serato.</summary>
    public static List<string> PlaylistFiles(string crateFile) => PlaylistFiles(crateFile, File.ReadAllBytes(crateFile));

    /// <summary>То же по уже прочитанным байтам — проверка целости и разбор идут по одному чтению (аудит 01.12).</summary>
    public static List<string> PlaylistFiles(string crateFile, byte[] data)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(crateFile)) ?? "/";
        if (root == "/" && Path.GetFullPath(crateFile).Split('/') is { Length: > 3 } parts && parts[1] == "Volumes") root = $"/Volumes/{parts[2]}/";
        return TrackPaths(data)
            .Select(p => Path.Combine(root, p.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)))
            .ToList();
    }

    public static string[] PlaylistPath(string crateFile) =>
        Path.GetFileNameWithoutExtension(crateFile).Split("%%", StringSplitOptions.RemoveEmptyEntries);

    private static byte[] Record(string tag, byte[] body)
    {
        var n = (uint)body.Length;
        return [.. Encoding.ASCII.GetBytes(tag[..4]), (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n, .. body];
    }

    private static byte[] Utf16(string text) => Encoding.BigEndianUnicode.GetBytes(text);
}

/// <summary>
/// Синхронизация с библиотекой DJ-программы (только чтение: в Serato и rekordbox ничего не пишется) — как
/// <c>DJLibrarySync.swift</c>: плейлисты программы зеркалом в папке плейлистов «Serato» / «rekordbox».
/// </summary>
public static partial class DJLibrarySync
{
    public enum Source { Serato, Rekordbox, VirtualDJ, ITunes, Traktor }
    public static string RootName(this Source s) => s switch
    {
        Source.Serato => "Serato", Source.Rekordbox => "rekordbox", Source.VirtualDJ => "VirtualDJ", Source.Traktor => "Traktor", _ => "iTunes",
    };
    public static string Key(this Source s) => s switch
    {
        Source.Serato => "serato", Source.Rekordbox => "rekordbox", Source.VirtualDJ => "virtualdj", Source.Traktor => "traktor", _ => "itunes",
    };

    /// <summary>Плейлист программы: путь папок, файлы; <c>Identity</c> — постоянные номера уровней (iTunes, Mac 1.1.13);
    /// <c>FormerIdentity</c> — какими они были в 0.19.5 (Traktor): зеркало находится по ним и переходит на новые.</summary>
    public sealed record SyncPlaylist(IReadOnlyList<string> Path, IReadOnlyList<string> Files, IReadOnlyList<string>? Identity = null,
        IReadOnlyList<string>? FormerIdentity = null);

    /// <summary>
    /// Библиотека программы. <c>IsIncomplete</c> — что-то не прочитано (оборванный список, нет доступа): зеркало
    /// прочитанного обновляется, но ничего не предлагается убрать (Mac 1.1.13, Codex P1). <c>Elsewhere</c> — файлы с другого
    /// компьютера (коллекция Traktor с Mac): ищутся по остатку пути.
    /// </summary>
    public sealed record Library(IReadOnlyList<SyncPlaylist> Playlists, IReadOnlyDictionary<string, int> Ratings, int SkippedSmart,
        bool IsIncomplete = false, IReadOnlyList<IReadOnlyList<string>>? Unreadable = null, IReadOnlySet<string>? Elsewhere = null);

    /// <summary>
    /// Одноимённые плейлисты не сливаются: «Имя (2)», «Имя (3)» (Mac 1.1.14, аудит 01.12 P1). Придуманное имя не занимает
    /// настоящее: рядом с «Имя», «Имя», «Имя (2)» второй станет «Имя (3)», иначе зеркало «Имя (2)» получило бы чужие треки.
    /// </summary>
    public static Library Disambiguate(Library library)
    {
        var used = new HashSet<string>((library.Unreadable ?? []).Select(p => string.Join(Separator, p)));
        var real = library.Playlists.Select(p => string.Join(Separator, p.Path)).ToHashSet();
        var numbers = new Dictionary<string, int>(); // сотня тысяч одноимённых не перебирает номера каждый раз с начала
        var result = new List<SyncPlaylist>();
        foreach (var playlist in library.Playlists)
        {
            var own = string.Join(Separator, playlist.Path);
            if (playlist.Path.Count == 0 || used.Add(own)) { result.Add(playlist); continue; }
            var path = playlist.Path.ToList();
            var number = numbers.GetValueOrDefault(own, 1);
            string key;
            do
            {
                path[^1] = $"{playlist.Path[^1]} ({++number})";
                key = string.Join(Separator, path);
            }
            while (real.Contains(key) || !used.Add(key));
            numbers[own] = number;
            result.Add(playlist with { Path = path });
        }
        return library with { Playlists = result };
    }

    /// <summary>
    /// Оценки файлов. Один файл записан дважды с разными оценками — какая верна, неизвестно: не переносится ни одна.
    /// </summary>
    internal sealed class RatingMap
    {
        private readonly HashSet<string> _conflicts = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string path, int stars)
        {
            if (stars <= 0 || _conflicts.Contains(path)) return;
            if (Values.TryAdd(path, stars) || Values[path] == stars) return;
            Values.Remove(path);
            _conflicts.Add(path);
        }
    }

    internal static SyncException TooBig(Source source) => new(Localizer.F(
        "Библиотека {0} не прочитана: в файле слишком много записей или слишком глубокая вложенность. Возможно, он повреждён. В плеере ничего не изменилось.",
        source.RootName()), damaged: true);

    /// <summary>
    /// VirtualDJ (Mac 1.1.13; только чтение): <c>database.xml</c> — рейтинг (<c>&lt;Song FilePath&gt;&lt;Tags Stars&gt;</c>),
    /// <c>MyLists/**/*.vdjfolder</c> — свои списки с вложенностью папок, <c>Playlists/*.m3u</c> — старые плейлисты.
    /// Фильтр-папки (умные) не переносятся. Оборванный список не подменяет прежний состав.
    /// </summary>
    public static Library VirtualDJ(string folder, CancellationToken ct = default)
    {
        var database = Path.Combine(folder, "database.xml");
        var myLists = Path.Combine(folder, "MyLists");
        var playlistsFolder = Path.Combine(folder, "Playlists");
        if (!File.Exists(database) && !Directory.Exists(myLists))
            throw new SyncException(Localizer.T("В выбранной папке нет библиотеки VirtualDJ. Выберите папку «VirtualDJ» (обычно «Документы → VirtualDJ»)."));
        var ratings = new RatingMap();
        var incomplete = false;
        var unreadable = new List<IReadOnlyList<string>>();
        if (File.Exists(database))
        {
            try
            {
                var doc = LimitedXml.Load(database, ct);
                foreach (XmlElement song in doc.GetElementsByTagName("Song"))
                    if (song.GetAttribute("FilePath") is { Length: > 0 } path && song["Tags"]?.GetAttribute("Stars") is { } stars
                        && int.TryParse(stars, out var n) && n > 0) ratings.Add(path, Math.Min(n, 5));
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException) { incomplete = true; }
        }
        var playlists = new List<SyncPlaylist>();
        var skipped = 0;
        if (Directory.Exists(myLists))
        {
            List<string> files;
            try { files = Directory.EnumerateFiles(myLists, "*.vdjfolder", SearchOption.AllDirectories).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { files = []; incomplete = true; }
            foreach (var file in files.OrderBy(f => f, Core.Library.NaturalComparer.Instance))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(myLists, Path.ChangeExtension(file, null)).Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
                if (relative.Length == 0) continue;
                try
                {
                    var doc = LimitedXml.Load(file, ct);
                    if (doc.GetElementsByTagName("FilterFolder").Count > 0 || doc.DocumentElement?.Name.Equals("filterfolder", StringComparison.OrdinalIgnoreCase) == true)
                    { skipped++; continue; }
                    var songs = doc.SelectNodes("//*[translate(local-name(),'SONG','song')='song']")!.OfType<XmlElement>()
                        .Select(e => e.GetAttribute("path") is { Length: > 0 } p ? p : e.GetAttribute("FilePath"))
                        .Where(p => p.Length > 0).ToList();
                    playlists.Add(new SyncPlaylist(relative, songs));
                }
                catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
                {
                    unreadable.Add(relative);
                    incomplete = true;
                }
            }
        }
        if (Directory.Exists(playlistsFolder))
        {
            List<string> m3us;
            try { m3us = Directory.EnumerateFiles(playlistsFolder).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".m3u" or ".m3u8").ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { m3us = []; incomplete = true; }
            foreach (var m3u in m3us.OrderBy(f => Path.GetFileName(f), Core.Library.NaturalComparer.Instance))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileNameWithoutExtension(m3u);
                try
                {
                    var lines = File.ReadAllLines(m3u).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))
                        .Select(l => RekordboxXml.PathFromLocation(l) ?? (Path.IsPathRooted(l) ? l : Path.GetFullPath(Path.Combine(playlistsFolder, l))))
                        .ToList();
                    playlists.Add(new SyncPlaylist([name], lines));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable.Add([name]); incomplete = true; }
            }
        }
        return Disambiguate(new Library(playlists, ratings.Values, skipped, incomplete, unreadable));
    }

    /// <summary>
    /// iTunes (Windows) / «Музыка» — файл медиатеки «iTunes Library.xml» (Mac 1.1.13): плейлисты по вложенности папок,
    /// каждый уровень привязан к Persistent ID (одноимённые различаются, переименование переименовывает); служебные
    /// разделы, умные плейлисты и треки без файла на диске не переносятся. Рейтинг 0…100 → звёзды (без «из альбома»).
    /// </summary>
    public static Library ITunesXml(string xml, CancellationToken ct = default)
    {
        XmlDocument doc;
        try { doc = LimitedXml.Parse(xml, ct); }
        catch (XmlLimitException) { throw TooBig(Source.ITunes); }
        catch (XmlException) { throw NotITunes(); }
        if (doc.SelectSingleNode("/plist/dict") is not XmlElement rootDict) throw NotITunes();
        var root = PlistDict(rootDict);
        if (root.GetValueOrDefault("Tracks") is not Dictionary<string, object?> tracks || root.GetValueOrDefault("Playlists") is not List<object?> items)
            throw NotITunes();
        var paths = new Dictionary<long, string>();
        var ratings = new RatingMap();
        foreach (var t in tracks.Values.OfType<Dictionary<string, object?>>())
        {
            if (t.GetValueOrDefault("Track ID") is not long id || t.GetValueOrDefault("Location") is not string location
                || RekordboxXml.PathFromLocation(location) is not { } path) continue;
            paths[id] = path;
            if (t.GetValueOrDefault("Rating") is long r && r > 0 && t.GetValueOrDefault("Rating Computed") is not true)
                ratings.Add(path, (int)Math.Clamp(Math.Round(r / 20.0, MidpointRounding.AwayFromZero), 0, 5));
        }
        var entries = items.OfType<Dictionary<string, object?>>().Select(i => (
            Id: i.GetValueOrDefault("Playlist Persistent ID") as string ?? (i.GetValueOrDefault("Playlist ID") is long pid ? pid.ToString(System.Globalization.CultureInfo.InvariantCulture) : "name:" + i.GetValueOrDefault("Name")),
            Parent: i.GetValueOrDefault("Parent Persistent ID") as string,
            Name: i.GetValueOrDefault("Name") as string ?? "",
            Folder: i.GetValueOrDefault("Folder") is true,
            Smart: i.ContainsKey("Smart Info"),
            Special: i.GetValueOrDefault("Master") is true || i.ContainsKey("Distinguished Kind") || i.GetValueOrDefault("Visible") is false,
            Files: (i.GetValueOrDefault("Playlist Items") as List<object?> ?? []).OfType<Dictionary<string, object?>>()
                .Select(x => x.GetValueOrDefault("Track ID") is long tid ? paths.GetValueOrDefault(tid) : null).OfType<string>().ToList()
        )).ToList();
        // Без постоянного номера или с повтором чужого плейлисты не сливаются; первый сохраняет прежний ключ зеркала.
        var ids = new Dictionary<string, int>();
        for (var i = 0; i < entries.Count; i++)
            if ((ids[entries[i].Id] = ids.GetValueOrDefault(entries[i].Id) + 1) is var copy and > 1) entries[i] = entries[i] with { Id = $"copy#{copy}:{entries[i].Id}" };
        var byId = entries.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First());
        var playlists = new List<SyncPlaylist>();
        var skipped = 0;
        foreach (var e in entries.Where(e => !e.Special && !e.Folder))
        {
            ct.ThrowIfCancellationRequested();
            if (e.Smart) { skipped++; continue; }
            var chain = new List<(string Id, string Name)> { (e.Id, e.Name) };
            var seen = new HashSet<string> { e.Id };
            for (var parent = e.Parent; parent != null && byId.TryGetValue(parent, out var folder) && seen.Add(parent); parent = folder.Parent)
                chain.Insert(0, (folder.Id, folder.Name));
            playlists.Add(new SyncPlaylist(chain.Select(c => c.Name).ToList(), e.Files, chain.Select(c => c.Id).ToList()));
        }
        return new Library(playlists, ratings.Values, skipped);
    }

    private static SyncException NotITunes() =>
        new(Localizer.T("Это не файл медиатеки iTunes. В iTunes: «Правка → Настройки → Дополнения → Предоставлять доступ к XML-файлу медиатеки iTunes» — файл «iTunes Library.xml» в папке «Музыка → iTunes»."));

    /// <summary>Разбор plist XML: dict → словарь, array → список, integer → long, string/date → строка, true/false → bool.</summary>
    private static Dictionary<string, object?> PlistDict(XmlElement dict)
    {
        var result = new Dictionary<string, object?>();
        string? key = null;
        foreach (var child in dict.ChildNodes.OfType<XmlElement>())
        {
            if (child.Name == "key") { key = child.InnerText; continue; }
            if (key != null) { result[key] = PlistValue(child); key = null; }
        }
        return result;
    }

    private static object? PlistValue(XmlElement e) => e.Name switch
    {
        "dict" => PlistDict(e),
        "array" => e.ChildNodes.OfType<XmlElement>().Select(PlistValue).ToList(),
        "integer" => long.TryParse(e.InnerText, out var n) ? n : null,
        "true" => true,
        "false" => false,
        _ => e.InnerText,
    };

    /// <summary><c>Damaged</c> — источник выбран верно, но файл не дописан: выбор не забывается.</summary>
    public sealed class SyncException(string message, bool damaged = false) : Exception(message)
    {
        public bool Damaged => damaged;
    }

    /// <summary>Все креты папки <c>_Serato_/Subcrates</c>; умные креты (SmartCrates) только считаются.</summary>
    public static Library Serato(string folder, CancellationToken ct = default)
    {
        var sub = Path.Combine(folder, "Subcrates");
        if (!Directory.Exists(sub))
            throw new SyncException(Localizer.T("В выбранной папке нет кретов Serato. Выберите папку «_Serato_» (обычно «Музыка → _Serato_»)."));
        var crates = Directory.EnumerateFiles(sub, "*.crate").OrderBy(f => Path.GetFileName(f), Core.Library.NaturalComparer.Instance).ToList();
        var playlists = new List<SyncPlaylist>();
        var unreadable = new List<IReadOnlyList<string>>();
        foreach (var crate in crates)
        {
            ct.ThrowIfCancellationRequested();
            var path = SeratoCrates.PlaylistPath(crate);
            if (path.Length == 0) continue;
            // Недописанный или обрезанный крет не урезает плейлист зеркала — итог «прочитано не всё» (Mac 1.1.13).
            try
            {
                var data = File.ReadAllBytes(crate);
                if (!SeratoCrates.IsComplete(data)) { unreadable.Add(path); continue; }
                playlists.Add(new SyncPlaylist(path, SeratoCrates.PlaylistFiles(crate, data)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable.Add(path); }
        }
        var smart = Path.Combine(folder, "SmartCrates");
        var skipped = Directory.Exists(smart) ? Directory.EnumerateFiles(smart, "*.scrate").Count() : 0;
        // «A%%B» и «A%%%%B» — разные файлы с одним путём.
        return Disambiguate(new Library(playlists, new Dictionary<string, int>(), skipped, unreadable.Count > 0, unreadable));
    }

    /// <summary>XML-выгрузка коллекции rekordbox («Файл → Экспортировать коллекцию в формате xml»).</summary>
    public static Library Rekordbox(string xml, CancellationToken ct = default)
    {
        XmlDocument doc;
        try { doc = LimitedXml.Parse(xml, ct); }
        catch (XmlLimitException) { throw TooBig(Source.Rekordbox); }
        catch (XmlException) { throw NotRekordbox(); }
        if (doc.DocumentElement?.Name != "DJ_PLAYLISTS") throw NotRekordbox();
        var tracks = new Dictionary<string, string>();
        var ratings = new RatingMap();
        foreach (XmlElement t in doc.SelectNodes("/DJ_PLAYLISTS/COLLECTION/TRACK")!)
        {
            if (t.GetAttribute("TrackID") is not { Length: > 0 } id || RekordboxXml.PathFromLocation(t.GetAttribute("Location")) is not { } path) continue;
            tracks[id] = path;
            if (int.TryParse(t.GetAttribute("Rating"), out var r) && r > 0) ratings.Add(path, Stars(r));
        }
        var playlists = new List<SyncPlaylist>();
        var skipped = 0;
        void Walk(XmlElement node, List<string> folders)
        {
            foreach (var child in node.ChildNodes.OfType<XmlElement>().Where(e => e.Name == "NODE"))
            {
                ct.ThrowIfCancellationRequested();
                var name = child.GetAttribute("Name");
                if (child.GetAttribute("Type") == "0") { Walk(child, [.. folders, name]); continue; }
                if (child.HasAttribute("SmartList")) skipped++;
                var byLocation = child.GetAttribute("KeyType") == "1";
                var files = child.ChildNodes.OfType<XmlElement>().Where(e => e.Name == "TRACK").Select(e => e.GetAttribute("Key"))
                    .Select(k => byLocation ? RekordboxXml.PathFromLocation(k) : tracks.GetValueOrDefault(k)).OfType<string>().ToList();
                playlists.Add(new SyncPlaylist([.. folders, name], files));
            }
        }
        if (doc.SelectSingleNode("/DJ_PLAYLISTS/PLAYLISTS/NODE") is XmlElement root) Walk(root, []);
        // Служебный список rekordbox («CUE Analysis Playlist» в корне) не переносится (Mac 1.1.13).
        playlists.RemoveAll(p => p.Path is ["CUE Analysis Playlist"]);
        return Disambiguate(new Library(playlists, ratings.Values, skipped));
    }

    private static SyncException NotRekordbox() => new(Localizer.T("Это не выгрузка коллекции rekordbox. В rekordbox: «Файл → Экспортировать коллекцию в формате xml»."));

    /// <summary>Рейтинг rekordbox (0, 51, 102, 153, 204, 255) → звёзды 0…5.</summary>
    public static int Stars(int value) => Math.Clamp((int)Math.Round(value / 51.0, MidpointRounding.AwayFromZero), 0, 5);

    public sealed record Report
    {
        public int Playlists, Created, Removed, Found, Unavailable, Missing, Rated, RatingConflicts, SkippedSmart;
        public bool Incomplete;

        public string Describe() =>
            Localizer.F("Плейлистов: {0} (новых {1}, убрано {2}). Треков найдено в медиатеке: {3}.", Playlists, Created, Removed, Found) +
            (Unavailable > 0 ? Localizer.F("\nНе в медиатеке: {0}", Unavailable) + (Missing > 0 ? Localizer.F(" (из них файлов нет на диске: {0})", Missing) : "") +
                Localizer.T(". Добавьте их папки в медиатеку и синхронизируйте снова.") : "") +
            (Rated > 0 ? Localizer.F("\nРейтинг перенесён: {0}.", Rated) : "") +
            (SkippedSmart > 0 ? Localizer.F("\nУмные плейлисты программы пропущены: {0} (их правила не переносятся).", SkippedSmart) : "") +
            (Incomplete ? Localizer.T("\nСинхронизация завершена не полностью: часть списков не прочитана — прежнее зеркало сохранено.") : "");
    }

    /// <summary>
    /// Что создала сама синхронизация (как <c>sync.mirror.owned</c> на Mac 1.1.9): корень зеркала и плейлисты по пути
    /// в программе, у каждого — треки, которые поставила синхронизация. Менять и убирать можно только это:
    /// свои плейлисты пользователя (даже одноимённые) и треки, добавленные им вручную, не трогаются.
    /// </summary>
    public sealed class Ownership
    {
        public long? Root { get; set; }
        public Dictionary<string, OwnedPlaylist> Playlists { get; set; } = [];

        public string ToJson() => System.Text.Json.JsonSerializer.Serialize(this);

        public static Ownership FromJson(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new();
            try { return System.Text.Json.JsonSerializer.Deserialize<Ownership>(json) ?? new(); }
            catch (System.Text.Json.JsonException) { return new(); }
        }
    }

    public sealed class OwnedPlaylist
    {
        public long Id { get; set; }
        public List<long> Synced { get; set; } = [];
    }

    /// <summary>
    /// Результат: отчёт и плейлисты зеркала, которых больше нет в программе (убираются только с согласия);
    /// <c>Legacy</c> — новое имя зеркала 0.9–0.11, отданного пользователю.
    /// </summary>
    public sealed record Result(Report Report, IReadOnlyList<(string Key, string Name)> Stale, string? Legacy = null);

    private const char Separator = '\u001F';

    /// <summary>
    /// Зеркало: корневая папка плейлистов программы, плейлисты с той же вложенностью; содержимое — из программы,
    /// плюс треки, добавленные пользователем. Треки ищутся по пути в медиатеке (новые файлы не импортируются).
    /// Плейлисты, пропавшие в программе, не удаляются — возвращаются в <see cref="Result.Stale"/>.
    /// </summary>
    /// <remarks>В программе — через <see cref="Synchronize"/>: здесь ни транзакции, ни записи <paramref name="owned"/>.</remarks>
    public static Result Apply(LibraryRepository repo, Library library, Source source, Ownership owned, CancellationToken ct = default)
    {
        var report = new Report { Playlists = library.Playlists.Count, SkippedSmart = library.SkippedSmart };
        var find = new TrackFinder(repo.AllTracks(), library.Elsewhere, ct);
        // Зеркала по id; одно чтение на всю синхронизацию — дальше список ведётся здесь же.
        var lists = repo.Playlists().Where(p => !p.IsSmart).ToDictionary(p => p.Id, p => (p.Name, p.ParentId));
        // Удалённые пользователем плейлисты больше не наши.
        foreach (var key in owned.Playlists.Where(kv => !lists.ContainsKey(kv.Value.Id)).Select(kv => kv.Key).ToList()) owned.Playlists.Remove(key);
        if (owned.Root is not { } root || !lists.ContainsKey(root)) owned.Root = root = repo.CreatePlaylist(source.RootName());

        var paths = library.Playlists.Select(p => Keys(p.Path, p.Identity)).ToList();
        var used = paths.SelectMany(k => k).ToHashSet();
        for (var i = 0; i < library.Playlists.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var playlist = library.Playlists[i];
            if (playlist.Path.Count == 0) continue;
            var former = playlist.FormerIdentity == null ? null : Keys(playlist.Path, playlist.FormerIdentity);
            var parent = root;
            for (var level = 0; level < playlist.Path.Count; level++)
            {
                var key = paths[i][level];
                var name = playlist.Path[level].Trim();
                if (!owned.Playlists.TryGetValue(key, out var mine) && former != null && !used.Contains(former[level])
                    && owned.Playlists.Remove(former[level], out mine))
                {
                    // Зеркало 0.19.5 под прежним ключом — то же самое. Если прежний ключ папки занял настоящий сосед,
                    // вложенное переезжает в свою папку; вынесенное пользователем из зеркала остаётся, где лежит.
                    owned.Playlists[key] = mine;
                    if (lists[mine.Id].ParentId is { } at && at != parent && (at == root || owned.Playlists.Values.Any(o => o.Id == at))
                        && repo.SetPlaylistParent(mine.Id, parent)) lists[mine.Id] = (lists[mine.Id].Name, parent);
                }
                if (mine != null)
                {
                    parent = mine.Id;
                    if (playlist.Identity != null && lists[mine.Id].Name != name)
                    {
                        repo.RenamePlaylist(mine.Id, name);
                        lists[mine.Id] = (name, lists[mine.Id].ParentId);
                    }
                }
                else
                {
                    var id = repo.CreatePlaylist(name, parent);
                    owned.Playlists[key] = new OwnedPlaylist { Id = id };
                    lists[id] = (name, parent);
                    parent = id;
                    report.Created++;
                }
            }
            var target = owned.Playlists[paths[i][^1]];
            var ids = new List<long>();
            foreach (var file in playlist.Files)
            {
                if (find.Find(file) is { } id) { ids.Add(id); report.Found++; }
                else
                {
                    ct.ThrowIfCancellationRequested(); // проверка файла на спящем диске — секунды
                    report.Unavailable++;
                    // Сетевой путь из чужого файла сами не открываем: проверка отдала бы серверу вход Windows.
                    if (!NetworkPath.IsNetwork(file) && !File.Exists(file)) report.Missing++;
                }
            }
            // Треки, которые пользователь добавил сам (их не ставила синхронизация), остаются в конце.
            var previous = new List<long>(target.Synced);
            var extras = new List<long>();
            foreach (var id in repo.PlaylistOwnTrackIds(target.Id))
                if (!previous.Remove(id) && !ids.Contains(id)) extras.Add(id);
            repo.ReplacePlaylistEntries(target.Id, [.. ids, .. extras]);
            target.Synced = ids;
        }
        // Пустая выгрузка (сбой программы, другой файл) или прочитанная не полностью ничего не предлагает убрать.
        report.Incomplete = library.IsIncomplete;
        var stale = library.Playlists.Count == 0 || library.IsIncomplete ? [] : owned.Playlists
            .Where(kv => !used.Contains(kv.Key))
            .OrderByDescending(kv => kv.Key.Count(c => c == Separator))
            .Select(kv => (kv.Key, lists[kv.Value.Id].Name))
            .ToList();
        ct.ThrowIfCancellationRequested();
        ApplyRatings(repo, library, find, report);
        return new Result(report, stale);
    }

    /// <summary>Ключ каждого уровня плейлиста в <see cref="Ownership.Playlists"/>: по постоянным номерам, если они есть, иначе по именам.</summary>
    private static List<string> Keys(IReadOnlyList<string> path, IReadOnlyList<string>? identity)
    {
        var byIdentity = identity != null && identity.Count == path.Count;
        var keys = new List<string>(path.Count);
        for (var level = 0; level < path.Count; level++)
            keys.Add((level == 0 ? "" : keys[^1]) + Separator + (byIdentity ? "\u001E" + identity![level] : path[level]));
        return keys;
    }

    /// <summary>
    /// Рейтинг заменяет поставленный в плеере, поэтому нужна уверенность: трек с другого компьютера должен совпасть хотя бы
    /// двумя папками, запись с точным путём важнее такой, а две одинаково верные записи с разными оценками — не оценка.
    /// </summary>
    private static void ApplyRatings(LibraryRepository repo, Library library, TrackFinder find, Report report)
    {
        var rates = new Dictionary<long, (int Trust, int Stars, bool Conflict)>();
        foreach (var (file, stars) in library.Ratings)
        {
            var here = find.Here(file);
            if ((here?.Id ?? find.Moved(file, minTail: 3)) is not { } id) continue;
            var trust = here is { } h ? h.Exact ? 2 : 1 : 0; // свои буквы пути → те же буквы другой формой → остаток пути
            if (!rates.TryGetValue(id, out var known) || trust > known.Trust) rates[id] = (trust, stars, false);
            else if (known.Trust == trust && known.Stars != stars) rates[id] = known with { Conflict = true };
        }
        foreach (var group in rates.Where(r => !r.Value.Conflict).GroupBy(r => r.Value.Stars))
        {
            repo.SetRating(group.Select(r => r.Key), group.Key);
            report.Rated += group.Count();
        }
        report.RatingConflicts = rates.Count(r => r.Value.Conflict);
    }

    /// <summary>Файл программы → трек медиатеки.</summary>
    private sealed class TrackFinder
    {
        private readonly Core.Library.PathIndex<long> _byPath = new();
        private readonly Dictionary<string, OtherComputerPaths.Found> _moved;

        public TrackFinder(IReadOnlyList<Models.Track> tracks, IReadOnlySet<string>? elsewhere, CancellationToken ct)
        {
            foreach (var t in tracks) _byPath.Add(t.FilePath, t.Id);
            _moved = elsewhere == null ? [] : OtherComputerPaths.Match(tracks.Select(t => (t.Id, t.FilePath)), elsewhere.Where(f => Here(f) == null), ct);
        }

        /// <summary>По пути этого компьютера: свои буквы; другая форма — если она одна и файла с запрошенным именем на диске нет.</summary>
        public (long Id, bool Exact)? Here(string file) =>
            _byPath.TryGet(file, out var id, out var exact) && (exact || !Core.Library.FolderPath.IsAnotherFile(file)) ? (id, exact) : null;

        /// <summary>По остатку пути (другой компьютер), если совпало не меньше <paramref name="minTail"/> частей.</summary>
        public long? Moved(string file, int minTail = 0) => _moved.TryGetValue(file, out var found) && found.Tail >= minTail ? found.Id : null;

        public long? Find(string file) => Here(file)?.Id ?? Moved(file);
    }

    /// <summary>
    /// Убрать плейлисты зеркала, которых нет в программе (после «Убрать» в вопросе). Только свои; вложенные в них
    /// плейлисты пользователя поднимаются на уровень выше и остаются. Возвращает, сколько убрано.
    /// </summary>
    public static int RemoveStale(LibraryRepository repo, Ownership owned, IEnumerable<string> keys)
    {
        var removed = 0;
        foreach (var key in keys.OrderByDescending(k => k.Count(c => c == Separator)))
        {
            if (!owned.Playlists.Remove(key, out var mine)) continue;
            repo.DeletePlaylist(mine.Id);
            removed++;
        }
        return removed;
    }

    /// <summary>
    /// «Убрать раздел» (как на Mac): плейлисты, созданные синхронизацией, удаляются (треки остаются в медиатеке,
    /// в программе ничего не меняется). Свои плейлисты пользователя внутри сохраняются. Корень, в который
    /// пользователь сам добавил треки, остаётся под названием «… (прежняя синхронизация)» — его имя и возвращается.
    /// Следующая синхронизация создаст раздел заново.
    /// </summary>
    public static string? RemoveSection(LibraryRepository repo, Source source, Ownership owned)
    {
        var root = owned.Root;
        var all = repo.Playlists();
        owned.Root = null;
        var mine = owned.Playlists.Values.Select(v => v.Id).ToHashSet();
        owned.Playlists.Clear();
        if (root is not { } rootId || all.All(p => p.Id != rootId)) return null;
        var keepsRoot = repo.PlaylistOwnTrackIds(rootId).Count > 0;
        var order = new List<long>();   // свои синхронизации — вложенные раньше родителя
        var rescued = new List<long>(); // плейлисты пользователя внутри раздела
        void Collect(long id)
        {
            foreach (var child in all.Where(p => p.ParentId == id))
                if (mine.Contains(child.Id)) Collect(child.Id); else rescued.Add(child.Id);
            order.Add(id);
        }
        Collect(rootId);
        // Сначала переносы и переименование, удаление — последним: при сбое записи пользователя не теряются.
        foreach (var id in rescued) repo.SetPlaylistParent(id, keepsRoot ? rootId : null);
        string? kept = null;
        if (keepsRoot)
        {
            kept = Localizer.F("{0} (прежняя синхронизация)", source.RootName());
            repo.RenamePlaylist(rootId, kept);
            order.Remove(rootId);
        }
        foreach (var id in order) repo.DeletePlaylist(id);
        return kept;
    }

    /// <summary>
    /// Зеркало прежней версии (без записи «что создала синхронизация»): остаётся пользователю под новым названием,
    /// синхронизация начинает своё (как на Mac 1.1.9). Возвращает новое имя или null.
    /// </summary>
    public static string? ReleaseLegacyRoot(LibraryRepository repo, Source source, long legacyRoot)
    {
        var playlist = repo.Playlists().FirstOrDefault(p => p.Id == legacyRoot && !p.IsSmart);
        if (playlist == null) return null;
        var name = Localizer.F("{0} (прежняя синхронизация)", source.RootName());
        repo.RenamePlaylist(legacyRoot, name);
        return name;
    }
}

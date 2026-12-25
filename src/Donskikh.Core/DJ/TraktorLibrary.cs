using System.Globalization;
using System.Xml;
using Donskikh.Core.Library;

namespace Donskikh.Core.DJ;

/// <summary>
/// Traktor (Mac 1.1.17, <c>TraktorLibrary.swift</c>; только чтение): плейлисты с папками и рейтинг.
///
/// Всё лежит в одном XML — <c>collection.nml</c> в папке версии («Документы\Native Instruments\Traktor 3.11.1»):
/// <c>COLLECTION/ENTRY</c> — треки (<c>LOCATION</c> — диск, папка, файл; <c>INFO RANKING</c> — рейтинг 0…255),
/// <c>PLAYLISTS/NODE</c> — дерево папок и плейлистов, в плейлисте — <c>PRIMARYKEY KEY="C:/:Music/:a.mp3"</c>.
/// Умные плейлисты (<c>SMARTLIST</c>) только считаются. Traktor записывает файл при выходе, поэтому свежие правки
/// видны после его закрытия.
/// </summary>
public static class TraktorLibrary
{
    public const string FileName = "collection.nml";

    public static DJLibrarySync.Library Read(string source, CancellationToken ct = default)
    {
        if (Collection(source) is not { } file) throw NotTraktor();
        DJLibrarySync.Library library;
        try
        {
            // Без запрета записи: Traktor может сохранять файл во время чтения — мешать ему нельзя.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            library = Parse(stream, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { throw NotTraktor(); }
        catch (IOException) { throw Damaged(); }   // файл занят: Traktor пишет его прямо сейчас
        // Другой .nml (выгрузка одного плейлиста, история сета) — не вся библиотека: по нему нельзя судить, каких
        // плейлистов в Traktor больше нет, — зеркало только дополняется.
        return Path.GetFileName(file).Equals(FileName, StringComparison.OrdinalIgnoreCase) ? library : library with { IsIncomplete = true };
    }

    /// <summary>
    /// Выбранное пользователем → <c>collection.nml</c>: сам файл .nml, папка версии, «Native Instruments» со всеми версиями
    /// или «Документы». Из нескольких версий — та, которой пользовались последней (при равных датах — старшая): каждое
    /// обновление Traktor заводит новую папку, и выбор «Native Instruments» переживает обновления.
    /// </summary>
    public static string? Collection(string source)
    {
        if (File.Exists(source)) return Path.GetExtension(source).Equals(".nml", StringComparison.OrdinalIgnoreCase) ? source : null;
        if (!Directory.Exists(source)) return null;
        var own = Path.Combine(source, FileName);
        if (File.Exists(own)) return own;
        var nested = Path.Combine(source, "Native Instruments");
        try
        {
            return Directory.EnumerateDirectories(Directory.Exists(nested) ? nested : source)
                .Where(d => Path.GetFileName(d).StartsWith("traktor", StringComparison.OrdinalIgnoreCase))
                .Select(d => Path.Combine(d, FileName)).Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc).ThenByDescending(f => f, NaturalComparer.Instance)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Папка «Native Instruments» в «Документах», если в ней есть библиотека Traktor.</summary>
    public static string? FindIn(string? documents)
    {
        // «Документы» на сервере: сами по сети не ходим — только если пользователь выберет папку.
        if (string.IsNullOrEmpty(documents) || NetworkPath.IsNetwork(documents)) return null;
        var folder = Path.Combine(documents, "Native Instruments");
        return Collection(folder) == null ? null : folder;
    }

    /// <summary>
    /// Запись Traktor → путь. Диск Windows («C:») — обычный путь, буквы имени — как в файле. Имя диска («Macintosh HD») —
    /// библиотека с Mac: файл ищется по остатку пути (<see cref="OtherComputerPaths"/>).
    /// </summary>
    public static (string Path, bool Elsewhere)? PathOf(string volume, IEnumerable<string> components)
    {
        var parts = components.Where(c => c.Length > 0).ToList();
        if (parts.Count == 0) return null;
        if (volume.Length == 2 && char.IsAsciiLetter(volume[0]) && volume[1] == ':') return (volume + "\\" + string.Join('\\', parts), false);
        var server = volume.Replace('/', '\\');
        if (server.StartsWith(@"\\", StringComparison.Ordinal)) return (server.TrimEnd('\\') + "\\" + string.Join('\\', parts), false);
        // На Mac «/» внутри имени — знак, который файловая система хранит как «:».
        var tail = string.Join('/', parts.Select(p => p.Replace("//", ":").Replace('/', ':')));
        return ((volume.Length == 0 ? "/" : $"/Volumes/{volume}/") + tail, true);
    }

    /// <summary>«C:/:Music/:a.mp3» → путь.</summary>
    public static (string Path, bool Elsewhere)? PathOfKey(string key)
    {
        var parts = key.Split("/:");
        return PathOf(parts[0], parts.Skip(1));
    }

    private static DJLibrarySync.SyncException NotTraktor() =>
        new(Localizer.T("Здесь нет библиотеки Traktor. Выберите папку «Native Instruments» (обычно «Документы → Native Instruments») или файл collection.nml."));

    private static DJLibrarySync.SyncException Damaged() =>
        new(Localizer.T("Библиотека Traktor прочитана не до конца. Закройте Traktor и синхронизируйте снова."), damaged: true);

    /// <summary>
    /// Узел дерева: папка или плейлист. <c>Name</c> — как показать, <c>Id</c> — постоянный номер, <c>FormerId</c> — каким он
    /// был в 0.19.5. <c>Names</c> — сколько раз имя уже встретилось среди вложенных, <c>Shown</c> — занятые показанные имена.
    /// </summary>
    private sealed class Node(string kind, string name, string id, string formerId)
    {
        public string Kind => kind;
        public string Name => name;
        public string Id = id, FormerId = formerId;
        public readonly Dictionary<string, int> Names = [];
        public readonly HashSet<string> Shown = [];
    }

    /// <summary>Разбор потоком: файл большой коллекции — сотни мегабайт, целиком в память не берётся.</summary>
    public static DJLibrarySync.Library Parse(Stream stream, CancellationToken ct = default) => Parse(stream, XmlLimits.Default, ct);

    internal static DJLibrarySync.Library Parse(Stream stream, XmlLimits limits, CancellationToken ct = default)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreWhitespace = true,
            CheckCharacters = false,   // управляющий знак в чьём-то теге не мешает прочитать остальное
        };
        try
        {
            using var xml = XmlReader.Create(stream, settings);
            xml.MoveToContent();
            if (xml.Name != "NML") throw NotTraktor();
            return Parse(xml, limits, ct);
        }
        catch (XmlLimitException) { throw DJLibrarySync.TooBig(DJLibrarySync.Source.Traktor); }
        // Оборванный или пустой файл (Traktor пишет его прямо сейчас) ничего не меняет в зеркале.
        catch (XmlException) { throw Damaged(); }
    }

    private static DJLibrarySync.Library Parse(XmlReader xml, XmlLimits limits, CancellationToken ct)
    {
        var playlists = new List<DJLibrarySync.SyncPlaylist>();
        var ratings = new DJLibrarySync.RatingMap();
        var elsewhere = new HashSet<string>();
        var uuids = new HashSet<string>();
        var nodes = new List<Node>();
        var (skippedSmart, sawCollection, sawTree, inCollection, inPlaylists) = (0, false, false, false, false);
        (string Path, bool Elsewhere)? track = null;
        List<string>? files = null;
        var pool = new HashSet<string>(); // трек из десяти плейлистов держит одну строку пути, а не десять
        var (elements, lists, entries) = (0L, 0, 0);

        // Запоминается только нужное зеркалу: файл плейлиста или трек с оценкой, а не вся коллекция.
        string Remember((string Path, bool Elsewhere) found)
        {
            if (++entries > limits.Entries) throw new XmlLimitException();
            if (!pool.TryGetValue(found.Path, out var path)) pool.Add(path = found.Path);
            if (found.Elsewhere) elsewhere.Add(path);
            return path;
        }

        do
        {
            if (xml.NodeType == XmlNodeType.Element)
            {
                limits.Check(xml.Depth, ref elements, ct);
                var name = xml.Name;
                var closed = xml.IsEmptyElement;
                Start(name);
                if (closed) End(name);
            }
            else if (xml.NodeType == XmlNodeType.EndElement) End(xml.Name);
        }
        while (xml.Read());

        // Без коллекции или дерева плейлистов — не вся библиотека.
        return new DJLibrarySync.Library(playlists, ratings.Values, skippedSmart, !sawCollection || !sawTree, Elsewhere: elsewhere);

        void Start(string name)
        {
            switch (name)
            {
                case "COLLECTION": inCollection = sawCollection = true; break;
                case "PLAYLISTS": inPlaylists = true; break;
                case "ENTRY" when inCollection: track = null; break;
                case "LOCATION" when inCollection && xml.GetAttribute("FILE") is { Length: > 0 } file:
                    track = PathOf(xml.GetAttribute("VOLUME") ?? "", ((xml.GetAttribute("DIR") ?? "") + file).Split("/:"));
                    break;
                case "INFO" when inCollection && track is { } rated
                                 && int.TryParse(xml.GetAttribute("RANKING"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value):
                    // Та же шкала, что у rekordbox: 51 на звезду. «Без оценки» в Traktor оценку в плеере не стирает.
                    if (DJLibrarySync.Stars(value) is > 0 and var stars) ratings.Add(Remember(rated), stars);
                    break;
                case "NODE" when inPlaylists:
                    StartNode(xml.GetAttribute("TYPE") ?? "", (xml.GetAttribute("NAME") ?? "").Normalize());
                    break;
                case "PLAYLIST" when inPlaylists && nodes is [.., { Kind: "PLAYLIST" } list]:
                    files = [];
                    // Номер плейлиста не меняется при переименовании в Traktor: зеркало переименуется, а не заведётся заново.
                    if (xml.GetAttribute("UUID") is { Length: > 0 } uuid && uuids.Add(uuid)) list.Id = list.FormerId = "uuid:" + uuid;
                    break;
                case "PRIMARYKEY" when files != null && (xml.GetAttribute("TYPE") ?? "TRACK") is "TRACK" or "STEM":
                    if (xml.GetAttribute("KEY") is { } key && PathOfKey(key) is { } item) files?.Add(Remember(item));
                    break;
            }
        }

        // Одноимённые соседи различаются: показываются «Сет», «Сет (2)», а номер — «второй по счёту» отдельно от имени:
        // настоящий плейлист «Сет (2)» рядом не должен получить тот же (в 0.19.5 получал, и зеркало у них было одно).
        void StartNode(string kind, string name)
        {
            if (++lists > limits.Playlists) throw new XmlLimitException();
            name = name.Replace("\u001E", "").Replace("\u001F", ""); // ими разделены уровни в ключе зеркала
            var (shown, id, former) = (name, $"name:{kind}:{name}", $"name:{kind}:{name}");
            if (nodes.Count > 0)
            {
                var parent = nodes[^1];
                var number = parent.Names[kind + name] = parent.Names.GetValueOrDefault(kind + name) + 1;
                if (number > 1) (shown, id, former) = ($"{name} ({number})", $"name#{number}:{kind}:{name}", $"name:{kind}:{name} ({number})");
                for (var n = Math.Max(number, 2); !parent.Shown.Add(kind + shown); n++) shown = $"{name} ({n})";
            }
            else if (kind == "FOLDER" && name == "$ROOT") sawTree = true;
            nodes.Add(new Node(kind, shown, id, former));
            if (kind == "SMARTLIST") skippedSmart++;
        }

        void End(string name)
        {
            switch (name)
            {
                case "COLLECTION": inCollection = false; break;
                case "PLAYLISTS": inPlaylists = false; break;
                case "NODE" when inPlaylists && nodes.Count > 0:
                    // Первый узел — корень «$ROOT», в путь не входит.
                    var levels = nodes[0].Name == "$ROOT" ? nodes.Skip(1).ToList() : nodes;
                    if (nodes[^1].Kind == "PLAYLIST" && levels.Count > 0 && files != null
                        // Служебные списки Traktor в корне пустыми не переносятся.
                        && !(files.Count == 0 && levels is [{ Name: "_LOOPS" or "_RECORDINGS" }]))
                        playlists.Add(new DJLibrarySync.SyncPlaylist(levels.Select(n => n.Name).ToList(), files,
                            levels.Select(n => n.Id).ToList(), levels.Select(n => n.FormerId).ToList()));
                    files = null;
                    nodes.RemoveAt(nodes.Count - 1);
                    break;
            }
        }
    }
}

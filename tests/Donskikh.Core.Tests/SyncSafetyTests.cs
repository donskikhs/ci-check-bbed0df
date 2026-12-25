using System.Text;
using System.Text.Json;
using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.ExternalPlaylists;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>Аудит W10, №12, 14, 19, 20: неоднозначное не подставляется, одноимённое не сливается.</summary>
public sealed class SyncSafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-syncsafety-").FullName;
    private readonly LibraryDatabase _db;
    private readonly LibraryRepository _repo;

    public SyncSafetyTests()
    {
        _db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        _repo = new LibraryRepository(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_dir, true);
    }

    private long AddTrack(string path)
    {
        _repo.UpsertTrack(new Track { FilePath = path, Title = "t", Format = "MP3" });
        return _repo.AllTracks().Single(t => t.FilePath == path).Id;
    }

    private int Rating(long id) => _repo.AllTracks().Single(t => t.Id == id).Rating;

    private static DJLibrarySync.Library Files(string[] files, Dictionary<string, int>? ratings = null, params string[] elsewhere) =>
        new([new(["P"], files)], ratings ?? [], 0, Elsewhere: elsewhere.ToHashSet());

    // ── Один трек медиатеки на несколько чужих файлов ────────────────────────

    private static Dictionary<string, OtherComputerPaths.Found> Match(params string[] files) =>
        OtherComputerPaths.Match([(42L, "/local/box/set/song.mp3")], files);

    [Fact]
    public void EquallyStrongDifferentFilesAreNotSubstituted()
    {
        Assert.Empty(Match("/old-a/box/set/song.mp3", "/old-b/box/set/song.mp3"));
        Assert.Empty(Match("/Volumes/USB/a/box/set/song.mp3", "/Volumes/USB/b/box/set/song.mp3"));
        // Совпавшее длиннее — точнее, сколько бы слабых ни было.
        Assert.Equal(["/Volumes/USB/box/set/song.mp3"], Match("/Volumes/USB/box/set/song.mp3", "/Volumes/USB/x/set/song.mp3").Keys);
    }

    [Fact]
    public void SamePathOnOtherVolumeIsTheSameFile() =>
        Assert.Equal(3, Match("/Volumes/USB/me/box/set/song.mp3", "/Volumes/USB 1/me/box/set/song.mp3", "/me/box/set/song.mp3").Count);

    [Fact]
    public void ExactPathRatingBeatsOtherComputer()
    {
        // Две папки и имя совпали — запасная запись сама по себе годится для рейтинга, уступает она только точному пути.
        const string exact = "/music/Artist/Album/Song.mp3", other = "/Volumes/Macintosh HD/Users/me/Artist/Album/Song.mp3";
        var id = AddTrack(exact);
        DJLibrarySync.Apply(_repo, Files([], new() { [other] = 2 }, other), DJLibrarySync.Source.Traktor, new());
        Assert.Equal(2, Rating(id));
        DJLibrarySync.Apply(_repo, Files([exact], new() { [exact] = 5, [other] = 2 }, other), DJLibrarySync.Source.Traktor, new());
        Assert.Equal(5, Rating(id));
        DJLibrarySync.Apply(_repo, Files([exact], new() { [other] = 2, [exact] = 4 }, other), DJLibrarySync.Source.Traktor, new());
        Assert.Equal(4, Rating(id));
    }

    [Fact]
    public void ContradictingRatingsChangeNothing()
    {
        var id = AddTrack("/music/Artist/Album/Song.mp3");
        _repo.SetRating([id], 1);
        const string a = "/Volumes/A/Artist/Album/Song.mp3", b = "/Volumes/B/Artist/Album/Song.mp3";
        DJLibrarySync.Report Sync(int first, int second) =>
            DJLibrarySync.Apply(_repo, Files([a, b], new() { [a] = first, [b] = second }, a, b), DJLibrarySync.Source.Traktor, new()).Report;
        Assert.Equal((2, 0), (Sync(5, 2).Found, Sync(5, 2).Rated));
        Assert.Equal(1, Rating(id));
        Assert.Equal(1, Sync(3, 3).Rated);
        Assert.Equal(3, Rating(id));
    }

    /// <summary>Тот же класс у rekordbox: один файл занесён в коллекцию дважды с разными оценками.</summary>
    [Fact]
    public void RekordboxDuplicateEntriesWithDifferentRatings()
    {
        string Track(int n, string file, int rating) => $"<TRACK TrackID=\"{n}\" Location=\"file://localhost/{file}\" Rating=\"{rating}\"/>";
        var library = DJLibrarySync.Rekordbox("<DJ_PLAYLISTS><COLLECTION>" + Track(1, "a.mp3", 255) + Track(2, "a.mp3", 51) + Track(3, "a.mp3", 255)
            + Track(4, "b.mp3", 102) + Track(5, "b.mp3", 102) + "</COLLECTION></DJ_PLAYLISTS>");
        Assert.Equal(2, Assert.Single(library.Ratings).Value);
    }

    /// <summary>«Ё» одним знаком и двумя — два файла: каждый находится своими буквами, а чужое написание — ни одного.</summary>
    [Fact]
    public void UnicodeTwinsAreFoundByTheirOwnLetters()
    {
        string nfc = "/музыка/Ёё.mp3".Normalize(NormalizationForm.FormC), nfd = nfc.Normalize(NormalizationForm.FormD);
        var (one, two) = (AddTrack(nfc), AddTrack(nfd));
        var mixed = "/музыка/" + "Ё".Normalize(NormalizationForm.FormD) + "ё.mp3".Normalize(NormalizationForm.FormC);
        var owned = new DJLibrarySync.Ownership();
        var report = DJLibrarySync.Apply(_repo, Files([nfd, nfc, mixed]), DJLibrarySync.Source.VirtualDJ, owned).Report;
        Assert.Equal([two, one], _repo.PlaylistOwnTrackIds(owned.Playlists.Values.Single().Id));
        Assert.Equal(1, report.Unavailable);
    }

    // ── Одноимённые ──────────────────────────────────────────────────────────

    private static string List(string name, string? uuid, string file) =>
        $"<NODE TYPE=\"PLAYLIST\" NAME=\"{name}\"><PLAYLIST{(uuid == null ? "" : $" UUID=\"{uuid}\"")}><ENTRY><PRIMARYKEY TYPE=\"TRACK\" KEY=\"C:/:{file}\"/></ENTRY></PLAYLIST></NODE>";
    private static string Folder(string name, string inner) => $"<NODE TYPE=\"FOLDER\" NAME=\"{name}\"><SUBNODES>{inner}</SUBNODES></NODE>";
    private static DJLibrarySync.Library Traktor(string nodes) => TraktorLibrary.Parse(new MemoryStream(Encoding.UTF8.GetBytes(
        $"<NML><COLLECTION/><PLAYLISTS>{Folder("$ROOT", nodes)}</PLAYLISTS></NML>")));

    /// <summary>Зеркало целиком: «Папка/Сет=id,id», по порядку.</summary>
    private List<string> Mirror(DJLibrarySync.Ownership owned)
    {
        var all = _repo.Playlists();
        List<string> Walk(long parent, string prefix) => all.Where(p => p.ParentId == parent).SelectMany(p =>
            Walk(p.Id, prefix + p.Name + "/").Prepend(prefix + p.Name + "=" + string.Join(",", _repo.PlaylistOwnTrackIds(p.Id)))).ToList();
        return Walk(owned.Root!.Value, "");
    }

    [Fact]
    public void TraktorListsWithoutUuidKeepApartFromRealNumberedName()
    {
        var (a, b, c) = (AddTrack(@"C:\a.mp3"), AddTrack(@"C:\b.mp3"), AddTrack(@"C:\c.mp3"));
        var owned = new DJLibrarySync.Ownership();
        var nodes = List("Set", null, "a.mp3") + List("Set", null, "b.mp3") + List("Set (2)", null, "c.mp3");
        for (var i = 0; i < 2; i++) // повторная синхронизация ничего не меняет
        {
            var result = DJLibrarySync.Apply(_repo, Traktor(nodes), DJLibrarySync.Source.Traktor, owned);
            Assert.Equal(i == 0 ? 3 : 0, result.Report.Created);
            Assert.Empty(result.Stale);
            Assert.Equal([$"Set={a}", $"Set (2)={b}", $"Set (2) (2)={c}"], Mirror(owned));
        }
        // Порядок соседей другой — показанные имена всё равно разные.
        Assert.Equal(["Set", "Set (2)", "Set (3)"], Traktor(List("Set", null, "a.mp3") + List("Set (2)", null, "c.mp3") + List("Set", null, "b.mp3")).Playlists.Select(p => p.Path[0]));
        // Переименовали одного — остальные остались собой.
        DJLibrarySync.Apply(_repo, Traktor(nodes.Replace("\"Set (2)\"", "\"Финал\"")), DJLibrarySync.Source.Traktor, owned);
        Assert.Equal([$"Set={a}", $"Set (2)={b}", $"Set (2) (2)={c}", $"Финал={c}"], Mirror(owned));
    }

    /// <summary>У папок Traktor номера нет никогда: сливались папки и списки внутри.</summary>
    [Fact]
    public void TraktorFoldersKeepApart()
    {
        var (a, b, c) = (AddTrack(@"C:\a.mp3"), AddTrack(@"C:\b.mp3"), AddTrack(@"C:\c.mp3"));
        var owned = new DJLibrarySync.Ownership();
        DJLibrarySync.Apply(_repo, Traktor(Folder("Bar", List("Set", null, "a.mp3")) + Folder("Bar", List("Set", null, "b.mp3"))
            + Folder("Bar (2)", List("Set", null, "c.mp3"))), DJLibrarySync.Source.Traktor, owned);
        Assert.Equal(["Bar=", $"Bar/Set={a}", "Bar (2)=", $"Bar (2)/Set={b}", "Bar (2) (2)=", $"Bar (2) (2)/Set={c}"], Mirror(owned));
    }

    /// <summary>
    /// Зеркало, созданное 0.19.5 (ключи по показанному имени), подхватывается: те же плейлисты, свои треки пользователя на
    /// месте, убрать ничего не предлагается. Ключи записаны буквально — в том виде, как лежат у тестеров.
    /// </summary>
    [Fact]
    public void MirrorOf0195IsKept()
    {
        var (a, b, mine) = (AddTrack(@"C:\a.mp3"), AddTrack(@"C:\b.mp3"), AddTrack(@"C:\mine.mp3"));
        var root = _repo.CreatePlaylist("Traktor");
        var (set, set2) = (_repo.CreatePlaylist("Set", root), _repo.CreatePlaylist("Set (2)", root));
        var (bar, bar2) = (_repo.CreatePlaylist("Bar", root), _repo.CreatePlaylist("Bar (2)", root));
        var inner = _repo.CreatePlaylist("Inner", bar2);
        _repo.AppendToPlaylist(set2, [b, mine]);
        const string level = "\u001F\u001E";
        var owned = DJLibrarySync.Ownership.FromJson(JsonSerializer.Serialize(new
        {
            Root = root,
            Playlists = new Dictionary<string, object>
            {
                [level + "name:PLAYLIST:Set"] = new { Id = set, Synced = new[] { a } },
                [level + "name:PLAYLIST:Set (2)"] = new { Id = set2, Synced = new[] { b } },
                [level + "name:FOLDER:Bar"] = new { Id = bar, Synced = Array.Empty<long>() },
                [level + "name:FOLDER:Bar (2)"] = new { Id = bar2, Synced = Array.Empty<long>() },
                [level + "name:FOLDER:Bar (2)" + level + "uuid:9"] = new { Id = inner, Synced = Array.Empty<long>() },
            },
        }));
        var nodes = List("Set", null, "a.mp3") + List("Set", null, "b.mp3") + Folder("Bar", "") + Folder("Bar", List("Inner", "9", "a.mp3"));
        var result = DJLibrarySync.Apply(_repo, Traktor(nodes), DJLibrarySync.Source.Traktor, owned);
        Assert.Equal(0, result.Report.Created);
        Assert.Equal(["Bar"], result.Stale.Select(s => s.Name)); // пустая папка: списков в ней нет — как и раньше
        Assert.Equal([$"Set={a}", $"Set (2)={b},{mine}", "Bar=", "Bar (2)=", $"Bar (2)/Inner={a}"], Mirror(owned));

        // Рядом появился настоящий «Set (2)»: перешедшее на новый ключ зеркало второго «Set» он не занимает.
        owned = DJLibrarySync.Ownership.FromJson(owned.ToJson());
        result = DJLibrarySync.Apply(_repo, Traktor(nodes + List("Set (2)", null, "mine.mp3")), DJLibrarySync.Source.Traktor, owned);
        Assert.Equal(1, result.Report.Created);
        Assert.Contains($"Set (2)={b},{mine}", Mirror(owned));
        Assert.Contains($"Set (2) (2)={mine}", Mirror(owned));
    }

    /// <summary>0.19.5 слила вторую «Bar» с настоящей «Bar (2)» в одну папку: список второй переезжает в свою.</summary>
    [Fact]
    public void FoldersMergedBy0195AreSplit()
    {
        var (a, b) = (AddTrack(@"C:\a.mp3"), AddTrack(@"C:\b.mp3"));
        var root = _repo.CreatePlaylist("Traktor");
        var bar2 = _repo.CreatePlaylist("Bar (2)", root);
        var (one, two) = (_repo.CreatePlaylist("One", bar2), _repo.CreatePlaylist("Two", bar2));
        const string level = "\u001F\u001E";
        var owned = new DJLibrarySync.Ownership { Root = root };
        owned.Playlists[level + "name:FOLDER:Bar (2)"] = new() { Id = bar2 };
        owned.Playlists[level + "name:FOLDER:Bar (2)" + level + "uuid:1"] = new() { Id = one };
        owned.Playlists[level + "name:FOLDER:Bar (2)" + level + "uuid:2"] = new() { Id = two };
        var result = DJLibrarySync.Apply(_repo, Traktor(Folder("Bar", List("Zero", "0", "a.mp3")) + Folder("Bar", List("One", "1", "a.mp3"))
            + Folder("Bar (2)", List("Two", "2", "b.mp3"))), DJLibrarySync.Source.Traktor, owned);
        Assert.Empty(result.Stale);
        var lists = _repo.Playlists().ToDictionary(p => p.Id);
        Assert.Equal(bar2, lists[two].ParentId);
        Assert.NotEqual(bar2, lists[one].ParentId);
        Assert.Equal("Bar (2)", lists[lists[one].ParentId!.Value].Name);
        Assert.Equal([a], _repo.PlaylistOwnTrackIds(one));
        Assert.Equal([b], _repo.PlaylistOwnTrackIds(two));
    }

    /// <summary>rekordbox, VirtualDJ: придуманное «Сет (2)» не занимает имя настоящего.</summary>
    [Fact]
    public void InventedNameNeverTakesRealOne()
    {
        static string Node(string name) => $"<NODE Name=\"{name}\" Type=\"1\" KeyType=\"0\"/>";
        var library = DJLibrarySync.Rekordbox($"""<DJ_PLAYLISTS><COLLECTION/><PLAYLISTS><NODE Type="0" Name="ROOT">{Node("Сет")}{Node("Сет")}{Node("Сет (2)")}{Node("Сет")}</NODE></PLAYLISTS></DJ_PLAYLISTS>""");
        Assert.Equal(["Сет", "Сет (3)", "Сет (2)", "Сет (4)"], library.Playlists.Select(p => p.Path.Single()));
    }

    [Fact]
    public void SeratoCratesWithOnePathAreNotMerged()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_dir, "_Serato_", "Subcrates")).FullName;
        foreach (var name in new[] { "A%%B.crate", "A%%%%B.crate" }) File.WriteAllBytes(Path.Combine(sub, name), [.. "vrsn"u8, 0, 0, 0, 0]);
        var library = DJLibrarySync.Serato(Path.Combine(_dir, "_Serato_"));
        Assert.Equal([["A", "B"], ["A", "B (2)"]], library.Playlists.Select(p => p.Path.ToArray()));
    }

    [Fact]
    public void ITunesListsWithoutPersistentIdAreNotMerged()
    {
        static string List(string id) => $"<dict><key>Name</key><string>Сет</string>{id}<key>Playlist Items</key><array/></dict>";
        const string same = "<key>Playlist Persistent ID</key><string>A</string>";
        var library = DJLibrarySync.ITunesXml($"<plist><dict><key>Tracks</key><dict/><key>Playlists</key><array>{List("")}{List("")}{List(same)}{List(same)}</array></dict></plist>");
        Assert.Equal(4, library.Playlists.Select(p => string.Join("/", p.Identity!)).Distinct().Count());
        Assert.Equal("A", library.Playlists[2].Identity!.Single()); // ключ уже созданного зеркала не меняется
    }

    // ── Яндекс: код записи ───────────────────────────────────────────────────

    private static ExternalPlaylist Yandex(string result) =>
        YandexMusic.Parse(YandexMusic.ParseLink("https://music.yandex.ru/users/a/playlists/5")!, Encoding.UTF8.GetBytes($"{{\"result\":{result}}}"));

    [Fact]
    public void YandexPlaylistKeepsIsrc()
    {
        const string track = "\"title\":\"Song\",\"artists\":[{\"name\":\"A\"}],\"durationMs\":200000";
        var playlist = Yandex("""
            {"title":"x","trackCount":5,"tracks":[
              {"track":{TRACK,"isrc":"us-abc-23-45678"}}, {TRACK,"isrc":"USABC2345679"},
              {"isrc":"USABC2345670","track":{TRACK,"isrc":"мусор"}}, {"track":{TRACK}}, {"track":{TRACK,"isrc":5}}]}
            """.Replace("TRACK", track));
        Assert.Equal(["USABC2345678", "USABC2345679", "USABC2345670", null, null], playlist.Tracks.Select(t => t.Isrc));
        Assert.False(playlist.IsIncomplete);

        // Равный код подтверждает другое написание исполнителя. Разный запрещает только у одного трека по ссылке: в плейлисте он
        // обычное дело (сингл и альбом), и совпадение по названию, исполнителю и длительности остаётся (ревью W13).
        Track Lib(string artist, string code) => new() { Id = 7, FilePath = "/7.mp3", Title = "Song", Artist = artist, Duration = 200, Format = "MP3", Isrc = code };
        foreach (var strict in new[] { true, false })
        {
            Assert.Equal(ExternalMatch.Kind.Found, new ExternalTrackMatcher([Lib("А", "USABC2345678")]).Match(playlist.Tracks[0], strict).Result);
            Assert.Equal(strict ? ExternalMatch.Kind.Similar : ExternalMatch.Kind.Found, new ExternalTrackMatcher([Lib("A", "USABC2345670")]).Match(playlist.Tracks[0], strict).Result);
        }
    }

    [Theory]
    [InlineData("", 3)]
    [InlineData("\"trackCount\":1,", 3)]
    [InlineData("\"trackCount\":40,", 40)]
    public void YandexCountsRowsItCouldNotRead(string count, int declared)
    {
        var playlist = Yandex("{" + count + "\"tracks\":" + """[{"track":{"title":"Song"}},{"id":5},{"track":{"title":" "}}]}""");
        Assert.Equal((1, declared, true), (playlist.Tracks.Count, playlist.DeclaredCount!.Value, playlist.IsIncomplete));
    }

    // ── Близость длительности ────────────────────────────────────────────────

    private const string Code = "USABC2345678";
    private static Track Copy(long id, double duration) =>
        new() { Id = id, FilePath = $"/m/{id}.mp3", Title = "Song", Artist = "A", Duration = duration, Format = "MP3", Isrc = Code };
    private static ExternalMatch Find(double duration, params Track[] library) =>
        new ExternalTrackMatcher(library).Match(new ExternalTrack(["A"], "Song", null, duration, Code), strict: true);

    [Fact]
    public void MeasuredCopyBeatsUnknownDuration()
    {
        Assert.Equal((ExternalMatch.Kind.Found, 2L), (Find(200, Copy(1, 0), Copy(2, 201)).Result, Find(200, Copy(1, 0), Copy(2, 201)).Ids[0]));
        Assert.Equal([2L, 3, 1], Find(200, Copy(1, 0), Copy(2, 201), Copy(3, 201.2)).Ids);
        Assert.Equal(ExternalMatch.Kind.Found, Find(200, Copy(1, 0)).Result);   // единственная
        Assert.Equal([1L, 2], Find(200, Copy(1, 0), Copy(2, 0)).Ids);           // две без длительности — выбирает человек
        Assert.Equal(ExternalMatch.Kind.Similar, Find(200, Copy(1, 0), Copy(2, 0)).Result);
        // Длительность искомого неизвестна: копии равны, а не «ближе к нулю».
        Assert.Equal(ExternalMatch.Kind.Similar, Find(0, Copy(1, 200), Copy(2, 300)).Result);
    }
}

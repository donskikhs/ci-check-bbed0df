using System.Text;
using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>Синхронизация с Traktor (Mac 1.1.17, <c>TraktorSync139Tests</c>) и то, что есть только на Windows.</summary>
public sealed class TraktorSyncTests : IDisposable
{
    private const string Mac = "Macintosh HD";
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-traktor-").FullName;
    private readonly LibraryDatabase _db;
    private readonly LibraryRepository _repo;

    public TraktorSyncTests()
    {
        _db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        _repo = new LibraryRepository(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    // ── Библиотека Traktor в том виде, как её пишут Traktor 2–4 ───────────────

    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;");

    /// <summary>«Music/a.mp3» на диске «C:» → «C:/:Music/:a.mp3».</summary>
    private static string Key(string volume, string path) => volume + string.Concat(path.Split('/').Select(p => "/:" + p.Replace(":", "//")));

    private static string Entry(string volume, string path, int? ranking = null)
    {
        var parts = path.Split('/').Select(p => p.Replace(":", "//")).ToArray();
        var dir = string.Concat(parts[..^1].Select(p => "/:" + p)) + "/:";
        return $"<ENTRY TITLE=\"t\"><LOCATION DIR=\"{Escape(dir)}\" FILE=\"{Escape(parts[^1])}\" VOLUME=\"{Escape(volume)}\" VOLUMEID=\"x\"></LOCATION>" +
               $"<INFO BITRATE=\"320000\"{(ranking is { } r ? $" RANKING=\"{r}\"" : "")}></INFO><TEMPO BPM=\"128\"></TEMPO></ENTRY>\n";
    }

    private static string List(string volume, string name, string? uuid, params string[] files) =>
        $"<NODE TYPE=\"PLAYLIST\" NAME=\"{Escape(name)}\"><PLAYLIST ENTRIES=\"{files.Length}\" TYPE=\"LIST\"{(uuid == null ? "" : $" UUID=\"{uuid}\"")}>" +
        string.Concat(files.Select(f => $"<ENTRY><PRIMARYKEY TYPE=\"TRACK\" KEY=\"{Escape(Key(volume, f))}\"></PRIMARYKEY></ENTRY>")) + "</PLAYLIST></NODE>\n";

    private static string Folder(string name, string inner) =>
        $"<NODE TYPE=\"FOLDER\" NAME=\"{Escape(name)}\"><SUBNODES COUNT=\"1\">{inner}</SUBNODES></NODE>\n";

    private const string Smart = "<NODE TYPE=\"SMARTLIST\" NAME=\"Bass\"><SMARTLIST UUID=\"s\"><SEARCH_EXPRESSION VERSION=\"1\" QUERY=\"$COMMENT % &quot;Bass&quot;\"></SEARCH_EXPRESSION></SMARTLIST></NODE>\n";

    private static string Nml(string nodes, string entries = "") => $"""
        <?xml version="1.0" encoding="UTF-8" standalone="no" ?>
        <NML VERSION="20"><HEAD COMPANY="www.native-instruments.com" PROGRAM="Traktor Pro 4"></HEAD>
        <COLLECTION ENTRIES="1">{entries}</COLLECTION>
        <SETS ENTRIES="0"></SETS>
        <PLAYLISTS>{Folder("$ROOT", nodes)}</PLAYLISTS>
        <INDEXING><SORTING_INFO PATH="$COLLECTION"></SORTING_INFO></INDEXING>
        </NML>
        """;

    private static DJLibrarySync.Library Parse(string nml) => TraktorLibrary.Parse(new MemoryStream(Encoding.UTF8.GetBytes(nml)));

    private long AddTrack(string path)
    {
        _repo.UpsertTrack(new Track { FilePath = path, Title = "t", Format = "MP3" });
        return _repo.AllTracks().Single(t => t.FilePath == path).Id;
    }

    private int Rating(long id) => _repo.AllTracks().Single(t => t.Id == id).Rating;

    private long Mirror(DJLibrarySync.Ownership owned, string name) =>
        _repo.Playlists().Single(p => p.Name == name && p.Id != owned.Root).Id;

    private static void AssertDamaged(Action read)
    {
        var ex = Assert.Throws<DJLibrarySync.SyncException>(read);
        Assert.True(ex.Damaged, ex.Message);
        Assert.Contains("Закройте Traktor", ex.Message);
    }

    private static void AssertNotTraktor(Action read) => Assert.False(Assert.Throws<DJLibrarySync.SyncException>(read).Damaged);

    // ── Разбор ───────────────────────────────────────────────────────────────

    [Fact]
    public void FoldersOrderRepeatsRatingsAndSmartLists()
    {
        const string a = "Music/Музыка/Ёлка & \"снег\".mp3", b = "Music/b.mp3";
        var library = Parse(Nml(
            Folder("Сеты", Folder("2026", List("C:", "Пятница > Пик", "1", b, a, b))) + Smart + List("C:", "Разминка", "2", a)
            + List("C:", "_LOOPS", "3") + List("C:", "_RECORDINGS", "4", b) + Folder("Папка", List("C:", "_LOOPS", "5")),
            Entry("C:", a, 204) + Entry("C:", b, 1)));
        Assert.Equal([["Сеты", "2026", "Пятница > Пик"], ["Разминка"], ["_RECORDINGS"], ["Папка", "_LOOPS"]], library.Playlists.Select(p => p.Path.ToArray()));
        Assert.Equal([@"C:\Music\b.mp3", "C:\\Music\\Музыка\\Ёлка & \"снег\".mp3", @"C:\Music\b.mp3"], library.Playlists[0].Files);
        var rating = Assert.Single(library.Ratings); // рейтинг 1 из 255 — не звезда
        Assert.Equal(("C:\\Music\\Музыка\\Ёлка & \"снег\".mp3", 4), (rating.Key, rating.Value));
        Assert.Equal(1, library.SkippedSmart);
        Assert.False(library.IsIncomplete);
        Assert.Empty(library.Elsewhere!);
    }

    [Theory]
    [InlineData("C:/:Music/:DJ/:a.mp3", @"C:\Music\DJ\a.mp3", false)]
    [InlineData("e:/:a.mp3", @"e:\a.mp3", false)]
    [InlineData(@"\\nas\music/:DJ/:a.mp3", @"\\nas\music\DJ\a.mp3", false)]
    [InlineData("Macintosh HD/:Users/:me/:a.mp3", "/Volumes/Macintosh HD/Users/me/a.mp3", true)]
    [InlineData("USB/:Music/:AC//DC.mp3", "/Volumes/USB/Music/AC:DC.mp3", true)]
    public void PathsOfKeys(string key, string path, bool elsewhere) => Assert.Equal((path, elsewhere), TraktorLibrary.PathOfKey(key));

    [Fact]
    public void KeyWithoutFileIsIgnored()
    {
        Assert.Null(TraktorLibrary.PathOfKey("C:"));
        Assert.Null(TraktorLibrary.PathOfKey(""));
        Assert.Null(TraktorLibrary.PathOfKey("C:/:"));
    }

    [Fact]
    public void SameNamesStayApartAndUuidSurvivesRename()
    {
        var library = Parse(Nml(List("C:", "Сет", "1", "a.mp3") + List("C:", "Сет", "2", "b.mp3") + List("C:", "Без номера", null, "a.mp3")
            + List("C:", "Копия", "1", "b.mp3") + Folder("Папка", List("C:", "Сет", "5", "a.mp3")) + Folder("Папка", List("C:", "Сет", "6", "b.mp3"))));
        Assert.Equal([["Сет"], ["Сет (2)"], ["Без номера"], ["Копия"], ["Папка", "Сет"], ["Папка (2)", "Сет"]], library.Playlists.Select(p => p.Path.ToArray()));
        Assert.Equal(6, library.Playlists.Select(p => string.Join("|", p.Identity!)).Distinct().Count()); // повтор номера не сливает
        Assert.All(library.Playlists, p => Assert.Equal(p.Path.Count, p.Identity!.Count));
        Assert.Equal(library.Playlists[0].Identity, Parse(Nml(List("C:", "Новое имя", "1", "a.mp3"))).Playlists[0].Identity);
    }

    /// <summary>Типы записей; имя плейлиста — в одной форме Юникода, путь файла — буквами самого файла (NTFS их различает).</summary>
    [Fact]
    public void EntryKindsAndUnicode()
    {
        var nfd = "Йод".Normalize(NormalizationForm.FormD);
        var library = Parse(Nml(Folder("Папка", Smart + $"""
            <NODE TYPE="PLAYLIST" NAME="{nfd}"><PLAYLIST ENTRIES="4" TYPE="LIST" UUID="9">
            <ENTRY><PRIMARYKEY TYPE="TRACK" KEY="C:/:{nfd}.mp3"/></ENTRY><ENTRY><PRIMARYKEY TYPE="STEM" KEY="C:/:s.stem.m4a"></PRIMARYKEY></ENTRY>
            <ENTRY><PRIMARYKEY TYPE="REMIXSET" KEY="C:/:set.trak"></PRIMARYKEY></ENTRY><ENTRY><PRIMARYKEY KEY="C:/:w.mp3"></PRIMARYKEY></ENTRY>
            </PLAYLIST></NODE><NODE TYPE="PLAYLIST" NAME="Пусто"><PLAYLIST ENTRIES="0" TYPE="LIST" UUID="10"/></NODE>
            """)));
        Assert.Equal([["Папка", "Йод".Normalize()], ["Папка", "Пусто"]], library.Playlists.Select(p => p.Path.ToArray()));
        Assert.Equal([$"C:\\{nfd}.mp3", @"C:\s.stem.m4a", @"C:\w.mp3"], library.Playlists[0].Files);
        Assert.Equal(1, library.SkippedSmart);
    }

    [Fact]
    public void DamagedAndForeignFiles()
    {
        var whole = Nml(List("C:", "Сет", "1", "a.mp3"));
        AssertDamaged(() => Parse(whole[..^60]));
        // Пустой или только начатый файл — Traktor пишет его: выбор папки не забывается.
        AssertDamaged(() => Parse(""));
        AssertDamaged(() => Parse("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"no\" ?>\n"));
        AssertDamaged(() => Parse(whole[..200]));
        AssertNotTraktor(() => Parse("<?xml version=\"1.0\"?><DJ_PLAYLISTS/>"));
        AssertNotTraktor(() => TraktorLibrary.Read(_dir));
        AssertNotTraktor(() => TraktorLibrary.Read(Path.Combine(_dir, "нет")));
        var text = Path.Combine(_dir, "collection.txt");
        File.WriteAllText(text, whole);
        AssertNotTraktor(() => TraktorLibrary.Read(text));
    }

    /// <summary>DTD и внешние сущности запрещены: содержимое чужого файла не подставляется, «бомба» не раскрывается.</summary>
    [Fact]
    public void DtdAndExternalEntitiesAreRefused()
    {
        var secret = Path.Combine(_dir, "secret.txt");
        File.WriteAllText(secret, "секрет");
        var body = Nml(List("C:", "Сет", "1", "a.mp3"));
        body = body[(body.IndexOf("?>", StringComparison.Ordinal) + 2)..].Replace("NAME=\"Сет\"", "NAME=\"&e;\"");
        Assert.Throws<DJLibrarySync.SyncException>(() => Parse($"<!DOCTYPE NML [<!ENTITY e SYSTEM \"{new Uri(secret).AbsoluteUri}\">]>" + body));
        Assert.Throws<DJLibrarySync.SyncException>(() => Parse("<!DOCTYPE NML [<!ENTITY e \"бомба\">]>" + body));
    }

    /// <summary>Управляющий знак (код 1) в чьём-то теге не мешает прочитать остальную коллекцию.</summary>
    [Fact]
    public void ControlCharactersInTagsDoNotBreakReading()
    {
        var library = Parse(Nml(List("C:", "Сет", "1", "a.mp3"), "<ENTRY TITLE=\"a&#x1;b\"></ENTRY>" + Entry("C:", "a.mp3", 255)));
        Assert.Equal(5, library.Ratings[@"c:\A.MP3"]);
        Assert.Single(library.Playlists);
    }

    /// <summary>Выгрузка одного плейлиста или файл без дерева — не вся библиотека: убирать остальное нельзя.</summary>
    [Fact]
    public void PartialFilesRemoveNothing()
    {
        var set = List("C:", "Сет", "1", "a.mp3");
        var export = Path.Combine(_dir, "Сет.nml");
        File.WriteAllText(export, Nml(set));
        Assert.True(TraktorLibrary.Read(export).IsIncomplete);
        Assert.Equal([["Сет"]], TraktorLibrary.Read(export).Playlists.Select(p => p.Path.ToArray()));
        var collection = Path.Combine(_dir, "collection.nml");
        File.WriteAllText(collection, Nml(set));
        Assert.False(TraktorLibrary.Read(collection).IsIncomplete);
        Assert.True(Parse("<NML VERSION=\"20\"><COLLECTION ENTRIES=\"0\"></COLLECTION></NML>").IsIncomplete);
        Assert.True(Parse($"<NML VERSION=\"20\"><PLAYLISTS>{Folder("$ROOT", set)}</PLAYLISTS></NML>").IsIncomplete);

        var owned = new DJLibrarySync.Ownership();
        DJLibrarySync.Apply(_repo, Parse(Nml(set + List("C:", "Второй", "2", "a.mp3"))), DJLibrarySync.Source.Traktor, owned);
        var result = DJLibrarySync.Apply(_repo, TraktorLibrary.Read(export), DJLibrarySync.Source.Traktor, owned);
        Assert.Empty(result.Stale);
        Assert.True(result.Report.Incomplete);
        // Полная коллекция без второго — предложить убрать.
        Assert.Equal("Второй", Assert.Single(DJLibrarySync.Apply(_repo, TraktorLibrary.Read(collection), DJLibrarySync.Source.Traktor, owned).Stale).Name);
    }

    /// <summary>Файл читается и тогда, когда он открыт у Traktor на запись; сам файл не меняется.</summary>
    [Fact]
    public void ReadsFileOpenedByTraktorAndNeverWrites()
    {
        var file = Path.Combine(_dir, "collection.nml");
        File.WriteAllText(file, Nml(List("C:", "Сет", "1", "a.mp3")));
        var (bytes, stamp) = (File.ReadAllBytes(file), File.GetLastWriteTimeUtc(file));
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Assert.Single(TraktorLibrary.Read(file).Playlists);
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
        Assert.Equal(["collection.nml"], Directory.GetFiles(_dir, "*.nml*").Select(Path.GetFileName));
    }

    // ── Где лежит ────────────────────────────────────────────────────────────

    [Fact]
    public void PicksCollectionUsedLast()
    {
        var ni = Path.Combine(_dir, "Native Instruments");
        string Add(string name, int age)
        {
            var folder = Directory.CreateDirectory(Path.Combine(ni, name)).FullName;
            var file = Path.Combine(folder, "collection.nml");
            File.WriteAllText(file, "");
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(-age));
            return file;
        }
        Assert.Null(TraktorLibrary.FindIn(_dir));
        var old = Add("Traktor 3.9.0", 500);
        var used = Add("Traktor 3.11.1", 10);
        Add("Traktor 4.0.0", 100);
        Add("Maschine 2", 0);
        Directory.CreateDirectory(Path.Combine(ni, "Traktor 5.0.0")); // без коллекции
        Assert.Equal(used, TraktorLibrary.Collection(ni));
        Assert.Equal(used, TraktorLibrary.Collection(_dir)); // выбраны «Документы»
        Assert.Equal(old, TraktorLibrary.Collection(Path.GetDirectoryName(old)!));
        Assert.Equal(old, TraktorLibrary.Collection(old));
        Add("Traktor 3.10.0", 10);
        Assert.Equal(used, TraktorLibrary.Collection(ni)); // даты равны — старшая версия, а не «3.10» после «3.11»
        // Запоминается общая папка: обновление Traktor заведёт новую версию — она и найдётся.
        Assert.Equal(ni, TraktorLibrary.FindIn(_dir));
        Assert.Null(TraktorLibrary.FindIn(null));
        Assert.Null(TraktorLibrary.FindIn(""));
        Assert.Null(TraktorLibrary.FindIn(@"\\server\docs")); // по сети сами не ходим
    }

    // ── Зеркало ──────────────────────────────────────────────────────────────

    /// <summary>Порядок, повторы и рейтинг; повтор не плодит дубли; переименование в Traktor переименовывает зеркало.</summary>
    [Fact]
    public void MirrorRepeatsAndRenames()
    {
        var a = AddTrack(@"C:\Music\DJ\a.mp3");
        var b = AddTrack(@"C:\Music\DJ\b.mp3");
        _repo.SetRating([b], 2);
        var mine = _repo.CreatePlaylist("Сет");
        var owned = new DJLibrarySync.Ownership();
        DJLibrarySync.Report Sync(string name, params string[] files) => DJLibrarySync.Apply(_repo,
            Parse(Nml(Folder("Сеты", List("C:", name, "u", files)), Entry("C:", "Music/DJ/a.mp3", 153) + Entry("C:", "Music/DJ/b.mp3", 0))),
            DJLibrarySync.Source.Traktor, owned).Report;

        var report = Sync("Пик", "Music/DJ/b.mp3", "Music/DJ/a.mp3", "Music/DJ/b.mp3", "Music/DJ/нет.mp3");
        Assert.Equal((1, 2, 3, 1, 1, 1), (report.Playlists, report.Created, report.Found, report.Unavailable, report.Missing, report.Rated));
        Assert.Equal("Traktor", _repo.Playlists().Single(p => p.Id == owned.Root).Name);
        var list = Mirror(owned, "Пик");
        Assert.Equal([b, a, b], _repo.PlaylistOwnTrackIds(list));
        Assert.Equal((3, 2), (Rating(a), Rating(b))); // «без оценки» в Traktor оценку в плеере не стирает

        owned = DJLibrarySync.Ownership.FromJson(owned.ToJson()); // как между запусками
        var count = _repo.Playlists().Count;
        Assert.Equal(0, Sync("Пик", "Music/DJ/a.mp3", "Music/DJ/b.mp3").Created);
        Assert.Equal([a, b], _repo.PlaylistOwnTrackIds(list));
        Sync("Финал", "Music/DJ/a.mp3");
        Assert.Equal("Финал", _repo.Playlists().Single(p => p.Id == list).Name);
        Assert.Equal(count, _repo.Playlists().Count);
        Assert.Empty(_repo.PlaylistOwnTrackIds(mine));
    }

    /// <summary>Регистр букв и форма Юникода (NFC/NFD) у Traktor и в медиатеке могут отличаться — трек тот же.</summary>
    [Fact]
    public void CaseAndUnicodeFormDoNotMatter()
    {
        var nfd = AddTrack("D:\\Музыка\\" + "Йод ё.mp3".Normalize(NormalizationForm.FormD));
        var nfc = AddTrack(@"D:\Музыка\Чай.mp3".Normalize());
        var owned = new DJLibrarySync.Ownership();
        var report = DJLibrarySync.Apply(_repo, Parse(Nml(
            List("d:", "Сет", "1", "музыка/ЙОД Ё.MP3".Normalize(), "МУЗЫКА/чай.mp3".Normalize(NormalizationForm.FormD)),
            Entry("d:", "МУЗЫКА/йод ё.mp3".Normalize(), 255) + Entry("D:", "музыка/Чай.MP3".Normalize(NormalizationForm.FormD), 51))),
            DJLibrarySync.Source.Traktor, owned).Report;
        Assert.Equal((2, 0, 2), (report.Found, report.Unavailable, report.Rated));
        Assert.Equal([nfd, nfc], _repo.PlaylistOwnTrackIds(Mirror(owned, "Сет")));
        Assert.Equal((5, 1), (Rating(nfd), Rating(nfc)));
    }

    /// <summary>Другая буква диска Windows — другой файл: по остатку пути ищется только коллекция с Mac.</summary>
    [Fact]
    public void OtherDriveLetterIsNotGuessed()
    {
        AddTrack(@"D:\Music\a.mp3");
        var report = DJLibrarySync.Apply(_repo, Parse(Nml(List("C:", "Сет", "1", "Music/a.mp3"))), DJLibrarySync.Source.Traktor, new()).Report;
        Assert.Equal((0, 1), (report.Found, report.Unavailable));
    }

    [Fact]
    public void MacCollectionMatchesByRestOfPath()
    {
        var deep = AddTrack(@"D:\Музыка\House\2026\a.mp3".Normalize(NormalizationForm.FormD));
        AddTrack(@"D:\Архив\2026\a.mp3");
        var byName = AddTrack(@"D:\Разное\Единственный.mp3");
        AddTrack(@"D:\X\двойник.mp3");
        AddTrack(@"D:\Y\двойник.mp3");
        var intro = AddTrack(@"D:\Z\01.mp3");
        _repo.SetRating([byName, intro], 1);
        string[] files = ["Users/me/House/2026/a.mp3", "Users/me/Desktop/Единственный.mp3", "Users/me/двойник.mp3", "Users/me/A/01.mp3", "Users/me/B/01.mp3"];
        var owned = new DJLibrarySync.Ownership();
        var report = DJLibrarySync.Apply(_repo, Parse(Nml(List(Mac, "Сет", "1", files), string.Concat(files.Select(f => Entry(Mac, f, 204))))),
            DJLibrarySync.Source.Traktor, owned).Report;
        // Длиннее совпадение — вернее; одно лишь имя файла, даже единственное («Intro.mp3»), ничего не доказывает (ревью 0.19.5).
        Assert.Equal([deep], _repo.PlaylistOwnTrackIds(Mirror(owned, "Сет")));
        Assert.Equal((1, 4, 1), (report.Found, report.Unavailable, report.Rated));
        Assert.Equal((4, 1, 1), (Rating(deep), Rating(byName), Rating(intro))); // совпало лишь имя — поставленная оценка цела
    }

    /// <summary>Мак переименовал диск — один файл записан с двумя именами диска: оба ведут на один трек.</summary>
    [Fact]
    public void SameMacFileOnRenamedVolume()
    {
        var id = AddTrack(@"D:\Music\a.mp3");
        var owned = new DJLibrarySync.Ownership();
        DJLibrarySync.Apply(_repo, Parse(Nml(List(Mac, "Один", "1", "Users/me/Music/a.mp3") + List("Старое имя", "Два", "2", "Users/me/Music/a.mp3"))),
            DJLibrarySync.Source.Traktor, owned);
        Assert.Equal([id], _repo.PlaylistOwnTrackIds(Mirror(owned, "Один")));
        Assert.Equal([id], _repo.PlaylistOwnTrackIds(Mirror(owned, "Два")));
    }

    /// <summary>Сетевой путь из файла Traktor сами не открываем: «нет в медиатеке», но не «нет на диске».</summary>
    [Fact]
    public void NetworkFilesAreNotTouched()
    {
        var report = DJLibrarySync.Apply(_repo, Parse(Nml(List(@"\\nas\music", "Сет", "1", "a.mp3"))), DJLibrarySync.Source.Traktor, new()).Report;
        Assert.Equal((1, 0), (report.Unavailable, report.Missing));
    }
}

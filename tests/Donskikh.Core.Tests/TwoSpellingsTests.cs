using System.Text;
using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using Donskikh.Core.Playlists;

namespace Donskikh.Core.Tests;

/// <summary>W10 №8, №9: «й» одним знаком и двумя на NTFS — два разных файла, и оба могут лежать рядом. Каждый ведёт к своей записи.</summary>
public sealed class TwoSpellingsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-two-").FullName;
    private readonly LibraryDatabase _db;
    private readonly LibraryRepository _repo;

    public TwoSpellingsTests()
    {
        _db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        _repo = new LibraryRepository(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    internal static string C(string text) => text.Normalize(NormalizationForm.FormC);
    internal static string D(string text) => text.Normalize(NormalizationForm.FormD);

    private long Add(string path, long? folder = null, string? media = null, string? cue = null)
    {
        _repo.UpsertTrack(new Track { FilePath = path, FolderId = folder, Title = Path.GetFileName(path), Format = "MP3", Duration = 60, MediaPath = media, CuePath = cue });
        return _repo.TrackIdByPath(path)!.Value;
    }

    private void Sql(string sql)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private List<string> Column(string sql)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    [Fact]
    public void PlaylistLeadsEachNameToItsOwnTrack()
    {
        var m = new PlaylistPathMatcher([(11, C("/m/й.mp3")), (22, D("/m/й.mp3")), (33, C("/m/ё.mp3"))]);
        Assert.Equal((11, 22), (m.Match(C("/m/й.mp3")), m.Match(D("/m/й.mp3"))));
        Assert.Equal(33, m.Match(D("/m/ё.mp3")));   // такой один — другая запись того же имени
        var two = new PlaylistPathMatcher([(11, C("/m/йё.mp3")), (22, D("/m/йё.mp3"))]);
        Assert.Null(two.Match("/m/" + C("й") + D("ё") + ".mp3")); // ни один не точный — не угадываем
    }

    [Fact]
    public void DjPlaylistsAndRatingsKeepTheSpellingOfTheProgram()
    {
        string c = Path.GetFullPath(C("/m/й.mp3")), d = Path.GetFullPath(D("/m/й.mp3"));
        long a = Add(c), b = Add(d);
        var xml = $"""
            <DJ_PLAYLISTS><COLLECTION>
            <TRACK TrackID="1" Rating="255" Location="{RekordboxXml.Location(c)}"/>
            <TRACK TrackID="2" Rating="51" Location="{RekordboxXml.Location(d)}"/>
            </COLLECTION><PLAYLISTS><NODE Type="0" Name="ROOT"><NODE Type="1" KeyType="0" Name="Сет"><TRACK Key="2"/><TRACK Key="1"/></NODE></NODE></PLAYLISTS></DJ_PLAYLISTS>
            """;
        var owned = new DJLibrarySync.Ownership();
        DJLibrarySync.Apply(_repo, DJLibrarySync.Rekordbox(xml), DJLibrarySync.Source.Rekordbox, owned);
        Assert.Equal([b, a], _repo.PlaylistOwnTrackIds(owned.Playlists.Values.Single().Id));
        var rating = _repo.AllTracks().ToDictionary(t => t.Id, t => t.Rating);
        Assert.Equal((5, 1), (rating[a], rating[b]));
    }

    /// <summary>У программы одна и та же песня записана дважды: точный путь важнее похожего, в каком бы порядке они ни шли.</summary>
    [Fact]
    public void ExactPathRatingWins()
    {
        var a = Add(C("/m/й.mp3"));
        var library = new DJLibrarySync.Library([], new Dictionary<string, int> { [C("/m/й.mp3")] = 5, [D("/m/й.mp3")] = 2 }, 0);
        DJLibrarySync.Apply(_repo, library, DJLibrarySync.Source.VirtualDJ, new());
        Assert.Equal(5, _repo.AllTracks().Single(t => t.Id == a).Rating);
    }

    [Fact]
    public void EachCueSheetTakesItsOwnImage()
    {
        string c = C(Path.Combine(_dir, "й")), d = D(Path.Combine(_dir, "й"));
        // Лист лежит отдельно и называет образ другой папки буквами диска.
        var sheet = Path.Combine(_dir, "лист.cue");
        File.WriteAllText(sheet, $"FILE \"{D("й.wav")}\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n");
        var plan = CueImport.Build([sheet], [c + ".wav", d + ".wav"], _ => 1);
        Assert.Equal(d + ".wav", Assert.Single(plan.Entries).MediaPath, StringComparer.Ordinal);
        Assert.Equal([d + ".wav"], plan.CoveredMedia); // соседний файл остаётся обычным треком
    }

    // ── Сверка папок ──

    [Fact]
    public void NeighbourDoesNotInheritTheRecord()
    {
        string c = C("/m/й.mp3"), d = D("/m/й.mp3");
        // Точный файл на месте, рядом появился другой: он новый, даже когда размер и дата совпали.
        var plan = LibrarySyncPlanner.Plan([new StoredFile(7, c, 1, 10, 100, false)], [new DiskFile(d, 1, 10, 100), new DiskFile(c, 1, 10, 100)]);
        Assert.Empty(plan.Moved);
        Assert.Equal([d], plan.ToRead.Select(f => f.Path));

        // Записи нет ни у одного из двух похожих — по написанию не выбрать; совпадения размера и имени тоже нет.
        string one = C("й") + D("ё") + ".mp3", two = D("й") + C("ё") + ".mp3";
        plan = LibrarySyncPlanner.Plan([new StoredFile(7, "/m/" + C("йё.mp3"), 1, 10, 100, false)], [new DiskFile("/m/" + one, 1, 20, 900), new DiskFile("/m/" + two, 1, 30, 900)]);
        Assert.Empty(plan.Moved);
        Assert.Equal([7L], plan.Missing);
    }

    [Fact]
    public void BothNamesMoveToAnotherFolderWithTheirRecords()
    {
        var plan = LibrarySyncPlanner.Plan(
            [new StoredFile(1, C("/a/й.mp3"), 1, 10, 100, false), new StoredFile(2, D("/a/й.mp3"), 1, 10, 100, false)],
            [new DiskFile(D("/b/й.mp3"), 1, 10, 100), new DiskFile(C("/b/й.mp3"), 1, 10, 100)]);
        Assert.Equal([(1L, C("/b/й.mp3")), (2L, D("/b/й.mp3"))], plan.Moved.Select(m => (m.TrackId, m.NewPath)).Order());
    }

    // ── Перенос папки ──

    private string Old(params string[] parts) => Path.Combine([_dir, "Старое", .. parts]);
    private string New(params string[] parts) => Path.Combine([_dir, "Новое", .. parts]);

    [Fact]
    public void NestedFoldersAndEverythingByPathMoveTogether()
    {
        long root = _repo.AddFolder(Old()), nested = _repo.AddFolder(Old("Сеты"));
        long a = Add(Old("a.mp3"), root), b = Add(Old("Сеты", "b.mp3"), nested), alone = Add(Old("Архив", "c.mp3")), outside = Add(Path.Combine(_dir, "Старое 2", "d.mp3"));
        var cue = Add(Old("Сеты", "образ.wav#cue01"), nested, Old("Сеты", "образ.wav"), Old("Сеты", "образ.cue"));
        _repo.Exclude(Old("Сеты", "Черновики"));
        Sql($"INSERT INTO hidden_tracks VALUES ('{Old("Сеты", "убран.mp3")}', 5)");
        Sql($"INSERT INTO removal_journal (track_id, file_path, cue_path, media_path, scope_root, removed_at) VALUES (99, '{Old("x.mp3")}', NULL, '{Old("x.wav")}', '{Old()}', 1)");
        var leaving = new TrashRow(b, Old("Сеты", "b.mp3"), null, Old("лист.cue"));
        Sql($"INSERT INTO win_trash_journal (path, rows, started_at) VALUES ('{Old("Сеты", "в корзину.mp3")}', '{System.Text.Json.JsonSerializer.Serialize(new[] { leaving })}', 1)");
        _repo.NoteUnreadable(Old("Сеты", "битый.mp3"), 1, 1, "x");

        Assert.Equal(4, _repo.RelocateFolder(root, New()));

        Assert.Equal([(root, New()), (nested, New("Сеты"))], _repo.Folders().Select(f => (f.Id, f.Path)));
        Assert.Equal([New("Сеты", "Черновики")], _repo.ExcludedPaths());
        var tracks = _repo.AllTracks().ToDictionary(t => t.Id);
        Assert.Equal([New("a.mp3"), New("Сеты", "b.mp3"), New("Архив", "c.mp3")], new[] { a, b, alone }.Select(i => tracks[i].FilePath));
        Assert.Equal(nested, tracks[b].FolderId);
        Assert.Equal((New("Сеты", "образ.wav#cue01"), New("Сеты", "образ.wav"), New("Сеты", "образ.cue")), (tracks[cue].FilePath, tracks[cue].MediaPath, tracks[cue].CuePath));
        Assert.Equal(Path.Combine(_dir, "Старое 2", "d.mp3"), tracks[outside].FilePath);
        Assert.Equal([New("Сеты", "убран.mp3")], _repo.HiddenPaths());
        Assert.Equal([New("x.mp3") + "|" + New("x.wav") + "|" + New()], Column("SELECT file_path || '|' || media_path || '|' || scope_root FROM removal_journal"));
        Assert.Equal([New("Сеты", "в корзину.mp3")], Column("SELECT path FROM win_trash_journal"));
        Assert.Equal([leaving with { FilePath = New("Сеты", "b.mp3"), CuePath = New("лист.cue") }],
            System.Text.Json.JsonSerializer.Deserialize<List<TrashRow>>(Column("SELECT rows FROM win_trash_journal").Single())!);
        Assert.Equal([New("Сеты", "битый.mp3")], _repo.UnreadableFiles().Select(u => u.Path));
    }

    /// <summary>Новое место внутри старого: новый путь одной строки — прежний путь другой.</summary>
    [Fact]
    public void MovesIntoItsOwnSubfolder()
    {
        long root = _repo.AddFolder(Old()), one = Add(Old("a.mp3"), root), two = Add(Old("Б", "a.mp3"), root);
        Assert.Equal(2, _repo.RelocateFolder(root, Old("Б")));
        var tracks = _repo.AllTracks().ToDictionary(t => t.Id, t => t.FilePath);
        Assert.Equal((Old("Б", "a.mp3"), Old("Б", "Б", "a.mp3")), (tracks[one], tracks[two]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OccupiedPlaceIsRefusedAndNothingChanges(bool folder)
    {
        long root = _repo.AddFolder(Old()), nested = _repo.AddFolder(Old("Сеты"));
        Add(Old("a.mp3"), root);
        Add(Old("Сеты", "b.mp3"), nested);
        if (folder) _repo.AddFolder(New("Сеты")); else Add(New("Сеты", "b.mp3"));
        string[] Everything() => [.. _repo.Folders().Select(f => f.Path), .. _repo.AllTracks().Select(t => t.FilePath)];
        var before = Everything();
        var error = Assert.Throws<InvalidOperationException>(() => _repo.RelocateFolder(root, New()));
        Assert.Contains("Сеты", error.Message);
        Assert.Equal(before, Everything());
    }

    [Fact]
    public void SameExclusionOnTheNewPlaceIsNotAConflict()
    {
        var root = _repo.AddFolder(Old());
        _repo.Exclude(Old("Черновики"));
        _repo.Exclude(New("Черновики"));
        _repo.Exclude(New());
        _repo.RelocateFolder(root, New());
        Assert.Equal(New(), Assert.Single(_repo.Folders()).Path);
        Assert.Equal([New("Черновики")], _repo.ExcludedPaths());
    }

    /// <summary>Трек, который переехал в медиатеке, не становится «убранным» из-за старой записи на новом месте.</summary>
    [Fact]
    public void LibraryTrackBeatsHiddenRecordOnTheNewPlace()
    {
        var root = _repo.AddFolder(Old());
        Add(Old("a.mp3"), root);
        _repo.RemoveTracks([Add(New("a.mp3"))]);
        _repo.RemoveTracks([Add(Old("b.mp3"), root)]);
        _repo.RemoveTracks([Add(New("b.mp3"))]);
        _repo.RelocateFolder(root, New());
        Assert.Equal([New("b.mp3")], _repo.HiddenPaths());
    }

    [Fact]
    public void RelocationDoesNotTouchTheTwinFolder()
    {
        string c = Path.Combine(_dir, C("й")), d = Path.Combine(_dir, D("й"));
        long one = _repo.AddFolder(c), two = _repo.AddFolder(d);
        Add(Path.Combine(c, "a.mp3"), one);
        Add(Path.Combine(d, "a.mp3"), two);
        Assert.Equal(1, _repo.RelocateFolder(one, New()));
        Assert.Equal([Path.Combine(d, "a.mp3"), New("a.mp3")], _repo.AllTracks().Select(t => t.FilePath).OrderByDescending(p => p.Contains(D("й"), StringComparison.Ordinal)));
        Assert.Equal(d, _repo.Folders().Single(f => f.Id == two).Path);
    }
}

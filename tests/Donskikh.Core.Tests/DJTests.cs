using System.Xml;
using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;

namespace Donskikh.Core.Tests;

/// <summary>Метки, теги Serato, выгрузка для rekordbox и Serato, синхронизация (этап 7).</summary>
public sealed class DJTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-dj-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private (LibraryDatabase Db, LibraryRepository Repo, string Music) Import(params string[] fixtures)
    {
        var music = Path.Combine(_dir, "music");
        Directory.CreateDirectory(music);
        foreach (var f in fixtures) File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", f), Path.Combine(music, f));
        var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        new LibraryImporter(db).ImportFolder(music);
        return (db, new LibraryRepository(db), music);
    }

    private static readonly CuePoint[] Sample =
    [
        new() { Kind = CueKind.Hot, Slot = 0, Start = 0.25, Name = "Вступление" },
        new() { Kind = CueKind.Hot, Slot = 3, Start = 0.5, Color = "00CC00" },
        new() { Kind = CueKind.Loop, Slot = 1, Start = 0.1, End = 0.6, Name = "drop" },
    ];

    [Fact]
    public void MarkersRoundTripLikeSerato()
    {
        var geob = SeratoTags.GeobData(Sample);
        Assert.Equal(470, geob.Length);
        Assert.Equal([1, 1], geob[..2]);
        var cues = SeratoTags.CuesFromGeob(geob, 7);
        Assert.Equal(3, cues.Count);
        var hot = cues.Single(c => c is { Kind: CueKind.Hot, Slot: 0 });
        Assert.Equal((0.25, "Вступление", "CC0000", CueOrigin.Serato, 7L), (hot.Start, hot.Name, hot.Color, hot.Origin, hot.TrackId));
        Assert.Equal("00CC00", cues.Single(c => c.Slot == 3).Color);
        var loop = cues.Single(c => c.Kind == CueKind.Loop);
        Assert.Equal((0.1, 0.6, "drop"), (loop.Start, loop.End!.Value, loop.Name));
        // Прочие записи файла (BPMLOCK) сохраняются, старые CUE заменяются.
        var keep = new List<SeratoTags.Entry> { new("BPMLOCK", [1]), new("CUE", new byte[20]) };
        var entries = SeratoTags.EntriesFromPayload(SeratoTags.Payload(Sample[..1], keep));
        Assert.Equal(["COLOR", "CUE", "BPMLOCK"], entries.Select(e => e.Name));
        // base64 по 72 знака без «=», чтение с дописыванием.
        var text = SeratoTags.EncodeBase64(new byte[100]);
        Assert.DoesNotContain("=", text);
        Assert.All(text.Split('\n'), l => Assert.True(l.Length <= 72));
        Assert.Equal(new byte[100], SeratoTags.DecodeBase64(text));
    }

    [Fact]
    public void BeatGridParseOnlyConstantTempo()
    {
        var data = SeratoTags.EncodeBeatGrid(new SeratoTags.Grid(0.215, 124.5));
        var grid = SeratoTags.ParseBeatGrid(data)!.Value;
        Assert.Equal(0.215, grid.FirstBeat, 5);
        Assert.Equal(124.5, grid.Bpm, 5);
        var two = (byte[])data.Clone();
        two[5] = 2;
        Assert.Null(SeratoTags.ParseBeatGrid(two));
        Assert.Null(SeratoTags.ParseBeatGrid([1, 0, 0]));
    }

    [Theory]
    [InlineData("tone.mp3")]
    [InlineData("tone.flac")]
    public void CuesWrittenToFileAreReadBackAndImportedOnce(string fixture)
    {
        var (db, repo, music) = Import(fixture);
        using var _ = db;
        var track = repo.AllTracks().Single();
        var path = Path.Combine(music, fixture);
        SeratoTags.WriteCues(path, Sample);
        var read = SeratoTags.ReadCues(path, track.Id);
        Assert.Equal(3, read.Count);
        // Повторная запись не плодит кадры и сохраняет звук: файл читается, длительность та же.
        SeratoTags.WriteCues(path, Sample[..2]);
        Assert.Equal(2, SeratoTags.ReadCues(path, track.Id).Count);
        using (var f = TagLib.File.Create(path)) Assert.Equal(track.Duration, f.Properties.Duration.TotalSeconds, 2);
        // Импорт: только свободные ячейки, поставленное в плеере не перезаписывается; помнит дату файла.
        repo.SaveCue(new CuePoint { TrackId = track.Id, Kind = CueKind.Hot, Slot = 0, Start = 0.4 }, track.Duration);
        Assert.Equal(1, repo.ImportCues(SeratoTags.ReadCues(path, track.Id), track.Id, track.Duration));
        Assert.Equal(0.4, repo.Cues(track.Id).Single(c => c.Slot == 0).Start);
        var modified = File.GetLastWriteTimeUtc(path);
        Assert.True(repo.NeedsSeratoImport(track.Id, modified));
        repo.MarkSeratoImported(track.Id, modified);
        Assert.False(repo.NeedsSeratoImport(track.Id, modified));
        Assert.True(repo.NeedsSeratoImport(track.Id, modified.AddSeconds(5)));
    }

    [Fact]
    public void CueRepositoryValidatesAndReplaces()
    {
        var (db, repo, _) = Import("tone.wav");
        using var __ = db;
        var t = repo.AllTracks().Single();
        Assert.Throws<ArgumentException>(() => repo.SaveCue(new CuePoint { TrackId = t.Id, Kind = CueKind.Hot, Slot = 0, Start = 99 }, t.Duration));
        Assert.Throws<ArgumentException>(() => repo.SaveCue(new CuePoint { TrackId = t.Id, Kind = CueKind.Loop, Slot = 0, Start = 0.2, End = 0.205 }, t.Duration));
        repo.SaveCue(new CuePoint { TrackId = t.Id, Kind = CueKind.Hot, Slot = 2, Start = 0.1 }, t.Duration);
        var saved = repo.SaveCue(new CuePoint { TrackId = t.Id, Kind = CueKind.Hot, Slot = 2, Start = 0.3, Name = "x" }, t.Duration);
        Assert.True(saved.Id > 0);
        var cue = Assert.Single(repo.Cues(t.Id));
        Assert.Equal((0.3, "x", "0000CC"), (cue.Start, cue.Name, cue.DisplayColor));
        repo.DeleteCue(t.Id, CueKind.Hot, 2);
        Assert.Empty(repo.Cues(t.Id));
        // Метки удаляются вместе с треком.
        repo.SaveCue(new CuePoint { TrackId = t.Id, Kind = CueKind.Hot, Slot = 1, Start = 0.1 }, t.Duration);
        repo.RemoveTracks([t.Id]);
        Assert.Empty(repo.Cues(t.Id));
    }

    [Fact]
    public void RekordboxXmlIsValidAndSyncsBack()
    {
        var (db, repo, music) = Import("tone.mp3", "tone.flac", "tone.wav");
        using var _ = db;
        var tracks = repo.AllTracks();
        repo.SaveCue(new CuePoint { TrackId = tracks[0].Id, Kind = CueKind.Hot, Slot = 1, Start = 0.2, Name = "A & B <x>" }, tracks[0].Duration);
        repo.SaveCue(new CuePoint { TrackId = tracks[0].Id, Kind = CueKind.Loop, Slot = 0, Start = 0.1, End = 0.5 }, tracks[0].Duration);
        var parent = repo.CreatePlaylist("Свадьба");
        var child = repo.CreatePlaylist("Медленные", parent);
        repo.AppendToPlaylist(parent, [tracks[1].Id]);
        repo.AppendToPlaylist(child, [tracks[0].Id, tracks[2].Id]);
        var snapshot = DJLibrarySnapshot.Make(repo);
        Assert.Equal(3, snapshot.Tracks.Count);
        Assert.Equal(2, snapshot.PlaylistCount);
        var xml = RekordboxXml.Encode(snapshot, "0.9.0");
        var doc = new XmlDocument();
        doc.LoadXml(xml);
        Assert.Equal(3, doc.SelectNodes("//COLLECTION/TRACK")!.Count);
        var marks = doc.SelectNodes("//POSITION_MARK")!;
        Assert.Equal(2, marks.Count);
        Assert.Equal("A & B <x>", ((XmlElement)marks[0]!).GetAttribute("Name"));
        Assert.Contains("file://localhost/", xml);
        // Обратно: rekordbox-выгрузка → зеркало «rekordbox» в плейлистах.
        var library = DJLibrarySync.Rekordbox(xml);
        Assert.Equal([["Свадьба", "Свадьба"], ["Свадьба", "Медленные"]], library.Playlists.Select(p => p.Path.ToArray()));
        Assert.Equal(tracks[0].FilePath.Normalize(System.Text.NormalizationForm.FormC), library.Playlists[1].Files[0], ignoreCase: OperatingSystem.IsWindows());
        var owned = new DJLibrarySync.Ownership();
        var report = DJLibrarySync.Apply(repo, library, DJLibrarySync.Source.Rekordbox, owned).Report;
        Assert.Equal((2, 3, 0), (report.Playlists, report.Found, report.Unavailable));
        var root = owned.Root!.Value;
        var mirror = repo.Playlists().Where(p => p.ParentId == root).ToList();
        var wedding = Assert.Single(mirror);
        Assert.Equal("Свадьба", wedding.Name);

        // Mac 1.1.9: свой плейлист пользователя в зеркале и его трек в плейлисте зеркала не теряются,
        // одноимённый личный плейлист не перезаписывается, пропавшее в программе убирается только с согласия.
        var mine = repo.CreatePlaylist("Мой", root);
        var sameName = repo.CreatePlaylist("Свадьба", root);
        repo.AppendToPlaylist(sameName, [tracks[2].Id]);
        var slow = owned.Playlists.Single(kv => kv.Key.EndsWith("Медленные")).Value.Id;
        repo.AppendToPlaylist(slow, [tracks[1].Id]); // добавил сам
        var partial = library with { Playlists = library.Playlists.Take(1).ToList() };
        var again = DJLibrarySync.Apply(repo, partial, DJLibrarySync.Source.Rekordbox, owned);
        Assert.Equal(root, owned.Root);
        Assert.Equal(0, again.Report.Removed);
        Assert.Equal("Медленные", Assert.Single(again.Stale).Name); // предложено, но не убрано
        Assert.Contains(repo.Playlists(), p => p.Id == slow);
        Assert.Equal([tracks[2].Id], repo.PlaylistOwnTrackIds(sameName));
        // Полная синхронизация: трек, добавленный вручную, остаётся (в конце).
        DJLibrarySync.Apply(repo, library, DJLibrarySync.Source.Rekordbox, owned);
        Assert.Equal([tracks[0].Id, tracks[2].Id, tracks[1].Id], repo.PlaylistOwnTrackIds(slow));
        // Пустая выгрузка ничего не предлагает убрать.
        Assert.Empty(DJLibrarySync.Apply(repo, library with { Playlists = [] }, DJLibrarySync.Source.Rekordbox, owned).Stale);
        // «Убрать»: только своё; личный плейлист внутри убранного поднимается выше и остаётся.
        var inner = repo.CreatePlaylist("Личный внутри", slow);
        var stale = DJLibrarySync.Apply(repo, partial, DJLibrarySync.Source.Rekordbox, owned).Stale;
        Assert.Equal(1, DJLibrarySync.RemoveStale(repo, owned, stale.Select(x => x.Key)));
        var left = repo.Playlists();
        Assert.DoesNotContain(left, p => p.Id == slow);
        Assert.Contains(left, p => p.Id == inner);
        Assert.Contains(left, p => p.Id == mine);
        Assert.Contains(left, p => p.Id == sameName);
        // Зеркало прежней версии отдаётся пользователю под новым именем.
        Assert.Equal("rekordbox (прежняя синхронизация)", DJLibrarySync.ReleaseLegacyRoot(repo, DJLibrarySync.Source.Rekordbox, root));
        Assert.Throws<DJLibrarySync.SyncException>(() => DJLibrarySync.Rekordbox("<x/>"));
        Assert.Equal(5, DJLibrarySync.Stars(255));
        Assert.Equal(3, DJLibrarySync.Stars(153));
    }

    /// <summary>«Убрать раздел» (как на Mac): созданное синхронизацией удаляется, своё пользователя остаётся.</summary>
    [Fact]
    public void RemoveSectionKeepsUsersOwnPlaylists()
    {
        var (db, repo, _) = Import("tone.mp3", "tone.wav");
        using var _db = db;
        var tracks = repo.AllTracks();
        var library = new DJLibrarySync.Library([new(["Свадьба"], [tracks[0].FilePath]), new(["Свадьба", "Медленные"], [tracks[1].FilePath])], new Dictionary<string, int>(), 0);
        var owned = new DJLibrarySync.Ownership();
        DJLibrarySync.Apply(repo, library, DJLibrarySync.Source.Serato, owned);
        var root = owned.Root!.Value;
        var wedding = owned.Playlists.Values.Select(v => v.Id).First(id => repo.Playlists().Single(p => p.Id == id).ParentId == root);
        var mine = repo.CreatePlaylist("Мой", wedding);
        // Пустой корень — удаляется целиком; свой плейлист пользователя — на верхний уровень.
        Assert.Null(DJLibrarySync.RemoveSection(repo, DJLibrarySync.Source.Serato, owned));
        var left = repo.Playlists();
        Assert.Equal(["Мой"], left.Select(p => p.Name));
        Assert.Null(left.Single().ParentId);
        Assert.Null(owned.Root);
        Assert.Empty(owned.Playlists);

        // Корень, куда пользователь сам добавил трек, остаётся под новым именем.
        DJLibrarySync.Apply(repo, library, DJLibrarySync.Source.Serato, owned);
        repo.AppendToPlaylist(owned.Root!.Value, [tracks[1].Id]);
        Assert.Equal("Serato (прежняя синхронизация)", DJLibrarySync.RemoveSection(repo, DJLibrarySync.Source.Serato, owned));
        Assert.Equal(["Serato (прежняя синхронизация)", "Мой"], repo.Playlists().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void SeratoCratesRoundTripWithBackup()
    {
        var (db, repo, music) = Import("tone.mp3", "tone.wav");
        using var _ = db;
        var tracks = repo.AllTracks();
        var parent = repo.CreatePlaylist("Сет: 1/2");
        var child = repo.CreatePlaylist("Разогрев", parent);
        repo.AppendToPlaylist(parent, [tracks[0].Id]);
        repo.AppendToPlaylist(child, [tracks[1].Id, tracks[0].Id]);
        var crates = SeratoCrates.Crates(DJLibrarySnapshot.Make(repo, includeWholeLibrary: false));
        Assert.Equal(["Сет- 1-2.crate", "Сет- 1-2%%Разогрев.crate"], crates.Select(c => c.FileName));
        var serato = Path.Combine(_dir, "_Serato_");
        Assert.Equal((2, 0), SeratoCrates.Write(crates, serato));
        Assert.Equal((2, 2), SeratoCrates.Write(crates, serato));
        Assert.Single(Directory.GetDirectories(serato, "DONSKIKH backup*")); // рядом с Subcrates, как на Mac
        // Путь в крате — без диска, через «/»; обратно — тот же файл.
        var paths = SeratoCrates.TrackPaths(crates[1].Data);
        Assert.DoesNotContain(paths, p => p.Contains('\\') || p.StartsWith('/') || p.Contains(':'));
        var library = DJLibrarySync.Serato(serato);
        Assert.Equal(2, library.Playlists.Count);
        Assert.Equal(Path.GetFullPath(tracks[1].FilePath), Path.GetFullPath(library.Playlists[1].Files[0]));
        Assert.Throws<DJLibrarySync.SyncException>(() => DJLibrarySync.Serato(_dir));
    }

    /// <summary>VirtualDJ (Mac 1.1.13): рейтинг из database.xml, вложенные списки, фильтр-папки, старые m3u; битый список — «не полностью».</summary>
    [Fact]
    public void VirtualDJListsRatingsAndIncompleteSource()
    {
        var (db, repo, music) = Import("tone.mp3", "tone.flac");
        using var _ = db;
        var mp3 = Path.Combine(music, "tone.mp3");
        var flac = Path.Combine(music, "tone.flac");
        var vdj = Directory.CreateDirectory(Path.Combine(_dir, "VirtualDJ")).FullName;
        File.WriteAllText(Path.Combine(vdj, "database.xml"), $"""<?xml version="1.0"?><VirtualDJ_Database><Song FilePath="{mp3}"><Tags Stars="4"/></Song></VirtualDJ_Database>""");
        var sets = Directory.CreateDirectory(Path.Combine(vdj, "MyLists", "Сеты")).FullName;
        File.WriteAllText(Path.Combine(sets, "Пятница.vdjfolder"), $"""<?xml version="1.0"?><VirtualFolder><song path="{flac}"/><song path="{mp3}"/></VirtualFolder>""");
        File.WriteAllText(Path.Combine(vdj, "MyLists", "Умный.vdjfolder"), """<?xml version="1.0"?><FilterFolder filter="bpm>120"/>""");
        Directory.CreateDirectory(Path.Combine(vdj, "Playlists"));
        File.WriteAllText(Path.Combine(vdj, "Playlists", "Старый.m3u"), mp3 + "\n");
        var library = DJLibrarySync.VirtualDJ(vdj);
        Assert.Equal(1, library.SkippedSmart);
        Assert.False(library.IsIncomplete);
        Assert.Contains(library.Playlists, p => p.Path.SequenceEqual(["Сеты", "Пятница"]) && p.Files.Count == 2);
        Assert.Contains(library.Playlists, p => p.Path.SequenceEqual(["Старый"]));
        var owned = new DJLibrarySync.Ownership();
        var result = DJLibrarySync.Apply(repo, library, DJLibrarySync.Source.VirtualDJ, owned);
        Assert.Equal(1, result.Report.Rated);
        Assert.Equal(4, repo.AllTracks().First(t => t.FilePath == mp3).Rating);

        // Список оборван — источник неполный: прочитанное обновляется, убрать ничего не предлагается.
        File.WriteAllText(Path.Combine(vdj, "Playlists", "Старый.m3u"), "");
        File.Delete(Path.Combine(vdj, "Playlists", "Старый.m3u"));
        File.WriteAllText(Path.Combine(sets, "Пятница.vdjfolder"), "<VirtualFolder><song path=");
        var broken = DJLibrarySync.VirtualDJ(vdj);
        Assert.True(broken.IsIncomplete);
        var again = DJLibrarySync.Apply(repo, broken, DJLibrarySync.Source.VirtualDJ, owned);
        Assert.Empty(again.Stale);
        Assert.True(again.Report.Incomplete);
        Assert.Throws<DJLibrarySync.SyncException>(() => DJLibrarySync.VirtualDJ(_dir + "/нет"));
    }

    /// <summary>iTunes Library.xml (Mac 1.1.13): папки, умные и служебные пропускаются, переименование по Persistent ID.</summary>
    [Fact]
    public void ITunesLibraryXmlFoldersSmartAndRename()
    {
        var (db, repo, music) = Import("tone.mp3", "tone.flac");
        using var _ = db;
        string Loc(string f) => new Uri(Path.Combine(music, f)).AbsoluteUri;
        string Xml(string name) => $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>Tracks</key><dict>
                <key>1</key><dict><key>Track ID</key><integer>1</integer><key>Location</key><string>{{Loc("tone.mp3")}}</string><key>Rating</key><integer>80</integer></dict>
                <key>2</key><dict><key>Track ID</key><integer>2</integer><key>Location</key><string>{{Loc("tone.flac")}}</string><key>Rating</key><integer>100</integer><key>Rating Computed</key><true/></dict>
              </dict>
              <key>Playlists</key><array>
                <dict><key>Name</key><string>Медиатека</string><key>Master</key><true/><key>Playlist Persistent ID</key><string>M</string></dict>
                <dict><key>Name</key><string>Музыка</string><key>Distinguished Kind</key><integer>4</integer><key>Playlist Persistent ID</key><string>D</string></dict>
                <dict><key>Name</key><string>Диджей</string><key>Folder</key><true/><key>Playlist Persistent ID</key><string>F</string></dict>
                <dict><key>Name</key><string>{{name}}</string><key>Playlist Persistent ID</key><string>A</string><key>Parent Persistent ID</key><string>F</string>
                  <key>Playlist Items</key><array><dict><key>Track ID</key><integer>2</integer></dict><dict><key>Track ID</key><integer>1</integer></dict></array></dict>
                <dict><key>Name</key><string>Сет</string><key>Playlist Persistent ID</key><string>B</string><key>Playlist Items</key><array><dict><key>Track ID</key><integer>1</integer></dict></array></dict>
                <dict><key>Name</key><string>Сет</string><key>Playlist Persistent ID</key><string>C</string><key>Playlist Items</key><array/></dict>
                <dict><key>Name</key><string>Умный</string><key>Smart Info</key><data>AA==</data><key>Playlist Persistent ID</key><string>S</string></dict>
              </array>
            </dict></plist>
            """;
        var library = DJLibrarySync.ITunesXml(Xml("Пятница"));
        Assert.Equal(1, library.SkippedSmart);
        Assert.Equal(3, library.Playlists.Count);
        Assert.Contains(library.Playlists, p => p.Path.SequenceEqual(["Диджей", "Пятница"]) && p.Files.Count == 2);
        var owned = new DJLibrarySync.Ownership();
        var result = DJLibrarySync.Apply(repo, library, DJLibrarySync.Source.ITunes, owned);
        Assert.Equal(1, result.Report.Rated); // «Rating Computed» — не оценка трека
        Assert.Equal(2, repo.Playlists().Count(p => p.Name == "Сет")); // одноимённые не сливаются
        var friday = repo.Playlists().Single(p => p.Name == "Пятница").Id;
        DJLibrarySync.Apply(repo, DJLibrarySync.ITunesXml(Xml("Суббота")), DJLibrarySync.Source.ITunes, owned);
        Assert.Equal("Суббота", repo.Playlists().Single(p => p.Id == friday).Name); // переименование, а не новый
        Assert.Throws<DJLibrarySync.SyncException>(() => DJLibrarySync.ITunesXml("<x/>"));
    }

    [Fact]
    public void RekordboxSameNamesAreKeptApartAndServiceListSkipped()
    {
        const string xml = """
            <DJ_PLAYLISTS Version="1.0.0"><COLLECTION/><PLAYLISTS><NODE Type="0" Name="ROOT">
              <NODE Name="Сет" Type="1" KeyType="0"/><NODE Name="Сет" Type="1" KeyType="0"/><NODE Name="CUE Analysis Playlist" Type="1" KeyType="0"/>
            </NODE></PLAYLISTS></DJ_PLAYLISTS>
            """;
        var library = DJLibrarySync.Rekordbox(xml);
        Assert.Equal([["Сет"], ["Сет (2)"]], library.Playlists.Select(p => p.Path.ToArray()).ToArray());
    }

    /// <summary>«Границы и метки» (Mac 1.1.14): границы и hot cue одной транзакцией, петли не трогаются.</summary>
    [Fact]
    public void BoundsAndHotCuesSaveTogether()
    {
        var (db, repo, _) = Import("tone.flac");
        using var __ = db;
        var t = repo.AllTracks().Single();
        repo.SaveCue(new CuePoint { TrackId = t.Id, Kind = CueKind.Hot, Slot = 0, Start = 0.1 }, t.Duration);
        repo.SaveCue(new CuePoint { TrackId = t.Id, Kind = CueKind.Loop, Slot = 1, Start = 0.1, End = 0.3 }, t.Duration);
        repo.SaveBoundsAndHotCues(t.Id, 0.05, null, [new CuePoint { TrackId = t.Id, Kind = CueKind.Hot, Slot = 2, Start = 0.2, Name = "Дроп" }], t.Duration);
        var cues = repo.Cues(t.Id);
        Assert.Equal([(CueKind.Hot, 2), (CueKind.Loop, 1)], cues.Select(c => (c.Kind, c.Slot)).OrderBy(x => x.Kind).ToArray());
        Assert.Equal(0.05, repo.AllTracks().Single().PlayStart);
        // Метка вне трека — не сохраняется ничего.
        Assert.Throws<ArgumentException>(() => repo.SaveBoundsAndHotCues(t.Id, null, null, [new CuePoint { TrackId = t.Id, Kind = CueKind.Hot, Slot = 0, Start = 99 }], t.Duration));
        Assert.Equal(0.05, repo.AllTracks().Single().PlayStart);
        Assert.Equal(2, repo.Cues(t.Id).Count);
    }
}

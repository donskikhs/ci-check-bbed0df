using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;
namespace Donskikh.App.Tests;

/// <summary>Находки ревью 0.19.5: метки Serato и рейтинги не теряются и не возвращаются, база 0.19.4 обновляется.</summary>
public sealed class CueAndSyncSafetyTests(ITestOutputHelper log) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-cuesafety-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }
    private static MixStructure Structure() =>
        new(120, 0, 0.9, 0, 16, 112, null, 6, Enumerable.Repeat((byte)8, 64).ToArray(), Enumerable.Repeat((byte)9, 64).ToArray());
    private static CuePoint Hot(long id, int slot, double start, string n) => new() { TrackId = id, Kind = CueKind.Hot, Slot = slot, Start = start, Name = n };

    // Файл занят на запись (предпроверка проходит, TagLib — нет): метки Serato должны остаться в файле.
    [Fact]
    public async Task BusyFileSeratoCues()
    {
        var path = Path.Combine(_dir, "a.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        SeratoTags.WriteCues(path, [Hot(0, 0, 50, "S1"), Hot(0, 1, 60, "S2")]);
        using var lib = new LibraryService(Path.Combine(_dir, "l.sqlite"));
        var id = await lib.Run(r =>
        {
            r.UpsertTrack(MetadataReader.Read(path, null, 1) with { Duration = 130 });
            var i = r.TrackIdByPath(path)!.Value;
            r.SaveAnalysis(i, new AnalysisValues(120, "Am", 0, 0, 128, -9, 0.9, 120, Structure()));
            return i;
        });
        AutoCuesReport rep;
        // Файл занимают ровно между предпроверкой и чтением меток.
        FileStream? busy = null;
        SeratoCueSync.BeforeRead.Value = p => busy ??= new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try { rep = await AutoCuePlacer.PlaceAsync(lib, [id], writeTags: false); }
        finally { SeratoCueSync.BeforeRead.Value = null; busy?.Dispose(); }
        Assert.NotNull(busy);
        log.WriteLine(rep.ToString());
        Assert.Equal((0, 1), (rep.Placed, rep.Unavailable));
        log.WriteLine("база: " + string.Join(", ", (await lib.Run(r => r.Cues(id))).Select(c => $"{c.Slot}:{c.Name}")));
        var t = (await lib.Run(r => r.TrackById(id)))!;
        await SeratoCueSync.WriteAsync(lib, t);
        var left = SeratoTags.ReadCues(path, id);
        log.WriteLine("файл: " + string.Join(", ", left.Select(c => $"{c.Slot}:{c.Name}")));
        Assert.Contains(left, c => c.Name == "S1");
    }

    // Удалённая на панели метка после постороннего изменения файла.
    [Fact]
    public async Task DeletedCueAfterOutsideChange()
    {
        var path = Path.Combine(_dir, "b.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        SeratoTags.WriteCues(path, [Hot(0, 0, 50, "S1"), Hot(0, 1, 60, "S2")]);
        using var lib = new LibraryService(Path.Combine(_dir, "l.sqlite"));
        var id = await lib.Run(r => { r.UpsertTrack(MetadataReader.Read(path, null, 1) with { Duration = 130 }); return r.TrackIdByPath(path)!.Value; });
        var t = (await lib.Run(r => r.TrackById(id)))!;
        await SeratoCueSync.ImportAsync(lib, t);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        await lib.Run(r => r.DeleteCue(id, CueKind.Hot, 1));
        await SeratoCueSync.WriteAsync(lib, t);
        Assert.DoesNotContain(SeratoTags.ReadCues(path, id), c => c.Slot == 1);
        Assert.DoesNotContain(await lib.Run(r => r.Cues(id)), c => c.Slot == 1);
    }

    [Fact]
    public void WrongTrackFromOtherComputer()
    {
        using var db = new LibraryDatabase(Path.Combine(_dir, "t.sqlite"));
        var repo = new LibraryRepository(db);
        repo.UpsertTrack(new Track { FilePath = "/music/Album Y/CD1/01.mp3", Title = "Y", Format = "MP3", Duration = 100, DateAdded = 1 });
        repo.UpsertTrack(new Track { FilePath = "/music/Other/Intro.mp3", Title = "I", Format = "MP3", Duration = 100, DateAdded = 1 });
        var a = "/Volumes/Macintosh HD/Users/me/Album X/CD1/01.mp3"; var b = "/Volumes/Macintosh HD/Users/me/Zzz/Intro.mp3";
        var lib = new DJLibrarySync.Library([new(["P"], [a, b])], new Dictionary<string, int> { [a] = 5 }, 0, Elsewhere: new HashSet<string> { a, b });
        var r = DJLibrarySync.Apply(repo, lib, DJLibrarySync.Source.Traktor, new());
        log.WriteLine($"found {r.Report.Found} rated {r.Report.Rated}; " + string.Join(",", repo.AllTracks().Select(t => $"{t.Title}:{t.Rating}")));
        Assert.Equal(0, r.Report.Found);
    }

    [Fact]
    public void UpgradeFrom23KeepsData()
    {
        var p = Path.Combine(_dir, "m.sqlite");
        using (var db = new LibraryDatabase(p))
        {
            new LibraryRepository(db).UpsertTrack(new Track { FilePath = "/a.mp3", Title = "A", Format = "MP3", Duration = 1, DateAdded = 1 });
            db.Execute("DROP INDEX idx_tracks_isrc; ALTER TABLE tracks DROP COLUMN isrc; ALTER TABLE tracks DROP COLUMN source_version; ALTER TABLE tracks DROP COLUMN quality_verdict; ALTER TABLE tracks DROP COLUMN quality_cutoff; ALTER TABLE tracks DROP COLUMN quality_kbps; ALTER TABLE tracks DROP COLUMN quality_checked_at; PRAGMA user_version = 23;");
        }
        using var again = new LibraryDatabase(p);
        var repo = new LibraryRepository(again);
        var t = repo.AllTracks().Single();
        Assert.Equal(26, again.UserVersion);
        Assert.True(repo.SaveQuality(t, new(Core.Sound.QualityVerdict.Suspicious, 16100, 128), 7));
        t = repo.TrackById(t.Id)!;
        Assert.Equal((16100d, 128, 7d, (string?)null), (t.Quality!.CutoffHz!.Value, t.Quality.EstimatedKbps!.Value, t.QualityCheckedAt!.Value, t.Isrc));
        repo.UpsertTrack(t with { Isrc = "USRC17607839" });
        t = repo.TrackById(t.Id)!;
        Assert.Equal("USRC17607839", t.Isrc); Assert.NotNull(t.Quality); Assert.Null(t.MixStructure);
    }

    /// <summary>Экспорт в Serato: метка, добавленная в Serato после прошлого чтения, остаётся в файле.</summary>
    [Fact]
    public async Task ExportKeepsCuesAddedInSerato()
    {
        var path = Path.Combine(_dir, "c.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        using var lib = new LibraryService(Path.Combine(_dir, "l.sqlite"));
        var id = await lib.Run(r =>
        {
            r.UpsertTrack(MetadataReader.Read(path, null, 1) with { Duration = 130 });
            var i = r.TrackIdByPath(path)!.Value;
            r.SaveCue(Hot(i, 0, 10, "моя"), 130);
            r.ReplacePlaylistEntries(r.CreatePlaylist("P"), [i]);
            return i;
        });
        SeratoTags.WriteCues(path, [Hot(id, 3, 60, "S")]);
        var snapshot = await lib.Run(r => DJLibrarySnapshot.Make(r, includeWholeLibrary: false));
        Assert.Equal((1, 0, 0), await MainWindow.WriteSeratoCuesAsync(lib, snapshot));
        Assert.Equal(["моя", "S"], SeratoTags.ReadCues(path, id).OrderBy(c => c.Slot).Select(c => c.Name));
    }

    /// <summary>Метку, удаления которой никто не видел, запись из файла не стирает — и в плеер она не возвращается (ревью W13).</summary>
    [Fact]
    public async Task CueMissedByOldVersionStaysInTheFile()
    {
        var path = Path.Combine(_dir, "d.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        SeratoTags.WriteCues(path, [Hot(0, 0, 50, "S1"), Hot(0, 3, 60, "пропущена")]);
        using var lib = new LibraryService(Path.Combine(_dir, "l.sqlite"));
        var id = await lib.Run(r =>
        {
            r.UpsertTrack(MetadataReader.Read(path, null, 1) with { Duration = 130 });
            var i = r.TrackIdByPath(path)!.Value;
            r.ImportCues([Hot(i, 0, 50, "S1")], i, 130);
            r.MarkSeratoImported(i, File.GetLastWriteTimeUtc(path)); // так отмечала 0.19.5
            return i;
        });
        var t = (await lib.Run(r => r.TrackById(id)))!;
        await lib.Run(r => r.SaveCue(Hot(id, 1, 70, "новая"), 130, writeTags: true));
        await SeratoCueSync.WriteAsync(lib, t);
        Assert.Equal([0, 1, 3], SeratoTags.ReadCues(path, id).Select(c => c.Slot).Order());
        Assert.Equal([0, 1], (await lib.Run(r => r.Cues(id))).Select(c => c.Slot));
        Assert.False(await lib.Run(r => r.AreTagsBehind(id)));
    }

    /// <summary>Метка стояла дальше длины из базы (дека знает настоящую): удалили — в файле её нет (ревью W13).</summary>
    [Fact]
    public async Task DeletedCueBeyondStoredDurationLeavesTheFile()
    {
        var path = Path.Combine(_dir, "e.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        using var lib = new LibraryService(Path.Combine(_dir, "l.sqlite"));
        var id = await lib.Run(r => { r.UpsertTrack(MetadataReader.Read(path, null, 1) with { Duration = 100 }); return r.TrackIdByPath(path)!.Value; });
        var t = (await lib.Run(r => r.TrackById(id)))!;
        await lib.Run(r => r.SaveCue(Hot(id, 0, 105, "за длиной"), 120, writeTags: true));
        await SeratoCueSync.WriteAsync(lib, t);
        Assert.Single(SeratoTags.ReadCues(path, id));
        await lib.Run(r => r.DeleteCue(id, CueKind.Hot, 0, writeTags: true));
        await SeratoCueSync.WriteAsync(lib, t);
        Assert.Empty(SeratoTags.ReadCues(path, id));
        Assert.False(await lib.Run(r => r.AreTagsBehind(id)));
    }
}

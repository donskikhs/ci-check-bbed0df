using Donskikh.Core.Database;
using Donskikh.Core.Library;

namespace Donskikh.Core.Tests;

public sealed class LibraryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-tests-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private LibraryDatabase NewDb() => new(Path.Combine(_dir, "library.sqlite"));

    [Fact]
    public void FreshDatabaseHasCurrentSchemaVersion()
    {
        using var db = NewDb();
        Assert.Equal(26, db.UserVersion);
        var columns = Columns(db, "tracks");
        foreach (var c in new[] { "file_path", "camelot_key", "analyzed_bpm", "beat_offset", "grid_confidence",
                     "analysis_failed_at", "analysis_error", "rating", "comment", "remixer", "serato_bpm", "cue_path", "has_video", "mix_structure" })
            Assert.Contains(c, columns);
        Assert.Contains("sort_index", Columns(db, "folders"));
        Assert.Contains("position", Columns(db, "folder_track_order"));
    }

    [Fact]
    public void ReopeningDoesNotReapplyMigrations()
    {
        using (var db = NewDb()) new LibraryRepository(db).AddFolder("/music");
        using var again = NewDb();
        Assert.Equal(26, again.UserVersion);
    }

    [Fact]
    public void ImportsFixtureFolderAndReadsTags()
    {
        var music = Path.Combine(_dir, "music", "sub");
        Directory.CreateDirectory(music);
        foreach (var f in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures")))
            File.Copy(f, Path.Combine(music, Path.GetFileName(f)));
        File.WriteAllText(Path.Combine(music, "notes.txt"), "не музыка");
        File.WriteAllText(Path.Combine(music, "tone.caf"), "CAF в Windows не принимается");

        using var db = NewDb();
        var result = new LibraryImporter(db).ImportFolder(Path.Combine(_dir, "music"));
        Assert.Equal(7, result.Found);
        Assert.Equal(7, result.Added);

        var tracks = new LibraryRepository(db).AllTracks();
        Assert.Equal(7, tracks.Count);
        Assert.All(tracks, t =>
        {
            Assert.True(t.Duration > 0.5, $"{t.FilePath}: длительность {t.Duration}");
            Assert.True(t.FileSize > 0);
            Assert.Equal(44_100, t.SampleRate);
            Assert.Equal(2, t.Channels);
            Assert.NotNull(t.FolderId);
        });
        Assert.Equal(["AAC", "AAC", "AIFF", "ALAC", "FLAC", "MP3", "WAV"], tracks.Select(t => t.Format).Order());
        var adts = tracks.Single(t => t.FilePath.EndsWith(".aac", StringComparison.Ordinal));
        Assert.InRange(adts.Bitrate ?? 0, 64_000, 512_000);

        // Повторный импорт не дублирует и не перечитывает неизменённые файлы (как на Mac).
        var again = new LibraryImporter(db).ImportFolder(Path.Combine(_dir, "music"));
        Assert.Equal(0, again.Added);
        Assert.Equal(0, again.Updated);
        Assert.Equal(7, new LibraryRepository(db).AllTracks().Count);
    }

    [Fact]
    public void RecordPlayUpdatesCounterAndHistory()
    {
        using var db = NewDb();
        var repo = new LibraryRepository(db);
        var folder = repo.AddFolder("/music");
        repo.UpsertTrack(new Models.Track { FilePath = "/music/a.mp3", FolderId = folder, Title = "a", Format = "MP3", DateAdded = 1 });
        var id = repo.AllTracks().Single().Id;
        repo.RecordPlay(id);
        repo.RecordPlay(id);
        var t = repo.AllTracks().Single();
        Assert.Equal(2, t.PlayCount);
        Assert.NotNull(t.LastPlayed);
        using var cmd = db.Connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM play_history";
        Assert.Equal(2L, cmd.ExecuteScalar());
    }

    private static List<string> Columns(LibraryDatabase db, string table)
    {
        using var cmd = db.Connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(1));
        return list;
    }

    /// <summary>Трек убрали из медиатеки, пока он играл: прослушивание не пишется и не даёт ошибки (Mac 1.1.18).</summary>
    [Fact]
    public void PlayOfRemovedTrackIsNotRecorded()
    {
        using var db = NewDb();
        Assert.Null(new LibraryRepository(db).RecordPlay(424_242));
    }
}

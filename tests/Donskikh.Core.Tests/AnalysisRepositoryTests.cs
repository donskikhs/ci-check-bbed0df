using Donskikh.Core.Database;
using Donskikh.Core.Library;

namespace Donskikh.Core.Tests;

/// <summary>Запись анализа в медиатеку — те же правила, что в TrackRepository.swift.</summary>
public sealed class AnalysisRepositoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-an-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private (LibraryDatabase Db, LibraryRepository Repo) Import(params string[] fixtures)
    {
        var music = Path.Combine(_dir, "music");
        Directory.CreateDirectory(music);
        foreach (var f in fixtures) File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", f), Path.Combine(music, f));
        var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        new LibraryImporter(db).ImportFolder(music);
        return (db, new LibraryRepository(db));
    }

    [Fact]
    public void AnalysisFillsOnlyEmptyTagsAndQueueOrder()
    {
        var (db, repo) = Import("tone.flac", "tone.wav", "tone.mp3");
        using var _ = db;
        var tracks = repo.AllTracks();
        var tagged = tracks.Single(t => t.Format == "FLAC");
        // У одного трека темп и тональность «из тегов».
        using (var cmd = db.Connection.CreateCommand())
        {
            cmd.CommandText = $"UPDATE tracks SET bpm = NULL, musical_key = NULL, camelot_key = NULL; UPDATE tracks SET bpm = 124, musical_key = 'Gm', camelot_key = '6A' WHERE id = {tagged.Id}";
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(3, repo.CountNeedingAnalysis());
        var untagged = repo.TracksNeedingAnalysis(100, untaggedOnly: true);
        Assert.Equal(2, untagged.Count);
        Assert.DoesNotContain(untagged, t => t.Id == tagged.Id);
        Assert.True(untagged[0].Id > untagged[1].Id, "от новых к старым");
        Assert.Single(repo.TracksNeedingAnalysis(1, before: untagged[0].Id, untaggedOnly: true));

        var values = new AnalysisValues(127.98, "Am", 0.31, 0.05, 59.9, -9.5, 0.9, 128);
        repo.SaveAnalysis(tagged.Id, values);
        repo.SaveAnalysis(untagged[0].Id, values);
        var t1 = repo.AllTracks().Single(t => t.Id == tagged.Id);
        Assert.Equal(124, t1.Bpm);              // тег не тронут
        Assert.Equal("Gm", t1.MusicalKey);
        Assert.Equal(127.98, t1.AnalyzedBpm);
        Assert.Equal("Am", t1.AnalyzedKey);
        Assert.Equal(0.31, t1.BeatOffset);
        Assert.Equal(0.9, t1.GridConfidence);
        Assert.Equal(-9.5, t1.Loudness);
        Assert.True(t1.IsAnalyzed);
        var t2 = repo.AllTracks().Single(t => t.Id == untagged[0].Id);
        Assert.Equal(128, t2.Bpm);              // пустой тег — из анализа (DisplayBpm)
        Assert.Equal("Am", t2.MusicalKey);
        Assert.Equal("8A", t2.CamelotKey);
        Assert.Equal(1, repo.CountNeedingAnalysis());

        repo.MarkAnalysisFailed(untagged[1].Id, "не читается");
        repo.MarkAnalysisFailed(tagged.Id, "не должно записаться");  // уже проанализирован
        Assert.Equal(0, repo.CountNeedingAnalysis());
        Assert.Equal((2, 1, 3), repo.AnalysisCounts());
        Assert.Null(repo.AllTracks().Single(t => t.Id == tagged.Id).AnalysisError);

        repo.ResetAnalysis([tagged.Id, untagged[1].Id]);
        Assert.Equal(2, repo.CountNeedingAnalysis());
        // После сброса результаты остаются видны до нового анализа (как на Mac).
        Assert.Equal(127.98, repo.AllTracks().Single(t => t.Id == tagged.Id).AnalyzedBpm);
    }

    [Fact]
    public void RescanKeepsAnalysisUnlessFileChanged()
    {
        var (db, repo) = Import("tone.flac");
        using var _ = db;
        var id = repo.AllTracks().Single().Id;
        repo.SaveAnalysis(id, new AnalysisValues(120, "C", 0.1, 0, 1, -10, null, 120));
        new LibraryImporter(db).Scan();
        var same = repo.AllTracks().Single();
        Assert.True(same.IsAnalyzed);
        Assert.Equal(120, same.Bpm);

        // Файл изменился — анализ заново; темп, заполненный анализом, не стирается пустым тегом.
        File.SetLastWriteTimeUtc(same.FilePath, DateTime.UtcNow.AddMinutes(1));
        new LibraryImporter(db).Scan();
        var changed = repo.AllTracks().Single();
        Assert.False(changed.IsAnalyzed);
        Assert.Equal(120, changed.Bpm);
        Assert.Equal(1, repo.CountNeedingAnalysis());
    }
}

using System.Text;
using Donskikh.Core.Database;
using Donskikh.Core.Library;

namespace Donskikh.Core.Tests;

/// <summary>Папки и файлы с «й» и «ё», скопированные с Mac: имя записано двумя знаками (отчёт 9fd09f, 0.19.4).</summary>
public sealed class MacFolderNamesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "donskikh-mac-names-" + Guid.NewGuid().ToString("N"));
    private static readonly string Mac = "НОВЫЙ ГОД 2027".Normalize(NormalizationForm.FormD);
    private static readonly string MacFile = "Ёлочка — мой хит.mp3".Normalize(NormalizationForm.FormD);

    public MacFolderNamesTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, Mac, "Готовые миксы"));
        File.Copy(Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures"), "*.mp3").First(),
            Path.Combine(_dir, Mac, "Готовые миксы", MacFile));
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private LibraryDatabase Db() => new(Path.Combine(_dir, "lib.sqlite"));

    [Fact]
    public void StoredPathsKeepTheSpellingOfTheDisk()
    {
        using var db = Db();
        var root = Path.Combine(_dir, Mac);
        var result = new LibraryImporter(db).ImportFolder(root);
        Assert.Equal(1, result.Added);
        Assert.False(result.Unavailable);
        var repo = new LibraryRepository(db);
        Assert.Equal(root, repo.Folders().Single().Path, StringComparer.Ordinal);
        Assert.Equal(Path.Combine(root, "Готовые миксы", MacFile), repo.AllTracks().Single().FilePath, StringComparer.Ordinal);
        Assert.Equal(0, new LibraryImporter(db).ImportFolder(root).Added);
    }

    [Fact]
    public void SubfolderTreeAndRelativePathsDoNotDependOnSpelling()
    {
        var file = Path.Combine(_dir, Mac, "Готовые миксы", MacFile);
        var composed = Path.Combine(_dir, Mac.Normalize(NormalizationForm.FormC));
        var node = Assert.Single(FolderNode.Tree(1, composed, [file]));
        Assert.Equal("Готовые миксы", node.Name);
        Assert.Equal("Готовые миксы/" + MacFile, Playlists.PortablePlaylist.Relative(file, composed), StringComparer.Ordinal);
        Assert.Null(FolderPath.Rest(composed, Path.Combine(_dir, Mac + " 2", MacFile)));
    }

    [Fact]
    public void RelocationKeepsTheSpellingInsideTheFolder()
    {
        using var db = Db();
        new LibraryImporter(db).ImportFolder(Path.Combine(_dir, Mac));
        var repo = new LibraryRepository(db);
        Assert.Equal(1, repo.RelocateFolder(repo.Folders().Single().Id, Path.Combine(_dir, "Другое")));
        Assert.Equal(Path.Combine(_dir, "Другое", "Готовые миксы", MacFile), repo.AllTracks().Single().FilePath, StringComparer.Ordinal);
    }

    [Fact]
    public void MissingFolderIsReportedAsUnavailable()
    {
        using var db = Db();
        Assert.True(new LibraryImporter(db).ImportFolder(Path.Combine(_dir, "нет такой")).Unavailable);
    }

    /// <summary>Медиатека с Mac: в базе имя одним знаком, на диске — двумя. Запись та же — с оценкой и плейлистами.</summary>
    [Theory]
    [InlineData(10, 100)]   // файл тот же
    [InlineData(10, 900)]   // другая дата — запись та же, теги перечитать
    [InlineData(99, 900)]
    public void SameFileInAnotherSpellingKeepsItsRecord(long size, double date)
    {
        var nfc = "/m/Новый/й.mp3";
        var nfd = nfc.Normalize(NormalizationForm.FormD);
        var plan = LibrarySyncPlanner.Plan([new StoredFile(7, nfc, 1, 10, 100, false)], [new DiskFile(nfd, 1, size, date)]);
        var move = Assert.Single(plan.Moved);
        Assert.Equal((7L, nfd), (move.TrackId, move.NewPath));
        Assert.Empty(plan.Missing);
        Assert.Equal(size == 10 && date == 100 ? 0 : 1, plan.ToRead.Count);
    }

    [Fact]
    public void RemovedByHandStaysRemovedInAnotherSpelling()
    {
        using var db = Db();
        var root = Path.Combine(_dir, Mac);
        new LibraryImporter(db).ImportFolder(root);
        using (var cmd = db.Connection.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM tracks; INSERT INTO hidden_tracks (path, hidden_at) VALUES ($p, 1)";
            cmd.Parameters.AddWithValue("$p", Path.Combine(root, "Готовые миксы", MacFile).Normalize(NormalizationForm.FormC));
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(0, new LibraryImporter(db).Scan().Added);
        Assert.Empty(new LibraryRepository(db).AllTracks());
    }

    /// <summary>Две записи одного файла (имя меняли регистром) не мешают перенести папку (ревью W13).</summary>
    [Fact]
    public void TwinRecordsInsideTheFolderMoveTogether()
    {
        using var db = Db();
        var repo = new LibraryRepository(db);
        var folder = repo.AddFolder("/старое");
        foreach (var name in new[] { "Song.mp3", "song.mp3" })
            repo.UpsertTrack(new Models.Track { FilePath = "/старое/" + name, FolderId = folder, Title = name, Format = "MP3", DateAdded = 1 });
        Assert.Equal(2, repo.RelocateFolder(folder, "/новое"));
        // Путь хранится полным (на Windows — с буквой диска), как его записывает перенос папки.
        var root = FolderPath.Stored(Path.GetFullPath("/новое"));
        Assert.Equal([Path.Combine(root, "Song.mp3"), Path.Combine(root, "song.mp3")], repo.AllTracks().Select(t => t.FilePath).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ScanTellsTheWindowThatAFolderCameBack()
    {
        using var db = Db();
        var music = Path.Combine(_dir, "usb");
        Directory.CreateDirectory(music);
        new LibraryImporter(db).ImportFolder(music);
        Directory.Delete(music);
        Assert.True(new LibraryImporter(db).Scan().FoldersChanged);
        Assert.False(new LibraryImporter(db).Scan().FoldersChanged);
        Directory.CreateDirectory(music);
        Assert.True(new LibraryImporter(db).Scan().FoldersChanged);
    }
}

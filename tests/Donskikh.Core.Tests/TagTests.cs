using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Tags;

namespace Donskikh.Core.Tests;

public sealed class TagTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-tags-").FullName;
    private string Copy(string fixture)
    {
        var target = Path.Combine(_dir, fixture);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), target, true);
        return target;
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Theory]
    [InlineData("tone.mp3")]
    [InlineData("tone.flac")]
    [InlineData("tone-aac.m4a")]
    [InlineData("tone-alac.m4a")]
    [InlineData("tone.aiff")]
    [InlineData("tone.wav")]
    public void WritesTagsAndReadsThemBack(string fixture)
    {
        var path = Copy(fixture);
        var before = MetadataReader.Read(path, null, 0);
        var edit = new TagEdit();
        edit.Values[TagField.Title] = "Звезда по имени Солнце";
        edit.Values[TagField.Artist] = "Кино";
        edit.Values[TagField.Bpm] = "124";
        edit.Values[TagField.Key] = "Am";
        edit.Values[TagField.Year] = "1989";
        edit.Values[TagField.Comment] = "Ёлка — тест";
        TagWriter.Write(path, edit);
        var after = MetadataReader.Read(path, null, 0);
        Assert.Equal("Звезда по имени Солнце", after.Title);
        Assert.Equal("Кино", after.Artist);
        Assert.Equal(124, after.Bpm);
        Assert.Equal("8A", after.CamelotKey);
        Assert.Equal(1989, after.Year);
        Assert.Equal("Ёлка — тест", after.Comment);
        Assert.Equal(before.Album, after.Album);              // нетронутое поле не изменилось
        Assert.Equal(before.Duration, after.Duration, 2);      // звук цел
        Assert.Empty(Directory.GetFiles(_dir, ".donskikh-*")); // временной копии не осталось

        var clear = new TagEdit();
        clear.Values[TagField.Comment] = "";
        TagWriter.Write(path, clear);
        Assert.Null(MetadataReader.Read(path, null, 0).Comment);
    }

    [Fact]
    public void ArtworkIsSetAndRemoved()
    {
        var path = Copy("tone.mp3");
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9];
        TagWriter.Write(path, new TagEdit { Artwork = jpeg });
        Assert.Equal(jpeg, ArtworkReader.Read(path));
        TagWriter.Write(path, new TagEdit { Artwork = [] });
        Assert.Null(ArtworkReader.Read(path));
    }

    [Fact]
    public void BadValueLeavesFileUntouched()
    {
        var path = Copy("tone.flac");
        var bytes = File.ReadAllBytes(path);
        var edit = new TagEdit();
        edit.Values[TagField.Title] = "Новое";
        edit.Values[TagField.Year] = "в прошлом году";
        Assert.Throws<FormatException>(() => TagWriter.Write(path, edit));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_dir, ".donskikh-*"));
    }

    [Fact]
    public void EditingUpdatesLibraryKeepsFavoritesAndCueGoesToLibraryOnly()
    {
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        Copy("tone.mp3");
        Copy("tone.flac");
        new LibraryImporter(db).ImportFolder(_dir);
        var tracks = repo.AllTracks();
        repo.SetFavorite([tracks[0].Id], true);
        var edit = new TagEdit();
        edit.Values[TagField.Genre] = "House";
        var r = TagEditing.Apply(repo, repo.AllTracks(), edit);
        Assert.Equal(2, r.WrittenToFiles);
        Assert.Empty(r.Errors);
        var after = repo.AllTracks();
        Assert.All(after, t => Assert.Equal("House", t.Genre));
        Assert.True(after.Single(t => t.Id == tracks[0].Id).IsFavorite); // избранное на месте
        Assert.Equal(2, after.Count);                                      // не дубли

        // Только в медиатеке: трек, файл которого не пишется (здесь — подменяем путь на виртуальный CUE).
        repo.UpsertTrack(after[0] with { Id = 0, FilePath = after[0].FilePath + "#cue01", MediaPath = after[0].FilePath, CuePath = "/x.cue", CueStart = 0 });
        var cue = repo.AllTracks().Single(t => t.IsCueTrack);
        var only = new TagEdit();
        only.Values[TagField.Title] = "Трек из образа";
        only.Values[TagField.Key] = "C";
        Assert.Equal(1, TagEditing.Apply(repo, [cue], only).LibraryOnly);
        var updated = repo.AllTracks().Single(t => t.IsCueTrack);
        Assert.Equal("Трек из образа", updated.Title);
        Assert.Equal("8B", updated.CamelotKey);
    }
}

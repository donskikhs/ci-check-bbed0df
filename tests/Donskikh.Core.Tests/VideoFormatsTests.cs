using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;
using Donskikh.Core.Tags;

namespace Donskikh.Core.Tests;

/// <summary>Видео ради звука в медиатеке: .ts и .mts бывают и исходниками TypeScript.</summary>
public sealed class VideoFormatsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-ts-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private string Copy(string fixture, string name)
    {
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), path);
        return path;
    }

    [Fact]
    public void TypeScriptSourcesAreNotTracks()
    {
        var code = Path.Combine(_dir, "index.ts");
        File.WriteAllText(code, string.Concat(Enumerable.Repeat("export const G = 'GGGG';\n", 400)));
        File.WriteAllText(Path.Combine(_dir, "пустой.mts"), "");
        // Запись эфира начинается с середины пакета.
        var cut = Path.Combine(_dir, "эфир.ts");
        File.WriteAllBytes(cut, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "video", "aac.ts"))[100..]);
        Copy("video/ac3.mts", "камера.mts");
        Copy("video/ac3.m2ts", "диск.M2TS");
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var importer = new LibraryImporter(db);
        importer.ImportFolder(_dir);
        Assert.Empty(importer.ImportFiles([code]));
        var tracks = new LibraryRepository(db).AllTracks();
        Assert.Equal(["диск.M2TS", "камера.mts", "эфир.ts"], tracks.Select(t => Path.GetFileName(t.FilePath)).Order(StringComparer.Ordinal));
        Assert.All(tracks, t => Assert.Equal("TS", t.Format));
    }

    /// <summary>W10 №16: размер пакета, начало не с синхробайта, мусор впереди и обрыв записи — не повод счесть видео исходником.</summary>
    [Theory]
    [InlineData(188, 0, 40, 0)]
    [InlineData(192, 0, 40, 0)]
    [InlineData(204, 0, 40, 0)]
    [InlineData(204, 77, 40, 0)]
    [InlineData(188, 0, 40, 1500)]
    [InlineData(204, 0, 2, 0)]
    [InlineData(188, 0, 1, 0)]
    public void TransportStreamIsRecognisedWithAnyPackets(int packet, int cut, int count, int junk)
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "video", "aac.ts"));
        var data = new List<byte>(Enumerable.Repeat((byte)1, junk));
        for (var i = 0; i < Math.Min(count, source.Length / 188); i++)
        {
            data.AddRange(source.AsSpan(i * 188, 188));
            data.AddRange(new byte[packet - 188]);
        }
        var path = Path.Combine(_dir, "эфир.ts");
        File.WriteAllBytes(path, [.. data.Skip(cut)]);
        Assert.False(AudioFormats.IsTypeScriptSource(path));
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        Assert.Single(new LibraryImporter(db).ImportFiles([path]));
        Assert.Equal(1, new LibraryImporter(db).ImportFolder(_dir).Found);
    }

    [Fact]
    public void TextIsTypeScriptInAnyEncoding()
    {
        // «G» через каждые 204 знака — не синхробайты.
        var code = string.Concat(Enumerable.Repeat("G" + new string('x', 202) + "\n", 30)) + "// пояснение\r\n\t";
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var path = Path.Combine(_dir, "index.ts");
        foreach (var encoding in new[] { new System.Text.UTF8Encoding(true), System.Text.Encoding.Unicode, System.Text.Encoding.BigEndianUnicode, System.Text.Encoding.GetEncoding(1251) })
        {
            File.WriteAllText(path, code, encoding);
            Assert.True(AudioFormats.IsTypeScriptSource(path), encoding.WebName);
        }
    }

    /// <summary>Наша запись тегов — не новые метки в файле: удалённая на панели метка не возвращается.</summary>
    [Fact]
    public void EditingTagsDoesNotAskToRereadSeratoCues()
    {
        var path = Copy("tone.mp3", "a.mp3");
        SeratoTags.WriteCues(path, [new CuePoint { Slot = 0, Start = 0.1 }]);
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        new LibraryImporter(db).ImportFiles([path]);
        var track = Assert.Single(repo.AllTracks());
        var edit = new TagEdit();
        edit.Values[TagField.Genre] = "House";
        // Ещё не прочитанные метки остаются непрочитанными.
        Assert.Empty(TagEditing.Apply(repo, [track], edit).Errors);
        Assert.True(repo.NeedsSeratoImport(track.Id, File.GetLastWriteTimeUtc(path)));
        repo.MarkSeratoImported(track.Id, File.GetLastWriteTimeUtc(path));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        repo.MarkSeratoImported(track.Id, File.GetLastWriteTimeUtc(path));
        Assert.Empty(TagEditing.Apply(repo, [track], edit).Errors);
        Assert.False(repo.NeedsSeratoImport(track.Id, File.GetLastWriteTimeUtc(path)));
    }
}

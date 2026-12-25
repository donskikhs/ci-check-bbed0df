using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>ISRC (схема 026, Mac: ISRC126Tests): проверка кода, теги всех форматов, CUE, хранение, дочитывание; плейлист из найденного.</summary>
public sealed class IsrcTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-isrc-").FullName;

    public void Dispose()
    {
        foreach (var db in _open) db.Dispose(); // Windows не удалит открытый файл
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
    private string Copy(string name) { var to = Path.Combine(_dir, Path.GetFileName(name)); File.Copy(Fixture(name), to); return to; }

    private readonly List<LibraryDatabase> _open = [];
    private LibraryRepository Repo()
    {
        _open.Add(new LibraryDatabase(Path.Combine(_dir, "library.sqlite")));
        return new(_open[^1]);
    }

    /// <summary>Строка, какой её записала версия до 0.19.5: код в файле есть, в базе нет.</summary>
    private static long AddOld(LibraryRepository repo, Track track)
    {
        repo.UpsertTrack(track with { Isrc = null });
        return repo.TrackIdByPath(track.FilePath)!.Value;
    }

    [Theory]
    [InlineData("USRC17607839", "USRC17607839")]
    [InlineData("us-rc1-76-07839", "USRC17607839")]
    [InlineData("  GB-AAA-24-00001 \n", "GBAAA2400001")]
    [InlineData("RU0A12400123", "RU0A12400123")]
    [InlineData("bad; GBAAA2400001", "GBAAA2400001")]
    [InlineData("GBAAA2400001/USRC17607839", "GBAAA2400001")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("USRC1760783", null)]
    [InlineData("USRC176078390", null)]
    [InlineData("1SRC17607839", null)]
    [InlineData("USRC1A607839", null)]
    [InlineData("US RC 17 60 7839", null)]
    [InlineData("ÜSRC17607839", null)]
    [InlineData("ＵＳRC17607839", null)]
    public void NormalizesLikeMac(string? raw, string? expected) => Assert.Equal(expected, Isrc.Normalize(raw));

    // Файлы .mp3/.flac/.ogg/.opus/.m4a — из Mac-версии, .wma — ffmpeg: коды записаны не TagLib.
    [Theory]
    [InlineData("isrc/tone-isrc.mp3", "GBAAA2400001")]
    [InlineData("isrc/tone-isrc.flac", "GBAAA2400002")]
    [InlineData("isrc/tone-isrc.ogg", "GBAAA2400003")]
    [InlineData("isrc/tone-isrc.opus", "GBAAA2400004")]
    [InlineData("isrc/tone-isrc.m4a", "GBAAA2400005")]
    [InlineData("isrc/tone-isrc.wma", "GBAAA2400006")]
    [InlineData("tone.mp3", null)]
    [InlineData("tone.flac", null)]
    [InlineData("tone-aac.m4a", null)]
    [InlineData("tone.wav", null)]
    public void ReadsTagOfEveryFormat(string file, string? expected)
    {
        Assert.Equal(expected, MetadataReader.Read(Fixture(file), null, 0).Isrc);
        Assert.Equal(expected, MetadataReader.ReadIsrc(Fixture(file)));
    }

    [Theory]
    [InlineData("tone.wav")]
    [InlineData("tone.aiff")]
    public void ReadsId3InsideWavAndAiff(string file)
    {
        var path = Copy(file);
        using (var f = TagLib.File.Create(path)) { f.GetTag(TagLib.TagTypes.Id3v2, true).ISRC = "gb-aaa-24-00007"; f.Save(); }
        Assert.Equal("GBAAA2400007", MetadataReader.Read(path, null, 0).Isrc);
    }

    [Fact]
    public void StoredAndRefreshedOnReread()
    {
        var repo = Repo();
        var track = MetadataReader.Read(Copy("isrc/tone-isrc.mp3"), null, 1);
        repo.UpsertTrack(track);
        Assert.Equal("GBAAA2400001", Assert.Single(repo.AllTracks()).Isrc);
        repo.UpsertTrack(track with { Isrc = "неверный" }); // код убрали из тегов или испортили — убирается и из медиатеки
        Assert.Null(Assert.Single(repo.AllTracks()).Isrc);
    }

    private (string Media, string Cue) Album()
    {
        var media = Copy("isrc/tone-isrc.flac"); // в тегах образа свой код — к отрезкам он не относится
        var cue = Path.Combine(_dir, "album.cue");
        File.WriteAllText(cue, """
            FILE "tone-isrc.flac" WAVE
              TRACK 01 AUDIO
                TITLE "One"
                ISRC gb-aaa-24-00021
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Two"
                INDEX 01 00:00:40
            """);
        return (media, cue);
    }

    [Fact]
    public void CueTracksUseOnlyTheirOwnCode()
    {
        var (media, cue) = Album();
        var image = MetadataReader.Read(media, null, 1);
        var tracks = CueImport.Build([cue], [media], _ => 1).Entries.Select(e => CueImport.Metadata(e, image)!).ToList();
        Assert.Equal(["GBAAA2400021", null], tracks.Select(t => t.Isrc));
        // Дочитывание у записанных раньше — тоже из листа, а не из тегов образа.
        var repo = Repo();
        var ids = tracks.Select(t => AddOld(repo, t with { FolderId = null })).ToList();
        var found = IsrcBackfill.Read(repo.AllTracks());
        Assert.Equal((ids[0], "GBAAA2400021"), (Assert.Single(found).TrackId, found[0].Isrc));
    }

    [Fact]
    public void BackfillFillsOnlyEmptyCodesOfGivenTracks()
    {
        var repo = Repo();
        var ids = new[] { "mp3", "flac", "ogg", "wma" }.Select(e => AddOld(repo, MetadataReader.Read(Copy("isrc/tone-isrc." + e), null, 1))).ToList();
        repo.SetRating([ids[0]], 4);
        var chosen = repo.TracksByIds(ids.Take(2).ToList());
        var saved = repo.SaveIsrc(IsrcBackfill.Read(chosen));
        Assert.Equal(ids.Take(2), saved.Keys.Order());
        var after = repo.AllTracks().ToDictionary(t => t.Id);
        Assert.Equal(["GBAAA2400001", "GBAAA2400002", null, null], ids.Select(i => after[i].Isrc));
        Assert.Equal(4, after[ids[0]].Rating);
        Assert.Empty(IsrcBackfill.Read(repo.TracksByIds(ids.Take(2).ToList()))); // код уже есть — файл не читается
    }

    [Fact]
    public void BackfillSkipsChangedMissingAndRescannedFiles()
    {
        var repo = Repo();
        var path = Copy("isrc/tone-isrc.mp3");
        var id = AddOld(repo, MetadataReader.Read(path, null, 1));
        var row = repo.TracksByIds([id]);
        var found = IsrcBackfill.Read(row);
        Assert.Single(found);
        // Пока читали, строку обновила проверка папок — код не пишется.
        repo.SetFileStamp(id, row[0].FileModified!.Value + 10, row[0].FileSize);
        Assert.Empty(repo.SaveIsrc(found));
        repo.SetFileStamp(id, row[0].FileModified!.Value, row[0].FileSize);
        // Файл изменился после записи строки.
        using (var f = File.Open(path, FileMode.Append)) f.Write(new byte[16]);
        Assert.Empty(IsrcBackfill.Read(row));
        File.Delete(path);
        Assert.Empty(IsrcBackfill.Read(row));
        Assert.Null(repo.TracksByIds([id])[0].Isrc);
        // Сетевой файл не из папки медиатеки сам не открывается.
        Assert.Empty(IsrcBackfill.Read([row[0] with { FilePath = @"\\server\share\a.mp3" }]));
    }

    [Fact]
    public void FilledPlaylistIsAllOrNothing()
    {
        var repo = Repo();
        var ids = new[] { "mp3", "flac" }.Select(e => AddOld(repo, MetadataReader.Read(Copy("isrc/tone-isrc." + e), null, 1))).ToList();
        Assert.Null(repo.CreateFilledPlaylist("Пусто", [9999]));
        Assert.Empty(repo.Playlists());
        var made = repo.CreateFilledPlaylist(" Сет ", [ids[1], 9999, ids[0]])!;
        Assert.Equal((2, 1, "Сет"), (made.Added, made.Skipped, Assert.Single(repo.Playlists()).Name));
        Assert.Equal([ids[1], ids[0]], repo.PlaylistOwnTrackIds(made.Id));
    }
}

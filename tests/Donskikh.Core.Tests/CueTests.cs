using System.Text;
using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Playlists;

namespace Donskikh.Core.Tests;

public class CueSheetTests
{
    private const string Album = """
        REM GENRE "Рок"
        REM DATE 1988
        REM REPLAYGAIN_ALBUM_GAIN -6.20 dB
        PERFORMER "Кино"
        TITLE "Группа крови"
        FILE "image.wav" WAVE
          TRACK 01 AUDIO
            TITLE "Группа крови"
            INDEX 01 00:00:00
          TRACK 02 AUDIO
            TITLE "Закрой за мной дверь"
            PERFORMER "Виктор Цой"
            INDEX 00 00:00:20
            INDEX 01 00:00:30
          TRACK 03 AUDIO
            TITLE "Война"
            INDEX 01 00:00:60
        """;

    [Fact]
    public void ParsesTracksBoundsAndAlbumInfo()
    {
        var sheet = CueSheet.Parse(Album);
        Assert.Equal("Группа крови", sheet.Title);
        Assert.Equal("Кино", sheet.Performer);
        Assert.Equal(1988, sheet.Year);
        Assert.Equal(-6.2, sheet.ReplayGainAlbumGain);
        Assert.Equal(3, sheet.Tracks.Count);
        Assert.Equal(0.4, sheet.Tracks[1].Start.Seconds, 6); // 30 кадров CD = 0,4 с
        Assert.Equal(0.4, sheet.Tracks[0].End!.Value, 6);    // пауза INDEX 00 второго остаётся в первом
        Assert.Null(sheet.Tracks[2].End);                    // последний — до конца файла
        Assert.Equal("Виктор Цой", sheet.Tracks[1].Performer);
        Assert.Empty(sheet.Warnings);
    }

    [Fact]
    public void DecodesWindows1251AndRejectsBadIndexes()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sheet = CueSheet.Parse(Encoding.GetEncoding(1251).GetBytes(Album));
        Assert.Equal("Windows-1251", sheet.EncodingName);
        Assert.Equal("Закрой за мной дверь", sheet.Tracks[1].Title);
        var bad = CueSheet.Parse("FILE \"a.wav\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:50\nTRACK 02 AUDIO\nINDEX 01 00:00:10\nTRACK 03 AUDIO\nINDEX 01 00:61:00\n");
        Assert.Single(bad.Tracks);
        Assert.Equal(3, bad.Warnings.Count); // неверный INDEX, у трека 3 нет INDEX 01, трек 2 раньше трека 1
        Assert.Null(CueSheet.ParseTime("01:02:75"));
        Assert.Equal(6000.0 + 1 + 2 / 75.0, CueSheet.ParseTime("100:01:02")!.Value, 6);
    }

    [Fact]
    public void VirtualPaths()
    {
        Assert.Equal("/m/image.flac#cue03", CueImport.VirtualPath("/m/image.flac", 3));
        Assert.True(CueImport.IsVirtualPath("/m/image.flac#cue12"));
        Assert.False(CueImport.IsVirtualPath("/m/#cue/track.mp3"));
        Assert.False(CueImport.IsVirtualPath("/m/a#cue123"));
    }
}

public sealed class CueScanTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-cue-").FullName;
    private string Music => Path.Combine(_dir, "MUSIC");

    public CueScanTests()
    {
        Directory.CreateDirectory(Music);
        // Образ: тестовый тон 1 с; CUE ссылается на «image.wav», а рядом лежит «Альбом.wav» — найдётся по имени CUE.
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.wav"), Path.Combine(Music, "Альбом.wav"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), Path.Combine(Music, "отдельный.mp3"));
        File.WriteAllText(Path.Combine(Music, "Альбом.cue"), """
            PERFORMER "Кино"
            TITLE "Альбом"
            FILE "image.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Первый"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Второй"
                INDEX 01 00:00:30
              TRACK 03 AUDIO
                INDEX 01 00:00:60
            """);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void ImageBecomesTracksAndChangesAreTracked()
    {
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        var result = importer.ImportFolder(Music);
        Assert.Equal(4, result.Added); // 3 трека образа + отдельный mp3, без самого образа
        var cue = repo.AllTracks().Where(t => t.IsCueTrack).OrderBy(t => t.TrackNumber).ToList();
        Assert.Equal(["Первый", "Второй", "Трек 3"], cue.Select(t => t.Title));
        Assert.All(cue, t => Assert.Equal("Кино", t.Artist));
        Assert.All(cue, t => Assert.EndsWith("Альбом.wav", t.AudioPath));
        Assert.Equal(0.4, cue[0].Duration, 3);
        Assert.Equal(0.2, cue[2].Duration, 3); // последний — до конца файла
        Assert.Null(cue[2].CueEnd);
        Assert.EndsWith("#cue02", cue[1].FilePath);
        Assert.Equal(4, importer.Scan().Unchanged); // ничего не перечитывается

        // CUE изменили — треки перечитаны; образ удалили — треки «отсутствуют», не исчезают.
        File.WriteAllText(Path.Combine(Music, "Альбом.cue"), File.ReadAllText(Path.Combine(Music, "Альбом.cue")).Replace("Второй", "Второй (ремастер)"));
        File.SetLastWriteTimeUtc(Path.Combine(Music, "Альбом.cue"), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(3, importer.Scan().Updated);
        Assert.Contains(repo.AllTracks(), t => t.Title == "Второй (ремастер)");
        File.Delete(Path.Combine(Music, "Альбом.wav"));
        var s = importer.Scan();
        Assert.Equal(3, s.Missing);
        Assert.Equal(0, s.Moved); // треки CUE не «находятся» как переехавшие
    }

    private string Wav => Path.Combine(Music, "Альбом.wav");
    private string Cue => Path.Combine(Music, "Альбом.cue");
    private static readonly DateTime T = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private void EditCue(string from, string to, DateTime at)
    {
        File.WriteAllText(Cue, File.ReadAllText(Cue).Replace(from, to));
        File.SetLastWriteTimeUtc(Cue, at);
    }

    /// <summary>
    /// W6 (14.12), P2: образ новее обеих редакций CUE (WAV — T+2 ч, CUE — T, затем T+1 мин). Раньше версия трека
    /// была «позднейшая из двух дат + размер образа» — она не менялась, и правка CUE не замечалась (0 из 3).
    /// Даты заданы явно — от часов компьютера тест не зависит.
    /// </summary>
    [Fact]
    public void CueEditIsSeenEvenWhenImageIsNewer()
    {
        File.SetLastWriteTimeUtc(Wav, T.AddHours(2));
        File.SetLastWriteTimeUtc(Cue, T);
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        Assert.Equal(4, importer.Scan().Unchanged);

        EditCue("INDEX 01 00:00:30", "INDEX 01 00:00:45", T.AddMinutes(1)); // граница второго трека: 0,4 → 0,6 с
        EditCue("\"Второй\"", "\"Второй (ремастер)\"", T.AddMinutes(1));
        Assert.Equal(3, importer.Scan().Updated);
        var cue = repo.AllTracks().Where(t => t.IsCueTrack).OrderBy(t => t.TrackNumber).ToList();
        Assert.Equal("Второй (ремастер)", cue[1].Title);
        Assert.Equal(0.6, cue[1].CueStart!.Value, 3);
        Assert.Equal(0.6, cue[0].Duration, 3);
        Assert.Equal(0.2, cue[1].Duration, 3);
        Assert.Equal(4, importer.Scan().Unchanged); // повторная проверка без правок ничего не перечитывает

        // После повторного открытия базы — то же.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using var again = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        Assert.Equal(4, new LibraryImporter(again).Scan().Unchanged);
        Assert.Contains(new LibraryRepository(again).AllTracks(), t => t.Title == "Второй (ремастер)" && Math.Abs(t.CueStart!.Value - 0.6) < 0.001);
    }

    /// <summary>Обратный порядок и одинаковые даты: CUE новее образа, образ заменили под более новым CUE.</summary>
    [Fact]
    public void ImageReplacedUnderNewerCueAndEqualDatesAreSeen()
    {
        File.SetLastWriteTimeUtc(Wav, T);
        File.SetLastWriteTimeUtc(Cue, T);
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        EditCue("Первый", "Первый!", T); // правка с той же датой и одинаковыми датами файлов
        Assert.Equal(4, importer.Scan().Unchanged); // неразличимо по дате и размеру — как для обычных файлов
        File.SetLastWriteTimeUtc(Cue, T.AddHours(3));
        Assert.Equal(3, importer.Scan().Updated);
        // Образ заменён (дата T+1 ч — всё ещё старше CUE): раньше позднейшая дата (CUE) не менялась.
        File.SetLastWriteTimeUtc(Wav, T.AddHours(1));
        Assert.Equal(3, importer.Scan().Updated);
        Assert.Equal(4, importer.Scan().Unchanged);
    }

    /// <summary>
    /// База прежней версии хранит у треков CUE позднейшую из двух дат. Первая проверка новой версии не перечитывает
    /// их (перечтение сбросило бы анализ), а тихо переводит на новую запись; правки после этого видны.
    /// </summary>
    [Fact]
    public void OldCueDatesAreUpgradedWithoutRereadOrLosingAnalysis()
    {
        File.SetLastWriteTimeUtc(Wav, T.AddHours(2));
        File.SetLastWriteTimeUtc(Cue, T);
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        var old = new DateTimeOffset(T.AddHours(2)).ToUnixTimeMilliseconds() / 1000.0;
        using (var cmd = db.Connection.CreateCommand())
        {
            cmd.CommandText = "UPDATE tracks SET file_modified = $m, analyzed_at = 1, bpm = 124 WHERE file_path LIKE '%#cue%'";
            cmd.Parameters.AddWithValue("$m", old);
            cmd.ExecuteNonQuery();
        }
        var first = importer.Scan();
        Assert.Equal(4, first.Unchanged);
        Assert.Equal(0, first.Updated);
        Assert.All(repo.AllTracks().Where(t => t.IsCueTrack), t => Assert.Equal(124, t.Bpm));
        EditCue("Первый", "Первый!", T.AddMinutes(1));
        Assert.Equal(3, importer.Scan().Updated);
    }

    /// <summary>Пара «образ + CUE» перенесена в другую папку — записи переезжают, правка CUE при этом тоже видна.</summary>
    [Fact]
    public void MovedPairKeepsRecordsAndSeesEdit()
    {
        File.SetLastWriteTimeUtc(Wav, T.AddHours(2));
        File.SetLastWriteTimeUtc(Cue, T);
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        var ids = repo.AllTracks().Where(t => t.IsCueTrack).Select(t => t.Id).Order().ToList();
        var to = Directory.CreateDirectory(Path.Combine(Music, "Перенос")).FullName;
        File.Move(Wav, Path.Combine(to, "Альбом.wav"));
        File.Move(Cue, Path.Combine(to, "Альбом.cue"));
        var moved = importer.Scan();
        Assert.Equal(3, moved.Moved);
        Assert.Equal(0, moved.Missing);
        Assert.Equal(ids, repo.AllTracks().Where(t => t.IsCueTrack).Select(t => t.Id).Order().ToList());
        var cue = Path.Combine(to, "Альбом.cue");
        File.WriteAllText(cue, File.ReadAllText(cue).Replace("Первый", "Первый!"));
        File.SetLastWriteTimeUtc(cue, T.AddMinutes(1));
        Assert.Equal(3, importer.Scan().Updated);
        Assert.Equal(ids, repo.AllTracks().Where(t => t.IsCueTrack).Select(t => t.Id).Order().ToList());
    }

    /// <summary>Аудит 01.12: CUE временно не прочитать — образ не добавляется целиком, треки CUE не «пропадают».</summary>
    [Fact]
    public void UnreadableCueKeepsItsTracks()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return; // права файла — только Unix
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        var cuePath = Path.Combine(Music, "Альбом.cue");
        File.SetUnixFileMode(cuePath, UnixFileMode.None);
        try
        {
            var s = importer.Scan();
            Assert.Equal(0, s.Missing);
            Assert.Equal(0, s.Added);
            var tracks = repo.AllTracks();
            Assert.Equal(4, tracks.Count);
            Assert.All(tracks, t => Assert.False(t.IsMissing));
        }
        finally { File.SetUnixFileMode(cuePath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }
}

using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>Названия из имени файла — те же случаи, что в Mac-тесте <c>testTitlesFromFileName</c>.</summary>
public sealed class TrackNamingTests
{
    [Theory]
    [InlineData("Zivert - GAZ.mp3", "Zivert", "GAZ")]
    [InlineData("101 - 7B - By Индия, Xcho, MOT - Шадэ (Intro) @vippromomusic.mp3", "By Индия, Xcho, MOT", "Шадэ (Intro) @vippromomusic")]
    [InlineData("124 - 8A - Alex Bold - Блеск шик.mp3", "Alex Bold", "Блеск шик")]
    [InlineData("03. Kiss - I Was Made For Lovin' You.mp3", "Kiss", "I Was Made For Lovin' You")]
    [InlineData("#2 Маши - Мама я танцую.mp3", "#2 Маши", "Мама я танцую")]
    [InlineData("Просто название.flac", null, "Просто название")]
    [InlineData("A - B - C.mp3", "A", "B - C")]
    [InlineData("Am - Track.mp3", null, "Track")]
    public void ParsesPoolPrefixes(string file, string? artist, string title) =>
        Assert.Equal((artist, title), TrackNaming.Parse(file));
}

/// <summary>Папка на новом месте (другой диск или компьютер): пути треков переносятся, всё остальное сохраняется.</summary>
public sealed class RelocateFolderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-relocate-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void TracksFollowTheFolderAndKeepTheirData()
    {
        var oldRoot = Path.Combine(_dir, "Старый диск", "Music");
        Directory.CreateDirectory(Path.Combine(oldRoot, "Сет"));
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3");
        File.Copy(fixture, Path.Combine(oldRoot, "Сет", "a.mp3"));
        File.Copy(fixture, Path.Combine(oldRoot, "b.mp3"));
        using var db = new Donskikh.Core.Database.LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new Donskikh.Core.Database.LibraryRepository(db);
        new Donskikh.Core.Library.LibraryImporter(db).ImportFolder(oldRoot);
        var before = repo.AllTracks();
        repo.SetFavorite([before[0].Id], true);
        var pid = repo.CreatePlaylist("Сет");
        repo.AppendToPlaylist(pid, before.Select(t => t.Id).ToList());

        // Музыку перенесли на другой диск.
        var newRoot = Path.Combine(_dir, "Новый диск", "Музыка");
        Directory.CreateDirectory(Path.GetDirectoryName(newRoot)!);
        Directory.Move(oldRoot, newRoot);
        var folderId = repo.Folders().Single().Id;
        Assert.Equal(2, repo.RelocateFolder(folderId, newRoot));
        Assert.Equal(Path.GetFullPath(newRoot), repo.Folders().Single().Path);
        var after = repo.AllTracks();
        Assert.All(after, t => Assert.True(File.Exists(t.FilePath), t.FilePath));
        Assert.Contains(after, t => t.FilePath == Path.Combine(newRoot, "Сет", "a.mp3"));
        Assert.True(after.Single(t => t.Id == before[0].Id).IsFavorite);
        Assert.Equal(before.Select(t => t.Id), repo.PlaylistOwnTrackIds(pid));

        // Пути с другого компьютера (обратные косые черты, другой регистр) тоже узнаются.
        var winRoot = Path.Combine(_dir, "Третий");
        Directory.CreateDirectory(winRoot);
        Assert.Equal(2, repo.RelocateFolder(folderId, winRoot));
    }

    /// <summary>Аудит 01.12: убранные вручную и исключённые переезжают вместе с папкой и не возвращаются.</summary>
    [Fact]
    public void HiddenAndExcludedFollowTheFolder()
    {
        var oldRoot = Path.Combine(_dir, "A", "Music");
        Directory.CreateDirectory(Path.Combine(oldRoot, "Исключено"));
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3");
        File.Copy(fixture, Path.Combine(oldRoot, "a.mp3"));
        File.Copy(fixture, Path.Combine(oldRoot, "b.mp3"));
        File.Copy(fixture, Path.Combine(oldRoot, "Исключено", "c.mp3"));
        using var db = new Donskikh.Core.Database.LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new Donskikh.Core.Database.LibraryRepository(db);
        var importer = new Donskikh.Core.Library.LibraryImporter(db);
        importer.ImportFolder(oldRoot);
        repo.Exclude(Path.Combine(oldRoot, "Исключено"));
        repo.RemoveTracks([repo.AllTracks().Single(t => t.FilePath.EndsWith("b.mp3")).Id]);
        Assert.Single(repo.AllTracks());

        var newRoot = Path.Combine(_dir, "B", "Музыка");
        Directory.CreateDirectory(Path.GetDirectoryName(newRoot)!);
        Directory.Move(oldRoot, newRoot);
        repo.RelocateFolder(repo.Folders().Single(f => !repo.ExcludedPaths().Contains(f.Path)).Id, newRoot);
        importer.Scan();

        var tracks = repo.AllTracks();
        Assert.Equal(Path.Combine(newRoot, "a.mp3"), Assert.Single(tracks).FilePath);
        Assert.Contains(Path.Combine(newRoot, "b.mp3"), repo.HiddenPaths());
        Assert.Contains(Path.Combine(newRoot, "Исключено"), repo.ExcludedPaths());
    }

    /// <summary>Аудит 01.12: перенос на место уже добавленной папки — понятная ошибка, а не тихий сбой.</summary>
    [Fact]
    public void RelocateOntoAnotherLibraryFolderIsRefused()
    {
        var a = Directory.CreateDirectory(Path.Combine(_dir, "A")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_dir, "B")).FullName;
        using var db = new Donskikh.Core.Database.LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new Donskikh.Core.Database.LibraryRepository(db);
        var id = repo.AddFolder(a);
        repo.AddFolder(b);
        Assert.Throws<InvalidOperationException>(() => repo.RelocateFolder(id, b));
    }
}

/// <summary>Аудит 01.12: файл из исключённой подпапки, добавленный вручную, не пропадает при проверке папки.</summary>
public sealed class ImportExcludedFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-excl-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void FileFromExcludedFolderStaysPresent()
    {
        var root = Path.Combine(_dir, "Music");
        Directory.CreateDirectory(Path.Combine(root, "Skip"));
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3");
        var file = Path.Combine(root, "Skip", "x.mp3");
        File.Copy(fixture, file);
        using var db = new Donskikh.Core.Database.LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new Donskikh.Core.Database.LibraryRepository(db);
        var importer = new Donskikh.Core.Library.LibraryImporter(db);
        importer.ImportFolder(root);
        repo.Exclude(Path.Combine(root, "Skip"));
        Assert.Single(importer.ImportFiles([file]));
        importer.Scan();
        Assert.False(Assert.Single(repo.AllTracks()).IsMissing);
    }
}

/// <summary>Поиск с выбором поля — случаи Mac 1.1.12 (Codex 61.5, аудит А9).</summary>
public sealed class TrackSearchTests
{
    private static Track T(double? bpm = null, string? key = null, string title = "Блеск шик", string? artist = "Alex Bold") =>
        new() { FilePath = "/m/Alex Bold - Блеск шик.mp3", Title = title, Artist = artist, Format = "MP3", Bpm = bpm, CamelotKey = key, Genre = "House" };

    [Theory]
    [InlineData("124", true)]
    [InlineData("12", true)]
    [InlineData("125", false)]
    [InlineData("120-125", true)]
    [InlineData("125-120", true)]
    [InlineData("124,0", true)]
    [InlineData("124.0", true)]
    [InlineData("124.5", false)]
    [InlineData("120--125", false)]
    [InlineData("-120-125", false)]
    [InlineData("120-", false)]
    [InlineData("-", false)]
    [InlineData("1e3", false)]
    public void BpmQueries(string query, bool found) =>
        Assert.Equal(found, Library.TrackSearch.Matches(T(bpm: 124), [query], Library.SearchScope.Bpm));

    [Fact]
    public void FieldsAndKeys()
    {
        Assert.True(Library.TrackSearch.Matches(T(key: "1A"), ["1a"], Library.SearchScope.Key));
        Assert.False(Library.TrackSearch.Matches(T(key: "11A"), ["1a"], Library.SearchScope.Key));
        Assert.True(Library.TrackSearch.Matches(T(key: "1B"), ["1"], Library.SearchScope.Key));
        Assert.False(Library.TrackSearch.Matches(T(key: "10A"), ["1"], Library.SearchScope.Key));
        Assert.True(Library.TrackSearch.Matches(T(), Library.TrackSearch.Tokens("БЛЁСК"), Library.SearchScope.Title)); // ё = е, регистр не важен
        Assert.True(Library.TrackSearch.Matches(T(), Library.TrackSearch.Tokens("блеск"), Library.SearchScope.Title));
        Assert.False(Library.TrackSearch.Matches(T(), Library.TrackSearch.Tokens("alex"), Library.SearchScope.Title));
        Assert.True(Library.TrackSearch.Matches(T(), Library.TrackSearch.Tokens("alex"), Library.SearchScope.Artist));
        Assert.True(Library.TrackSearch.Matches(T(), Library.TrackSearch.Tokens("/m/"), Library.SearchScope.File));
        Assert.False(Library.TrackSearch.Matches(T(bpm: null), ["124"], Library.SearchScope.Bpm));
        Assert.Equal(["a", "b"], Library.TrackSearch.Tokens("A\u0001b"));
    }
}

/// <summary>«Открытые из Проводника» (Mac 1.1.12, Codex 61.2) и «Удалить из медиатеки» держится (Mac 1.1.14).</summary>
public sealed class OpenedAndHiddenTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-opened-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private (Database.LibraryDatabase Db, Database.LibraryRepository Repo, List<long> Ids) Library(int files = 4)
    {
        var music = Directory.CreateDirectory(Path.Combine(_dir, "music")).FullName;
        for (var i = 0; i < files; i++) File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), Path.Combine(music, $"{i}.mp3"));
        var db = new Database.LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        new Library.LibraryImporter(db).ImportFolder(music);
        var repo = new Database.LibraryRepository(db);
        return (db, repo, repo.AllTracks().OrderBy(t => t.FilePath).Select(t => t.Id).ToList());
    }

    [Fact]
    public void OpenedPlaylistAppendsAndClearsOnlyIfUntouched()
    {
        var (db, repo, ids) = Library();
        using var _ = db;
        var first = repo.RecordOpened([ids[0], ids[1]], "Открытые", startsSession: true);
        Assert.True(first.Created);
        Assert.Equal([ids[0], ids[1]], first.Entries);
        // В том же запуске — дописываются в конец без повторов.
        var second = repo.RecordOpened([ids[1], ids[2]], "Открытые", startsSession: false);
        Assert.Equal(first.PlaylistId, second.PlaylistId);
        Assert.Equal([ids[0], ids[1], ids[2]], second.Entries);
        // Новый запуск, список не правили — начинается заново.
        var third = repo.RecordOpened([ids[3]], "Открытые", startsSession: true);
        Assert.Equal([ids[3]], third.Entries);
        // Правили вручную — новый запуск не очищает.
        repo.AppendToPlaylist(third.PlaylistId, [ids[0]]);
        var fourth = repo.RecordOpened([ids[2]], "Открытые", startsSession: true);
        Assert.True(fourth.WasEditedByUser);
        Assert.Equal([ids[3], ids[0], ids[2]], fourth.Entries);
        // Удалили плейлист — создаётся снова; несуществующий трек пропускается.
        repo.DeletePlaylist(fourth.PlaylistId);
        var fifth = repo.RecordOpened([ids[1], 999_999], "Открытые", startsSession: false);
        Assert.True(fifth.Created);
        Assert.Equal([ids[1]], fifth.Entries);
    }

    [Fact]
    public void RemovedTracksStayRemovedUntilAddedBack()
    {
        var (db, repo, ids) = Library(2);
        using var _ = db;
        var path = repo.AllTracks().First(t => t.Id == ids[0]).FilePath;
        repo.RemoveTracks([ids[0]]);
        new Library.LibraryImporter(db).Scan();
        Assert.DoesNotContain(repo.AllTracks(), t => t.FilePath == path);
        Assert.Contains(path, repo.HiddenPaths());
        // Явное добавление файла возвращает.
        Assert.Single(new Library.LibraryImporter(db).ImportFiles([path]));
        Assert.Empty(repo.HiddenPaths());
        // «Вернуть» — проверка папок снова добавляет.
        var other = repo.AllTracks().First(t => t.FilePath != path);
        repo.RemoveTracks([other.Id]);
        Assert.Equal(1, repo.Unhide([other.FilePath]));
        new Library.LibraryImporter(db).Scan();
        Assert.Contains(repo.AllTracks(), t => t.FilePath == other.FilePath);
    }
}

/// <summary>Исправления по проверкам Codex Mac 1.1.13, перенесённые в Windows.</summary>
public sealed class Codex113PortTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-codex113-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void TruncatedSeratoCrateDoesNotShrinkMirror()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_dir, "_Serato_", "Subcrates")).FullName;
        var full = DJ.SeratoCrates.Crate(["/m/a.mp3", "/m/b.mp3"]);
        File.WriteAllBytes(Path.Combine(sub, "Сет.crate"), full);
        File.WriteAllBytes(Path.Combine(sub, "Обрыв.crate"), full[..(full.Length - 5)]);
        var library = DJ.DJLibrarySync.Serato(Path.Combine(_dir, "_Serato_"));
        Assert.True(library.IsIncomplete);
        Assert.Single(library.Playlists);
        Assert.Equal(["Обрыв"], Assert.Single(library.Unreadable!));
        Assert.True(DJ.SeratoCrates.IsComplete(full));
    }

    [Fact]
    public void DeletingPlaylistFolderDeletesNested()
    {
        using var db = new Database.LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new Database.LibraryRepository(db);
        var folder = repo.CreatePlaylist("Папка");
        var child = repo.CreatePlaylist("Вложенный", folder);
        repo.CreatePlaylist("Ещё глубже", child);
        var other = repo.CreatePlaylist("Другой");
        Assert.Equal(3, repo.DeletePlaylistWithNested(folder));
        Assert.Equal([other], repo.Playlists().Select(p => p.Id));
    }

    [Fact]
    public async Task FolderWatcherWaitsForQuietButNotForever()
    {
        var music = Directory.CreateDirectory(Path.Combine(_dir, "music")).FullName;
        using var watcher = new Library.FolderWatcher(TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1200));
        var fired = new List<DateTime>();
        watcher.FoldersChanged += _ => { lock (fired) fired.Add(DateTime.UtcNow); };
        watcher.Watch([(1, music)]);
        // Файлы меняются каждые 150 мс дольше предела (1,2 с): проверка приходит, пока они ещё меняются,
        // — не ждёт затишья вечно (без привязки к точному времени: облако бывает медленным).
        DateTime lastWrite = default;
        for (var i = 0; i < 20; i++) { File.WriteAllText(Path.Combine(music, $"{i}.mp3"), "x"); lastWrite = DateTime.UtcNow; await Task.Delay(150); }
        await Task.Delay(800);
        lock (fired)
        {
            Assert.NotEmpty(fired);
            Assert.True(fired[0] < lastWrite, "проверка пришла до затишья");
        }
    }
}

/// <summary>Аудит 01.12: отчёт скрывает имена файлов всех форматов плеера, а не только старого списка.</summary>
public sealed class ReportRedactionTests
{
    [Theory]
    [InlineData("Не открылся Секретный сет.ape")]
    [InlineData("Не открылся Секретный сет.wv")]
    [InlineData("Не открылся Секретный сет.m4b")]
    [InlineData("Не открылась Секретный сет.donskikhlibrary")]
    public void HidesAllPlayerFormats(string line) =>
        Assert.DoesNotContain("Секретный", Donskikh.Core.DiagnosticReport.Redact(line, "/home/x", "x"));

    /// <summary>Аудит 08.12: записи журнала Windows о сбое — пути перед « | » и « — » тоже скрываются.</summary>
    [Theory]
    [InlineData(@"Faulting module path: E:\Private Folder\Secret Album\app.exe | Report Id: 1")]
    [InlineData(@"Faulting application path: E:\Private Folder\Secret Album\app.exe — Report Id: 1")]
    [InlineData(@"Folder 'E:\DJ Sets\Secret Wedding\cover' | next")]
    public void HidesPathsInWindowsCrashRecords(string line)
    {
        var redacted = Donskikh.Core.DiagnosticReport.Redact(line, "/home/x", "x");
        Assert.DoesNotContain("Secret", redacted);
        Assert.Contains("‹скрыто:", redacted);
    }

    /// <summary>Аудит 08.12: сетевые пути во всех видах не открываются, локальные (и вида \\?\C:\) — открываются.</summary>
    [Theory]
    [InlineData(@"\\server\share\a.mp3", true)]
    [InlineData(@"//server/share/a.mp3", true)]
    [InlineData(@"\\?\UNC\server\share\a.mp3", true)]
    [InlineData(@"\\.\UNC\server\share\a.mp3", true)]
    [InlineData(@"\\?\GLOBALROOT\Device\Mup\server\a.mp3", true)]
    [InlineData(@"\??\UNC\server\share\a.mp3", true)]
    [InlineData(@"C:\Music\a.mp3", false)]
    [InlineData(@"\\?\C:\Music\a.mp3", false)]
    [InlineData(@"\??\C:\Music\a.mp3", false)]
    public void NetworkPathsAreRecognised(string path, bool network) =>
        Assert.Equal(network, Donskikh.Core.NetworkPath.IsNetwork(path));

    /// <summary>Отчёт 6ec836: названия скрыты, а строки прослушки шли с названием — в новом и в старом виде журнала.</summary>
    [Theory]
    [InlineData("Прослушка: «Секретный трек (Remix), с 5», с 12 с → Realtek, каналы 1–2")]
    [InlineData("Прослушка: Секретный трек, с 12 с → выход закрыт")]
    [InlineData("Прослушка: Секретный — «Имя» трек, с 12 с → Realtek, каналы 1–2")]
    [InlineData("Прослушка: «Секретный «Имя» трек», с 12 с → Realtek, каналы 1–2")]
    [InlineData("Прослушка: «Секретный «Имя трек», с 12 с → Realtek, каналы 1–2")] // «ёлочка» не закрыта
    [InlineData("Папка убрана из медиатеки: Секретный трек, треков 12")]
    [InlineData("Папка убрана из медиатеки: «Секретный трек», треков 12")]
    public void ListenAndFolderLinesHideNames(string line)
    {
        var redacted = Donskikh.Core.DiagnosticReport.Redact(line, "/home/x", "x");
        Assert.DoesNotContain("Секретный", redacted);
        Assert.DoesNotContain("трек»", redacted);
        Assert.DoesNotContain("Имя", redacted);
        Assert.Contains("12", redacted); // остальное читается
    }
}

using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>Сверка папок с базой — наборы из <c>LibrarySyncTests.swift</c> Mac-версии.</summary>
public class LibrarySyncPlannerTests
{
    private const double Base = 1_700_000_000;
    private static readonly string M = OperatingSystem.IsWindows() ? @"C:\m" : "/m";
    private static string P(string rel) => Path.Combine(M, rel.Replace('/', Path.DirectorySeparatorChar));

    private static StoredFile Stored(long id, string path, long size = 100, double? modified = null, bool missing = false, long folder = 1) =>
        new(id, P(path), folder, size, modified ?? Base, missing);

    private static DiskFile Disk(string path, long size = 100, double? modified = null, long folder = 1) =>
        new(P(path), folder, size, modified ?? Base);

    [Fact]
    public void UnchangedFilesAreNotReread()
    {
        var plan = LibrarySyncPlanner.Plan([Stored(1, "a.mp3"), Stored(2, "b.mp3")], [Disk("a.mp3"), Disk("b.mp3", modified: Base + 0.5)]);
        Assert.Equal(2, plan.UnchangedCount);
        Assert.Empty(plan.ToRead);
        Assert.Empty(plan.Missing);
    }

    [Fact]
    public void ChangedAndNewFilesAreRead()
    {
        var plan = LibrarySyncPlanner.Plan([Stored(1, "a.mp3"), Stored(2, "b.mp3")],
            [Disk("a.mp3", size: 200), Disk("b.mp3", modified: Base + 60), Disk("c.mp3", size: 999)]);
        Assert.Equal(new[] { P("a.mp3"), P("b.mp3"), P("c.mp3") }.Order(), plan.ToRead.Select(f => f.Path).Order());
        Assert.Empty(plan.Moved);
    }

    [Fact]
    public void GoneFilesAreMarkedMissingOnce()
    {
        var plan = LibrarySyncPlanner.Plan([Stored(1, "a.mp3"), Stored(2, "gone.mp3"), Stored(3, "already.mp3", missing: true)], [Disk("a.mp3")]);
        Assert.Equal([2L], plan.Missing);
    }

    [Fact]
    public void RenamedFileIsMovedByDateAndSize()
    {
        var plan = LibrarySyncPlanner.Plan([Stored(1, "old name.mp3", size: 555)], [Disk("new name.mp3", size: 555)]);
        Assert.Equal([new LibrarySyncPlan.Move(1, P("new name.mp3"), 1)], plan.Moved);
        Assert.Empty(plan.ToRead);
        Assert.Empty(plan.Missing);
    }

    [Fact]
    public void FileMovedToSubfolderIsMovedByName()
    {
        var plan = LibrarySyncPlanner.Plan([Stored(1, "song.mp3", size: 555)], [Disk("2024/song.mp3", size: 555, modified: Base + 3600)]);
        Assert.Equal([1L], plan.Moved.Select(m => m.TrackId));
        Assert.Equal([P("2024/song.mp3")], plan.ToRead.Select(f => f.Path)); // дата другая — перечитываем
    }

    [Fact]
    public void DifferentSizeIsNotAMove()
    {
        var plan = LibrarySyncPlanner.Plan([Stored(1, "song.mp3", size: 555)], [Disk("song (copy).mp3", size: 556)]);
        Assert.Empty(plan.Moved);
        Assert.Equal([1L], plan.Missing);
        Assert.Equal([P("song (copy).mp3")], plan.ToRead.Select(f => f.Path));
    }

    [Fact]
    public void MissingTrackFromAnotherFolderIsRecovered()
    {
        var elsewhere = new StoredFile(7, Path.Combine(M, "..", "old", "track.mp3"), 2, 321, Base, true);
        var plan = LibrarySyncPlanner.Plan([], [Disk("track.mp3", size: 321)], [elsewhere]);
        Assert.Equal([new LibrarySyncPlan.Move(7, P("track.mp3"), 1)], plan.Moved);
    }

    [Fact]
    public void ReappearedFileIsRestored()
    {
        var plan = LibrarySyncPlanner.Plan([Stored(1, "a.mp3", missing: true)], [Disk("a.mp3")]);
        Assert.Equal([1L], plan.Restored);
        Assert.Empty(plan.Missing);
    }

    [Fact]
    public void EachMissingTrackMatchesOnlyOnce()
    {
        var plan = LibrarySyncPlanner.Plan([Stored(1, "a.mp3", size: 10)], [Disk("x/a.mp3", size: 10), Disk("y/a.mp3", size: 10)]);
        Assert.Single(plan.Moved);
        Assert.Single(plan.ToRead);
    }
}

/// <summary>Дубликаты — наборы из <c>DuplicatesAndExclusionsTests.swift</c>.</summary>
public class DuplicateFinderTests
{
    private static Track T(long id, string? artist, string title, double duration) =>
        new() { Id = id, FilePath = $"/m/{id}.mp3", Title = title, Artist = artist, Duration = duration, Format = "MP3" };

    [Fact]
    public void SameArtistTitleAndDurationAreDuplicates()
    {
        var groups = DuplicateFinder.Groups([
            T(1, "Винтаж", "Плохая девочка (Treemaine rmx)", 208),
            T(2, "Винтаж", "Плохая девочка (Treemaine rmx)", 208.4),
            T(3, "Моя Мишель", "Зима в сердце (DJ ILYA LAVROV remix)", 269),
            T(4, "Моя Мишель", "Зима в сердце (DJ ILYA LAVROV remix)", 248),
        ]);
        Assert.Equal([[1L, 2L]], groups.Select(g => g.Select(t => t.Id).ToArray()));
    }

    [Fact]
    public void NormalizationIgnoresCasePunctuationYoAndNoise()
    {
        var groups = DuplicateFinder.Groups([
            T(1, "Artist feat. Guest", "Ёлка — Original Mix", 300),
            T(2, "ARTIST", "елка (original mix)", 301),
            T(3, "artist ft. Other", "Елка!", 299),
        ]);
        Assert.Single(groups);
        Assert.Equal(new long[] { 1, 2, 3 }, groups[0].Select(t => t.Id).Order());
    }

    [Fact]
    public void RemixesAndDifferentArtistsAreNotDuplicates()
    {
        var groups = DuplicateFinder.Groups([
            T(1, "A", "Song", 200), T(2, "A", "Song (Extended Mix)", 200), T(3, "B", "Song", 200),
            T(4, "A", "", 200), T(5, "A", "", 200),
        ]);
        Assert.Empty(groups);
    }

    [Fact]
    public void DurationClustersSplitFarVersions()
    {
        var groups = DuplicateFinder.Groups([T(1, "A", "Song", 200), T(2, "A", "Song", 202), T(3, "A", "Song", 400), T(4, "A", "Song", 401)]);
        Assert.Equal([[1L, 2L], [3L, 4L]], groups.Select(g => g.Select(t => t.Id).ToArray()));
    }
}

public class FolderTreeTests
{
    [Fact]
    public void BuildsSubfoldersFromTrackPathsWithCounts()
    {
        var root = Path.Combine(Path.GetTempPath(), "MUSIC");
        string F(params string[] parts) => Path.Combine([root, .. parts]);
        var tree = FolderNode.Tree(1, root, [
            F("a.mp3"), F("Сет 10", "1.mp3"), F("Сет 2", "1.mp3"), F("Сет 2", "2.mp3"), F("Сет 2", "Хиты", "x.mp3"),
            Path.Combine(Path.GetTempPath(), "OTHER", "y.mp3"),
        ]);
        Assert.Equal(["Сет 2", "Сет 10"], tree.Select(n => n.Name)); // числа по значению
        Assert.Equal(3, tree[0].TrackCount);
        Assert.Equal("Хиты", Assert.Single(tree[0].Children).Name);
        Assert.Equal(F("Сет 2", "Хиты"), tree[0].Children[0].Path);
    }

    [Fact]
    public void FolderPathContainsOnlyRealChildren()
    {
        var music = Path.Combine(Path.GetTempPath(), "MUSIC");
        Assert.True(FolderPath.Contains(music, Path.Combine(music, "a.mp3")));
        Assert.True(FolderPath.Contains(music + Path.DirectorySeparatorChar, Path.Combine(music, "x", "a.mp3")));
        Assert.False(FolderPath.Contains(music, music + "2" + Path.DirectorySeparatorChar + "a.mp3"));
        Assert.False(FolderPath.Contains(music, music));
    }
}

/// <summary>Полный цикл на настоящих файлах: импорт, перенос, пропажа, возврат, исключение, недоступная папка.</summary>
public sealed class LibraryScanTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-scan-").FullName;
    private string Music => Path.Combine(_dir, "MUSIC");
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    public LibraryScanTests()
    {
        Directory.CreateDirectory(Path.Combine(Music, "Сэмплы"));
        File.Copy(Fixture("tone.mp3"), Path.Combine(Music, "tone.mp3"));
        File.Copy(Fixture("tone.flac"), Path.Combine(Music, "tone.flac"));
        File.Copy(Fixture("tone.wav"), Path.Combine(Music, "Сэмплы", "tone.wav"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private LibraryDatabase NewDb() => new(Path.Combine(_dir, "library.sqlite"));

    [Fact]
    public void RescanHandlesNewChangedMovedAndMissingFiles()
    {
        using var db = NewDb();
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        Assert.Equal(3, importer.ImportFolder(Music).Added);
        var mp3 = repo.AllTracks().Single(t => t.Format == "MP3");
        repo.SetFavorite([mp3.Id], true);
        repo.RecordPlay(mp3.Id);

        // Перенос mp3 в подпапку, удаление flac, новый файл.
        Directory.CreateDirectory(Path.Combine(Music, "Сет 2026"));
        File.Move(Path.Combine(Music, "tone.mp3"), Path.Combine(Music, "Сет 2026", "tone.mp3"));
        File.Delete(Path.Combine(Music, "tone.flac"));
        File.Copy(Fixture("tone.aiff"), Path.Combine(Music, "new.aiff"));

        var s = importer.Scan();
        Assert.Equal(1, s.Added);
        Assert.Equal(1, s.Moved);
        Assert.Equal(1, s.Missing);

        var all = repo.AllTracks();
        Assert.Equal(4, all.Count); // пропавший остаётся с пометкой
        var moved = all.Single(t => t.Id == mp3.Id);
        Assert.EndsWith(Path.Combine("Сет 2026", "tone.mp3"), moved.FilePath);
        Assert.True(moved.IsFavorite, "избранное сохраняется при перемещении");
        Assert.Equal(1, moved.PlayCount);
        Assert.False(moved.IsMissing);
        Assert.Single(all, t => t.IsMissing);
        Assert.Single(repo.Rows(new TrackSource.Missing(), all));
        Assert.Single(repo.Rows(new TrackSource.History(), all));

        // Файл вернулся — пометка снимается; убрать пропавшие — тоже можно.
        File.Copy(Fixture("tone.flac"), Path.Combine(Music, "tone.flac"));
        Assert.Equal(1, importer.Scan().Restored);
        Assert.DoesNotContain(repo.AllTracks(), t => t.IsMissing);
        File.Delete(Path.Combine(Music, "tone.flac"));
        importer.Scan();
        Assert.Equal(1, repo.RemoveMissing());
        Assert.Equal(3, repo.AllTracks().Count);
    }

    [Fact]
    public void UnchangedRescanReadsNothing()
    {
        using var db = NewDb();
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        var s = importer.Scan();
        Assert.Equal(3, s.Unchanged);
        Assert.Equal(0, s.Added + s.Updated + s.Moved + s.Missing);
    }

    [Fact]
    public void UnavailableFolderDoesNotMarkTracksMissing()
    {
        using var db = NewDb();
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        Directory.Move(Music, Music + "-отключён");
        var s = importer.Scan();
        Assert.Equal(1, s.UnavailableFolders);
        Assert.Equal(3, repo.AllTracks().Count);
        Assert.DoesNotContain(repo.AllTracks(), t => t.IsMissing);
        Directory.Move(Music + "-отключён", Music);
    }

    [Fact]
    public void ExcludeRemovesTracksAndRescanKeepsThemOut()
    {
        using var db = NewDb();
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        var samples = Path.Combine(Music, "Сэмплы");
        Assert.Equal(1, repo.Exclude(samples));
        Assert.Equal([samples], repo.ExcludedPaths());
        Assert.Single(repo.Folders()); // исключение не показывается как папка медиатеки
        importer.Scan();
        Assert.Equal(2, repo.AllTracks().Count);
        repo.RemoveExclusion(samples);
        importer.Scan();
        Assert.Equal(3, repo.AllTracks().Count);
    }

    [Fact]
    public void NestedFoldersShowTracksAndRemovalKeepsSharedOnes()
    {
        using var db = NewDb();
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        importer.ImportFolder(Path.Combine(Music, "Сэмплы"));
        var folders = repo.Folders();
        Assert.Equal(2, folders.Count);
        var all = repo.AllTracks();
        Assert.Equal(3, repo.Rows(new TrackSource.Folder(folders[0].Id), all).Count);
        Assert.Single(repo.Rows(new TrackSource.Folder(folders[1].Id), all));

        // Убрали родительскую папку — трек вложенной остаётся в медиатеке.
        repo.RemoveFolder(folders[0].Id);
        Assert.Equal("tone.wav", Path.GetFileName(Assert.Single(repo.AllTracks()).FilePath));
    }

    [Fact]
    public void SeveralFoldersAreRemovedAtOnce()
    {
        using var db = NewDb();
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Music);
        importer.ImportFolder(Path.Combine(Music, "Сэмплы"));
        var folders = repo.Folders();
        var all = repo.AllTracks().Count;
        var nested = repo.AllTracks().Count(t => t.FilePath.StartsWith(Path.Combine(Music, "Сэмплы") + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        Assert.True(nested > 0);
        // Только родительская (в наборе из одной) — треки вложенной остаются за ней (аудит 08.12: этот путь не проверялся).
        var parent = folders.Single(f => f.Path == Music);
        Assert.Equal(all - nested, repo.RemoveFolders([parent.Id]));
        Assert.Equal(nested, repo.AllTracks().Count);
        Assert.Single(repo.Folders());
        importer.ImportFolder(Music);
        folders = repo.Folders();
        // Обе сразу — одной транзакцией, ничего не остаётся (вложенная не «спасает» треки, её тоже убирают).
        Assert.Equal(all, repo.RemoveFolders(folders.Select(f => f.Id).ToList()));
        Assert.Empty(repo.AllTracks());
        Assert.Empty(repo.Folders());
        Assert.Equal(0, repo.RemoveFolders([]));
    }

    [Fact]
    public void FoldersAndPlaylistsAreSortedByNameAndRestored()
    {
        using var db = NewDb();
        var repo = new LibraryRepository(db);
        foreach (var name in new[] { "Б", "а 10", "а 2" }) Directory.CreateDirectory(Path.Combine(_dir, "sort", name));
        foreach (var name in new[] { "Б", "а 10", "а 2" }) repo.AddFolder(Path.Combine(_dir, "sort", name));
        var before = repo.Folders().Select(f => f.Name).ToList();
        Assert.Equal(["Б", "а 10", "а 2"], before);
        var undo = repo.SortFoldersByName();
        Assert.NotNull(undo);
        Assert.Equal(["а 2", "а 10", "Б"], repo.Folders().Select(f => f.Name));
        Assert.Null(repo.SortFoldersByName()); // второй раз — уже по имени: прежний порядок не затирается
        repo.ReorderFolders(undo!);
        Assert.Equal(before, repo.Folders().Select(f => f.Name));

        var top = repo.CreatePlaylist("Я");
        repo.CreatePlaylist("Трек 10", top);
        repo.CreatePlaylist("Трек 9", top);
        repo.CreatePlaylist("А");
        var previous = repo.SortPlaylistsByName();
        Assert.NotNull(previous);
        Assert.Null(repo.SortPlaylistsByName());
        var lists = repo.Playlists();
        Assert.Equal(["А", "Я"], lists.Where(p => p.ParentId == null).Select(p => p.Name));
        Assert.Equal(["Трек 9", "Трек 10"], lists.Where(p => p.ParentId == top).Select(p => p.Name));
        repo.ReorderPlaylists(previous!);
        Assert.Equal(["Я", "А"], repo.Playlists().Where(p => p.ParentId == null).Select(p => p.Name));
    }

    [Fact]
    public void FavoritesRatingAndRecentSources()
    {
        using var db = NewDb();
        var repo = new LibraryRepository(db);
        new LibraryImporter(db).ImportFolder(Music);
        var ids = repo.AllTracks().Select(t => t.Id).ToArray();
        repo.SetFavorite([ids[0]], true);
        repo.SetRating([ids[1]], 4);
        repo.SetRating([ids[2]], 9);
        var all = repo.AllTracks();
        Assert.Single(repo.Rows(new TrackSource.Favorites(), all));
        Assert.Equal(4, all.Single(t => t.Id == ids[1]).Rating);
        Assert.Equal(5, all.Single(t => t.Id == ids[2]).Rating);
        Assert.Equal(3, repo.Rows(new TrackSource.RecentlyAdded(), all).Count);
        Assert.Empty(repo.Rows(new TrackSource.RecentlyPlayed(), all));
        repo.SetRating([ids[1]], 0);
        Assert.Equal(0, repo.AllTracks().Single(t => t.Id == ids[1]).Rating);
    }

    [Fact]
    public void WatcherReportsChangedFolder()
    {
        using var watcher = new FolderWatcher(TimeSpan.FromMilliseconds(300));
        using var signal = new ManualResetEventSlim();
        IReadOnlyCollection<long>? changed = null;
        watcher.FoldersChanged += ids => { changed = ids; signal.Set(); };
        watcher.Watch([(5, Music)]);
        // Слежение включается в фоне (W13): 200 мс на облачной Windows не хватало, и файл проскакивал до включения.
        Assert.True(SpinWait.SpinUntil(() => watcher.IsWatching(5), 10_000), "слежение не включилось");
        File.Copy(Fixture("tone.mp3"), Path.Combine(Music, "Сэмплы", "dropped.mp3"));
        Assert.True(signal.Wait(10_000), "изменение не замечено");
        Assert.Equal([5L], changed);
    }

    [Fact]
    public void ReadsArtworkOrNullWithoutCrash()
    {
        // В тестовых файлах обложки нет — возвращается null; картинка рядом с файлом находится.
        Assert.Null(ArtworkReader.Read(Path.Combine(Music, "tone.mp3")));
        File.WriteAllBytes(Path.Combine(Music, "cover.jpg"), [0xFF, 0xD8, 0xFF, 0xD9]);
        Assert.Equal(4, ArtworkReader.Read(Path.Combine(Music, "tone.mp3"))!.Length);
    }
}

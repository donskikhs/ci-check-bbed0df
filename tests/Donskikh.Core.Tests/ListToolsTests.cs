using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;
using Donskikh.Core.Player;
using Donskikh.Core.Playlists;

namespace Donskikh.Core.Tests;

/// <summary>0.22.0: сортировка по второй колонке, фильтр формата, свой порядок папки, перенос между плейлистами,
/// «Отбор», нечитаемые файлы, копирование на папку, креты Serato, место прослушки.</summary>
public sealed class ListToolsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-lists-").FullName;
    private readonly LibraryDatabase _db;
    private readonly LibraryRepository _repo;

    public ListToolsTests()
    {
        _db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        _repo = new LibraryRepository(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private List<Track> AddTracks(string folder, int count, string format = "MP3")
    {
        Directory.CreateDirectory(folder);
        var folderId = _repo.AddFolder(folder);
        var now = LibraryRepository.Now();
        for (var i = 0; i < count; i++)
            _repo.UpsertTrack(new Track
            {
                FilePath = Path.Combine(folder, $"{i:00}.mp3"), Title = $"T{i}", Duration = 200, Format = format, DateAdded = now, FolderId = folderId,
            });
        return _repo.AllTracks().Where(t => FolderPath.Contains(folder, t.FilePath)).OrderBy(t => t.FilePath, StringComparer.Ordinal).ToList();
    }

    // ── Сортировка по заголовку (как TrackHeaderSort на Mac) ─────────────────

    [Fact]
    public void SortKeyPrintsAndComparesWithoutRecursion()
    {
        // Было свойство Flipped: печать ключа (сообщение проверки, журнал) уходила в бесконечную рекурсию и роняла процесс.
        var key = new SortKey("Track.Bpm", true);
        Assert.Contains("Track.Bpm", key.ToString());
        Assert.Equal(new SortKey("Track.Bpm", false), key.Flipped());
        Assert.Equal(key, key.Flipped().Flipped());
    }

    [Fact]
    public void HeaderSortCtrlAddsSecondaryAndCtrlShiftRemovesIt()
    {
        IReadOnlyList<SortKey> order = [];
        order = HeaderSort.Apply(order, "key", ctrl: false, shift: false);
        Assert.Equal([new SortKey("key", true)], order);
        order = HeaderSort.Apply(order, "bpm", ctrl: true, shift: false);
        Assert.Equal([new SortKey("key", true), new SortKey("bpm", true)], order); // в ту же сторону, что основная
        order = HeaderSort.Apply(order, "bpm", ctrl: true, shift: false);
        Assert.Equal([new SortKey("key", true), new SortKey("bpm", false)], order); // повторный Ctrl — направление
        Assert.Equal(order, HeaderSort.Apply(order, "key", ctrl: true, shift: false)); // Ctrl по основной — без изменений
        order = HeaderSort.Apply(order, "bpm", ctrl: true, shift: true);
        Assert.Equal([new SortKey("key", true)], order); // Ctrl+Shift — убрать дополнительную
    }

    [Fact]
    public void HeaderSortPlainClickFlipsBothAndSwapsOnSecondary()
    {
        IReadOnlyList<SortKey> order = [new SortKey("key", true), new SortKey("bpm", true)];
        Assert.Equal([new SortKey("key", false), new SortKey("bpm", false)], HeaderSort.Apply(order, "key", false, false));
        Assert.Equal([new SortKey("bpm", true), new SortKey("key", true)], HeaderSort.Apply(order, "bpm", false, false));
        Assert.Equal([new SortKey("title", true), new SortKey("bpm", true)], HeaderSort.Apply(order, "title", false, false));
        Assert.Equal([new SortKey("title", true)], HeaderSort.Apply([], "title", ctrl: true, shift: false)); // без основной Ctrl — как обычный
        Assert.Equal("Тональность ↑, затем BPM ↓",
            HeaderSort.Describe([new SortKey("key", true), new SortKey("bpm", false)], c => c == "key" ? "Тональность" : "BPM"));
        Assert.Null(HeaderSort.Describe([], _ => "x"));
    }

    [Fact]
    public void FormatFilterOffersPresentFormatsInMacOrder()
    {
        Track T(string f) => new() { FilePath = f, Title = f, Format = f };
        var tracks = new[] { T("FLAC"), T("MP3"), T("flac"), T("WMA"), T("XYZ"), T("") };
        Assert.Equal(["MP3", "FLAC", "WMA", "XYZ"], FormatFilter.Available(tracks));
        Assert.True(FormatFilter.Matches(tracks[2], "FLAC"));
        Assert.False(FormatFilter.Matches(tracks[1], "FLAC"));
        Assert.True(FormatFilter.Matches(tracks[1], null));
    }

    // ── Свой порядок папки ────────────────────────────────────────────────────

    [Fact]
    public void FolderOrderIsSavedResetAndSubfolderMergesIntoWhole()
    {
        var folder = Path.Combine(_dir, "music");
        var tracks = AddTracks(folder, 5);
        var folderId = _repo.Folders().Single().Id;
        var all = _repo.AllTracks();
        var ids = tracks.Select(t => t.Id).ToList();
        Assert.Equal(ids, _repo.FolderTrackIds(folderId, null, all)); // по имени файла

        var custom = new List<long> { ids[3], ids[0], ids[4], ids[1], ids[2] };
        _repo.SetFolderOrder(folderId, custom);
        Assert.True(_repo.HasFolderOrder(folderId));
        Assert.Equal(custom, _repo.FolderTrackIds(folderId, null, all));

        // Подпапка из треков 0, 1, 2: её новый порядок встаёт на их места, остальные не сдвигаются.
        var merged = LibraryRepository.MergeSubOrder([ids[2], ids[1], ids[0]], custom);
        Assert.Equal(new List<long> { ids[3], ids[2], ids[4], ids[1], ids[0] }, merged);

        _repo.SetFolderOrder(folderId, []);
        Assert.False(_repo.HasFolderOrder(folderId));
        Assert.Equal(ids, _repo.FolderTrackIds(folderId, null, all));
    }

    // ── Плейлисты ─────────────────────────────────────────────────────────────

    [Fact]
    public void TransferMovesOnlyOwnEntriesToTheEndOfTarget()
    {
        var tracks = AddTracks(Path.Combine(_dir, "m"), 4);
        var all = _repo.AllTracks();
        var a = _repo.CreatePlaylist("A");
        var b = _repo.CreatePlaylist("B");
        var nested = _repo.CreatePlaylist("A/вложенный", a);
        _repo.AppendToPlaylist(a, [tracks[0].Id, tracks[1].Id, tracks[2].Id]);
        _repo.AppendToPlaylist(b, [tracks[3].Id]);
        _repo.AppendToPlaylist(nested, [tracks[3].Id]);
        var rowsA = _repo.PlaylistRows(a, all);
        var moving = rowsA.Where(r => r.Track.Id == tracks[0].Id || r.Track.Id == tracks[2].Id || r.Position == 0 && r.Track.Id == tracks[3].Id)
            .Select(r => r.EntryId!.Value).ToList(); // запись вложенного (трек 3) не переносится

        Assert.Equal(2, _repo.TransferPlaylistEntries(moving, a, b));
        Assert.Equal([tracks[1].Id], _repo.PlaylistOwnTrackIds(a));
        Assert.Equal([tracks[3].Id, tracks[0].Id, tracks[2].Id], _repo.PlaylistOwnTrackIds(b));
        Assert.Equal([tracks[3].Id], _repo.PlaylistOwnTrackIds(nested));
        Assert.Equal(0, _repo.TransferPlaylistEntries(moving, b, b));
    }

    [Fact]
    public void SelectionPlaylistIsCreatedOnceAndToggles()
    {
        var tracks = AddTracks(Path.Combine(_dir, "m"), 2);
        Assert.Null(_repo.SelectionPlaylistId("Отбор", create: false));
        var id = _repo.SelectionPlaylistId("Отбор", create: true)!.Value;
        Assert.True(_repo.TogglePlaylistTrack(id, tracks[0].Id));
        Assert.Equal(id, _repo.SelectionPlaylistId("Selection", create: true)); // после смены языка — тот же плейлист
        Assert.Equal([tracks[0].Id], _repo.PlaylistTrackIdSet(id));
        Assert.False(_repo.TogglePlaylistTrack(id, tracks[0].Id));
        Assert.Empty(_repo.PlaylistTrackIdSet(id));
        Assert.Single(_repo.Playlists());
    }

    // ── Нечитаемые файлы ──────────────────────────────────────────────────────

    [Fact]
    public void UnreadableFilesAreNotedForgottenAndVanishedDropped()
    {
        var file = Path.Combine(_dir, "broken.mp3");
        File.WriteAllBytes(file, [1, 2, 3]);
        _repo.NoteUnreadable(file, 3, 1, "повреждён");
        _repo.NoteUnreadable(file, 3, 2, "снова повреждён");
        _repo.NoteUnreadable(Path.Combine(_dir, "gone.mp3"), 1, null, "нет");
        Assert.Equal(2, _repo.UnreadableFiles().Count);
        Assert.Equal("снова повреждён", _repo.UnreadableFiles().Single(f => f.Path == file).Reason);
        Assert.Equal(1, _repo.ForgetVanishedUnreadable());
        _repo.ForgetUnreadable(file);
        Assert.Empty(_repo.UnreadableFiles());
    }

    [Fact]
    public void ScanNotesFileThatCannotBeOpenedAndForgetsItOnceReadable()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "scan")).FullName;
        var file = Path.Combine(folder, "locked.mp3");
        File.WriteAllBytes(file, new byte[4096]);
        var importer = new LibraryImporter(_db);
        // Файл не открыть: на Windows — занят другой программой, на Mac и Linux — нет прав на чтение.
        FileStream? hold = null;
        if (OperatingSystem.IsWindows()) hold = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        else File.SetUnixFileMode(file, UnixFileMode.None);
        try
        {
            var result = importer.ImportFolder(folder);
            Assert.Equal(1, result.Failed);
            Assert.Equal(file, Assert.Single(_repo.UnreadableFiles()).Path);
        }
        finally
        {
            hold?.Dispose();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1)); // «заменили» — проверка читает снова
        importer.Scan();
        Assert.Empty(_repo.UnreadableFiles());
    }

    // ── Копирование на папку ──────────────────────────────────────────────────

    [Fact]
    public void CopyIntoFolderKeepsExistingFilesAndSkipsSameFolder()
    {
        var src = Directory.CreateDirectory(Path.Combine(_dir, "src")).FullName;
        var dst = Path.Combine(_dir, "dst");
        var a = Path.Combine(src, "a.mp3");
        File.WriteAllText(a, "new");
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(dst, "a.mp3"), "old");
        File.WriteAllText(Path.Combine(dst, "a (copy 1).mp3"), "old copy");
        var inPlace = Path.Combine(dst, "b.mp3");
        File.WriteAllText(inPlace, "b");

        var result = FileCopy.CopyInto([a, inPlace, Path.Combine(src, "missing.mp3")], dst);
        var copied = Assert.Single(result.Copied);
        Assert.Equal(Path.Combine(dst, "a (copy 2).mp3"), copied);
        Assert.Equal("new", File.ReadAllText(copied));
        Assert.Equal("old", File.ReadAllText(Path.Combine(dst, "a.mp3")));
        Assert.Equal(2, result.Skipped);
        Assert.Empty(result.Errors);
    }

    // ── Креты Serato ──────────────────────────────────────────────────────────

    [Fact]
    public void CrateImportMakesNestedPlaylistsAndCountsUnavailable()
    {
        var music = Path.Combine(_dir, "music");
        var tracks = AddTracks(music, 2);
        var subcrates = Directory.CreateDirectory(Path.Combine(_dir, "_Serato_", "Subcrates")).FullName;
        var crate = Path.Combine(subcrates, "Свадьбы%%Танцы.crate");
        File.WriteAllBytes(crate, SeratoCrates.Crate([tracks[1].FilePath, tracks[0].FilePath, Path.Combine(music, "нет.mp3")]));

        var result = CrateImport.Import(_repo, crate, _repo.AllTracks());
        Assert.Equal((2, 0, 1), (result.Found, result.Added, result.Unavailable));
        var lists = _repo.Playlists();
        var parent = lists.Single(p => p.Name == "Свадьбы");
        var child = lists.Single(p => p.Name == "Танцы");
        Assert.Equal(parent.Id, child.ParentId);
        Assert.Equal(result.PlaylistId, child.Id);
        Assert.Equal([tracks[1].Id, tracks[0].Id], _repo.PlaylistOwnTrackIds(child.Id));

        // Второй крет того же родителя — в существующего «Свадьбы»; записи в выбранный плейлист — в его конец.
        var second = Path.Combine(subcrates, "Свадьбы%%Медляки.crate");
        File.WriteAllBytes(second, SeratoCrates.Crate([tracks[0].FilePath]));
        CrateImport.Import(_repo, second, _repo.AllTracks());
        Assert.Single(_repo.Playlists(), p => p.Name == "Свадьбы");
        CrateImport.Import(_repo, second, _repo.AllTracks(), appendTo: child.Id);
        Assert.Equal([tracks[1].Id, tracks[0].Id, tracks[0].Id], _repo.PlaylistOwnTrackIds(child.Id));
    }

    // ── Место прослушки ───────────────────────────────────────────────────────

    [Fact]
    public void PreviewStartsAtDropOrThirtySecondsWithinBounds()
    {
        var plain = new Track { FilePath = "a.mp3", Title = "a", Format = "MP3", Duration = 300 };
        Assert.Equal(30, PreviewStart.Time(plain));
        Assert.Equal(20, PreviewStart.Time(plain with { Duration = 80 })); // не дальше четверти трека
        Assert.Equal(60, PreviewStart.Time(plain with { PlayStart = 60 })); // в пределах границ
        Assert.Equal(0, PreviewStart.Time(plain with { Duration = 0 }));
        var drop = plain with { MixStructure = new MixStructure(128, 0, 1, 0, 10, 280, 95.5, 0.5, [], []) };
        Assert.Equal(95.5, PreviewStart.Time(drop));
        Assert.Equal(150, PreviewStart.AtFraction(plain, 0.5));
        Assert.Equal(300 * 0.999, PreviewStart.AtFraction(plain, 2));
    }
}

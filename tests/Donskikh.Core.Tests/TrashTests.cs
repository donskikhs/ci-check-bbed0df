using System.Runtime.Versioning;
using System.Text;
using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>Подмена Корзины: файл переезжает во временную папку; до этого можно что-нибудь испортить, вместо этого — отказать.</summary>
internal sealed class FakeTrash(string bin) : ITrash
{
    public List<string> Moved { get; } = [];
    public Dictionary<string, TrashReason> Refuse { get; } = [];
    public Action<string>? Before;
    public Func<string, TrashMove>? Instead;

    public (TrashReason Reason, string? Detail)? Check(string path) => null;

    /// <summary>Подменить файл уже после последней сверки — этого Windows не исключает.</summary>
    public Action<string>? AtTheLastMoment;
    public Action<string>? After;

    public TrashMove Move(string path, FileIdentity expected, Func<TrashObstacle?> last)
    {
        var name = Path.GetFileName(path);
        Before?.Invoke(name); // Корзина ждёт, пока файл освободят
        if (last() is { } kept) return new TrashMove(false, Reason: kept.Reason, Detail: kept.Detail);
        if (FileIdentity.Read(path) != expected) return new TrashMove(false, Reason: TrashReason.Changed);
        AtTheLastMoment?.Invoke(name);
        if (Refuse.TryGetValue(name, out var reason)) return new TrashMove(false, Reason: reason);
        if (Instead != null) return Instead(path);
        Directory.CreateDirectory(bin);
        var target = Path.Combine(bin, $"{Moved.Count}-{name}");
        File.Move(path, target);
        Moved.Add(name);
        After?.Invoke(name);
        return new TrashMove(true, target);
    }
}

/// <summary>
/// «Переместить в Корзину» — перенос TrashTracks116, TrashStale124, TrashReconfirm124, Trash132 и TrashDependencies137 с Mac.
/// Файлы и база — настоящие во временной папке, Корзина — подмена.
/// </summary>
public sealed class TrashTests : IDisposable, ILibraryRunner
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-trash-").FullName;
    private readonly string _root;
    private readonly LibraryDatabase _db;
    private readonly LibraryRepository _repo;
    private readonly FakeTrash _trash;

    public TrashTests()
    {
        _root = Path.Combine(_dir, "Музыка");
        Directory.CreateDirectory(_root);
        _db = new LibraryDatabase(Path.Combine(_dir, "base", "library.sqlite"));
        _repo = new LibraryRepository(_db);
        _trash = new FakeTrash(Path.Combine(_dir, "bin"));
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    public Task<T> Run<T>(Func<LibraryRepository, T> work) => Task.FromResult(work(_repo));

    // ── Помощники ────────────────────────────────────────────────────────────

    private string At(string path) => Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));

    private string Make(string path, int bytes = 1000)
    {
        var full = At(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, Enumerable.Repeat((byte)7, bytes).ToArray());
        return full;
    }

    /// <summary>Другой файл по тому же пути (как сохраняют программы: новый файл вместо старого).</summary>
    private static void Replace(string path, string text = "ДРУГОЙ ФАЙЛ")
    {
        File.WriteAllText(path + ".new", text);
        File.Move(path + ".new", path, overwrite: true);
    }

    private static string Text(string image, params int[] starts) => $"FILE \"{image}\" WAVE\n" + string.Concat(starts.Select((s, i) =>
        $"  TRACK {i + 1:00} AUDIO\n    INDEX 01 {s / 60:00}:{s % 60:00}:00\n"));

    private string Sheet(string path, string image, params int[] starts)
    {
        var full = At(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, Text(image, starts));
        return full;
    }

    private long Add(string path, string? media = null, string? cue = null, double? start = null, double? end = null, long? folder = null)
    {
        _repo.UpsertTrack(new Track
        {
            FilePath = path, MediaPath = media, CuePath = cue, CueStart = start, CueEnd = end, FolderId = folder,
            Title = Path.GetFileName(path), Format = "WAV", Duration = 60, DateAdded = 1,
        });
        return _repo.TrackIdByPath(path)!.Value;
    }

    /// <summary>Записи, как их даёт проверка папки.</summary>
    private long[] AddCue(string image, string sheet, int[] starts, int[]? numbers = null) =>
        (numbers ?? Enumerable.Range(1, starts.Length)).Select(n => Add(CueImport.VirtualPath(image, n), image, sheet, starts[n - 1],
            n < starts.Length ? starts[n] : null)).ToArray();

    private TrashMover Mover() => new(this, _trash);
    private Task<TrashPlan> Plan(params long[] ids) => Mover().PlanAsync(ids);

    private async Task<TrashOutcome> Move(params long[] ids)
    {
        var mover = Mover();
        return (await mover.MoveAsync(await mover.PlanAsync(ids))).Outcome;
    }

    private long[] Left() => _repo.AllTracks().Select(t => t.Id).Order().ToArray();
    private static IEnumerable<string> Names(TrashPlan plan) => plan.Items.Select(i => Path.GetFileName(i.Path));
    private static IEnumerable<TrashReason> Reasons(IEnumerable<TrashFailure> failures) => failures.Select(f => f.Reason);

    // ── План ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PlainFilesAreCountedOnce()
    {
        long a = Add(Make("a.mp3", 3000)), b = Add(Make("b.mp3", 5000));
        var plan = await Plan(a, b, a);
        Assert.Equal(["a.mp3", "b.mp3"], Names(plan));
        Assert.All(plan.Items, i => Assert.Equal(TrashItemKind.File, i.Kind));
        Assert.Equal(2, plan.TrackCount);
        Assert.Equal(8000, plan.TotalSize);
        Assert.Empty(plan.Refused);
    }

    [Fact]
    public async Task SingleTrackOfImageIsRefused()
    {
        var ids = AddCue(Make("album.wav"), Sheet("album.cue", "album.wav", 0, 60, 120), [0, 60, 120]);
        var plan = await Plan(ids[1]);
        Assert.True(plan.IsEmpty);
        Assert.Equal([TrashReason.CueSingleTrack], Reasons(plan.Refused));
        Assert.Empty((await Move(ids[1])).TrashedFiles);
        Assert.Equal(3, Left().Length);
    }

    [Fact]
    public async Task WholeImageGoesWithItsSheet()
    {
        var ids = AddCue(Make("album.wav", 90_000), Sheet("album.cue", "album.wav", 0, 60, 120), [0, 60, 120]);
        var plan = await Plan(ids);
        Assert.Equal([TrashItemKind.CueImage, TrashItemKind.CueSheet], plan.Items.Select(i => i.Kind));
        Assert.Equal([At("album.wav")], plan.Items[1].RequiresImages);
        Assert.Equal(3, plan.TrackCount);
        Assert.Equal(90_000 + new FileInfo(At("album.cue")).Length, plan.TotalSize); // образ — один раз, не по числу треков
        var outcome = await Move(ids);
        Assert.Equal(["album.wav", "album.cue"], _trash.Moved);
        Assert.Equal(ids, outcome.RemovedTrackIds.Order());
        Assert.Empty(Left());
    }

    [Fact]
    public async Task SheetOfTwoImagesStaysForTheSecond()
    {
        string one = Make("cd1.wav"), two = Make("cd2.wav"), sheet = At("album.cue");
        File.WriteAllText(sheet, Text("cd1.wav", 0, 60) + "FILE \"cd2.wav\" WAVE\n  TRACK 03 AUDIO\n    INDEX 01 00:00:00\n");
        var first = AddCue(one, sheet, [0, 60]);
        var second = Add(CueImport.VirtualPath(two, 3), two, sheet, 0);
        Assert.Equal(["cd1.wav"], Names(await Plan(first)));
        Assert.Equal(["cd1.wav", "cd2.wav", "album.cue"], Names(await Plan([.. first, second])));
    }

    [Fact]
    public async Task FailedImageKeepsItsSheetAndRecords()
    {
        var ids = AddCue(Make("album.wav"), Sheet("album.cue", "album.wav", 0, 60), [0, 60]);
        _trash.Refuse["album.wav"] = TrashReason.NoTrash;
        var outcome = await Move(ids);
        Assert.Empty(_trash.Moved);
        Assert.Equal([TrashReason.NoTrash, TrashReason.CueSheetKept], Reasons(outcome.Failures));
        Assert.Equal("В Корзину: 0, не удалось: 3", outcome.Summary);
        Assert.Equal(ids, Left());
    }

    [Fact]
    public async Task MissingFilesAreNotOffered()
    {
        long gone = Add(At("нет.mp3")), here = Add(Make("есть.mp3"));
        var ids = AddCue(At("нет.wav"), Sheet("нет.cue", "нет.wav", 0), [0]);
        var plan = await Plan([gone, here, .. ids]);
        Assert.Equal(["есть.mp3"], Names(plan));
        Assert.Equal([TrashReason.NotFound, TrashReason.NotFound], Reasons(plan.Refused));
    }

    [Fact]
    public async Task OldCueRowWithoutImageIsRefused()
    {
        var id = Add(Make("x.wav") + "#cue01", cue: At("x.cue"));
        Assert.Equal([TrashReason.CueSingleTrack], Reasons((await Plan(id)).Refused));
    }

    /// <summary>Что Корзина не возьмёт, видно ещё до подтверждения.</summary>
    [Fact]
    public void KnownObstacleIsShownBeforeConfirmation()
    {
        var path = Make("a.mp3");
        var track = new Track { Id = 1, FilePath = path, Title = "a", Format = "MP3" };
        var plan = TrackTrash.Plan([track], [TrashRow.Of(track)], check: p => p == path || File.Exists(p) ? (TrashReason.TooBig, null) : null);
        Assert.True(plan.IsEmpty);
        Assert.Equal("«a.mp3» — файл не помещается в Корзину — он не удалён", TrashOutcome.Reasons(plan.Refused));
    }

    [Fact]
    public void DevelopmentBuildNeverTouchesFiles()
    {
        var trash = new UnavailableTrash();
        var path = Make("a.mp3");
        Assert.NotNull(trash.Check(path));
        Assert.False(trash.Move(path, FileIdentity.Read(path)!.Value, () => null).Moved);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void ReasonsAreLimited()
    {
        var text = TrashOutcome.Reasons(Enumerable.Range(1, 10).Select(i => new TrashFailure($"{i}.mp3", 1, TrashReason.NotFound)).ToList());
        Assert.Equal(9, text.Split('\n').Length);
        Assert.EndsWith("…и ещё 2", text);
    }

    // ── Медиатека и плейлисты ────────────────────────────────────────────────

    [Fact]
    public async Task MovedFilesLeaveLibraryAndPlaylistsButNotHiddenList()
    {
        long a = Add(Make("a.mp3")), b = Add(Make("b.mp3"));
        var playlist = _repo.CreatePlaylist("Плейлист");
        _repo.ReplacePlaylistEntries(playlist, [a, b, a]);
        var outcome = await Move(a);
        Assert.Equal([a], outcome.RemovedTrackIds);
        Assert.Empty(outcome.Failures);
        Assert.False(File.Exists(At("a.mp3")));
        Assert.True(File.Exists(outcome.TrashedFiles[At("a.mp3")]));
        Assert.Equal([b], Left());
        Assert.Equal([b], _repo.Rows(new TrackSource.Playlist(playlist), _repo.AllTracks()).Select(r => r.Track.Id));
        Assert.Empty(_repo.HiddenTracks());
    }

    [Fact]
    public async Task RefusedFilesKeepTheirRecords()
    {
        long locked = Add(Make("locked.mp3")), big = Add(Make("big.mp3")), ok = Add(Make("ok.mp3"));
        _trash.Refuse["locked.mp3"] = TrashReason.Busy;
        _trash.Refuse["big.mp3"] = TrashReason.TooBig;
        var outcome = await Move(locked, big, ok);
        Assert.Equal(["ok.mp3"], _trash.Moved);
        Assert.Equal([locked, big], Left());
        Assert.Equal("В Корзину: 1, не удалось: 2", outcome.Summary);
        Assert.Contains("«locked.mp3» — файл открыт в другой программе", TrashOutcome.Reasons(outcome.Failures));
    }

    /// <summary>Корзина ответила «готово», а файл на месте; и наоборот — файла нет, а Корзина не подтвердила.</summary>
    [Fact]
    public async Task AnswerOfTheTrashIsCheckedOnDisk()
    {
        long lie = Add(Make("lie.mp3")), lost = Add(Make("lost.mp3"));
        _trash.Instead = path =>
        {
            if (path.EndsWith("lie.mp3", StringComparison.Ordinal)) return new TrashMove(true, "нигде");
            File.Delete(path);
            return new TrashMove(false);
        };
        var outcome = await Move(lie, lost);
        Assert.Empty(outcome.TrashedFiles);
        Assert.Equal([TrashReason.Other, TrashReason.Unconfirmed], Reasons(outcome.Failures));
        Assert.Equal([lie, lost], Left());
    }

    [Fact]
    public async Task ProtectiveBackupIsMadeBeforeTheFirstFile()
    {
        var id = Add(Make("a.mp3"));
        var backups = LibraryBackup.DirectoryFor(_db.Path);
        _trash.Before = _ => Assert.Single(LibraryBackup.List(backups), b => b.Kind == LibraryBackup.ProtectiveKind);
        Assert.Single((await Move(id)).TrashedFiles);
    }

    [Fact]
    public async Task WithoutBackupNothingIsMoved()
    {
        var id = Add(Make("a.mp3"));
        File.WriteAllText(LibraryBackup.DirectoryFor(_db.Path), "на месте папки копий — файл");
        var outcome = await Move(id);
        Assert.NotNull(outcome.BackupError);
        Assert.True(File.Exists(At("a.mp3")));
        Assert.Equal([id], Left());
    }

    [Fact]
    public async Task DatabaseFailureIsReportedTogetherWithFiles()
    {
        long a = Add(Make("a.mp3")), b = Add(Make("b.mp3"));
        _trash.Refuse["b.mp3"] = TrashReason.NoTrash;
        using (var cmd = _db.Connection.CreateCommand())
        {
            cmd.CommandText = "CREATE TRIGGER boom BEFORE DELETE ON tracks BEGIN SELECT RAISE(ABORT, 'boom'); END";
            cmd.ExecuteNonQuery();
        }
        var outcome = await Move(b, a); // база отказала — дальше файлы не уходят, поэтому отказ Корзины — раньше
        Assert.Contains("boom", outcome.DatabaseError);
        Assert.Empty(outcome.RemovedTrackIds);
        Assert.Equal([TrashReason.NoTrash], Reasons(outcome.Failures));
        Assert.Equal([a, b], Left());
    }

    [Fact]
    public void OnlyMatchingRecordsAreRemoved()
    {
        long a = Add("/x/1.wav"), b = Add("/x/2.wav"), c = Add("/x/3.wav");
        Execute($"UPDATE tracks SET file_path = '/x/moved.wav' WHERE id = {b}");
        Assert.Equal([a], _repo.RemoveTrashed([new(a, "/x/1.wav", null, null), new(b, "/x/2.wav", null, null), new(c, "/x/3.wav", null, "/x/x.cue")]));
        Assert.Equal([b, c], Left());
    }

    private void Execute(string sql)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Проверка папок после Корзины: файл не возвращается и не числится отсутствующим.</summary>
    [Fact]
    public async Task RescanNeitherReturnsNorMarksMissing()
    {
        var sample = Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures"), "*.mp3").First();
        File.Copy(sample, At("one.mp3"));
        File.Copy(sample, At("two.mp3"));
        new LibraryImporter(_db).ImportFolder(_root);
        await Move(_repo.TrackIdByPath(At("one.mp3"))!.Value);
        new LibraryImporter(_db).Scan();
        var left = Assert.Single(_repo.AllTracks());
        Assert.Equal(At("two.mp3"), left.FilePath);
        Assert.False(left.IsMissing);
    }

    // ── Сверка заново ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedFileNeedsNewConfirmation(bool replaced)
    {
        var path = Make("a.wav");
        var id = Add(path);
        var mover = Mover();
        var plan = await mover.PlanAsync([id]);
        if (replaced) Replace(path); else File.AppendAllText(path, "ещё");
        var (outcome, again) = await mover.MoveAsync(plan);
        Assert.Empty(_trash.Moved);
        Assert.Equal([TrashReason.Changed], Reasons(outcome.Failures));
        Assert.Equal([id], Left());
        Assert.Equal("Список изменился — подтвердите заново.", again!.Notice);
        // Подтвердили то, что увидели во втором окне.
        Assert.Equal([id], (await mover.MoveAsync(again)).Outcome.RemovedTrackIds);
    }

    [Fact]
    public async Task ConfirmedItemsAreComparedWithTheFreshPlan()
    {
        long a = Add(Make("a.wav")), b = Add(Make("b.wav"));
        var confirmed = await Plan(a, b);
        Assert.Empty(confirmed.VerifiedAgainst(await Plan(a, b)).Changed);
        Replace(At("b.wav"));
        var (plan, changed) = confirmed.VerifiedAgainst(await Plan(a, b));
        Assert.Equal(["a.wav"], Names(plan));
        Assert.Equal([At("b.wav")], changed.Select(i => i.Path));
        Assert.Equal(2, confirmed.VerifiedAgainst(new TrashPlan()).Changed.Count);
    }

    [Fact]
    public async Task ChangedOrVanishedRecordIsNotMoved()
    {
        long moved = Add(Make("old.wav")), gone = Add(Make("gone.wav"));
        Make("new.wav");
        var mover = Mover();
        var plan = await mover.PlanAsync([moved, gone]);
        Execute($"UPDATE tracks SET file_path = '{At("new.wav")}' WHERE id = {moved}");
        _repo.RemoveTracks([gone]);
        var (_, again) = await mover.MoveAsync(plan);
        Assert.Empty(_trash.Moved);
        Assert.Equal([moved], Left());
        Assert.Equal(["new.wav"], Names(again!));
    }

    [Fact]
    public async Task OtherFailuresAreKeptInTheNotice()
    {
        string x = Make("x.wav");
        long[] ids = [Add(x), Add(Make("locked.wav"))];
        _trash.Refuse["locked.wav"] = TrashReason.NoPermission;
        var mover = Mover();
        var plan = await mover.PlanAsync(ids);
        Replace(x);
        Assert.Contains("«locked.wav» — нет права", (await mover.MoveAsync(plan)).Again!.Notice);
    }

    [Fact]
    public async Task FileReplacedWhileTheFirstMoves()
    {
        long one = Add(Make("one.wav")), two = Add(Make("two.wav"));
        _trash.Before = name => { if (name == "one.wav") Replace(At("two.wav")); };
        await Move(one, two);
        Assert.Equal(["one.wav"], _trash.Moved);
        Assert.Equal([two], Left());
    }

    /// <summary>Файл подменили, пока плеер его отпускал, — последняя сверка стоит после этого.</summary>
    [Fact]
    public async Task FileReplacedDuringReleaseStays()
    {
        var path = Make("a.wav");
        var mover = Mover();
        var plan = await mover.PlanAsync([Add(path)]);
        var left = new List<bool>();
        await mover.MoveAsync(plan, new TrackTrash.Hooks
        {
            Release = _ => { Replace(path); return Task.CompletedTask; },
            Done = (_, gone) => { left.Add(gone); return Task.CompletedTask; },
        });
        Assert.Empty(_trash.Moved);
        Assert.Equal([false], left);
    }

    [Fact]
    public async Task ChangedFileDoesNotInterruptPlayback()
    {
        var path = Make("a.wav");
        var id = Add(path);
        var plan = await Plan(id);
        Replace(path);
        var released = false;
        await TrackTrash.ExecuteAsync(plan, _trash, new SheetScan(), new() { Release = _ => { released = true; return Task.CompletedTask; } });
        Assert.False(released);
    }

    [Fact]
    public async Task RecordAddedWhileTheFirstMovesKeepsTheFile()
    {
        string two = Make("two.wav");
        long a = Add(Make("one.wav")), b = Add(two);
        _trash.Before = name => { if (name == "one.wav") Add(two + "#cue01", two, two + ".cue", 0, 10); };
        await Move(a, b);
        Assert.Equal(["one.wav"], _trash.Moved);
        Assert.Contains(b, Left());
        Assert.Equal(2, Left().Length);
    }

    [Fact]
    public async Task RecordChangedAfterTheMoveIsKept()
    {
        var id = Add(Make("a.wav"));
        _trash.Before = _ => Execute($"UPDATE tracks SET file_path = '/x/relocated.wav' WHERE id = {id}");
        var outcome = await Move(id);
        Assert.Equal([TrashReason.RecordChanged], Reasons(outcome.Failures));
        Assert.Equal([id], Left());
    }

    [Fact]
    public async Task CancelledBatchStopsButRemovesWhatHasGone()
    {
        long[] ids = [Add(Make("one.wav")), Add(Make("two.wav"))];
        using var cts = new CancellationTokenSource();
        _trash.After = _ => cts.Cancel(); // перенос уже идёт; отмена раньше — CancelWhileTheTrashWaitsMovesNothing
        var mover = Mover();
        var (outcome, _) = await mover.MoveAsync(await mover.PlanAsync(ids), ct: CancellationToken.None, hooks: null);
        Assert.Equal(2, outcome.TrashedFiles.Count);

        ids = [Add(Make("three.wav")), Add(Make("four.wav"))];
        using var stop = new CancellationTokenSource();
        _trash.After = _ => stop.Cancel();
        (outcome, _) = await mover.MoveAsync(await mover.PlanAsync(ids), ct: stop.Token);
        Assert.Equal([TrashReason.Cancelled], Reasons(outcome.Failures));
        Assert.Equal([ids[1]], Left());
    }

    // ── Листы CUE на диске ───────────────────────────────────────────────────

    [Fact]
    public async Task SheetWithTrackOutsideLibraryKeepsImage()
    {
        string image = Make("source.wav"), sheet = Sheet("sheet.cue", "source.wav", 0, 10);
        var id = AddCue(image, sheet, [0, 10], [1]);
        Assert.Equal([TrashReason.CueSheetIncomplete], Reasons((await Plan(id)).Refused));
    }

    [Fact]
    public async Task PlainFileUsedByNeighbourSheetIsKept()
    {
        var id = Add(Make("live.wav"));
        Sheet("live.cue", "live.wav", 0, 10);
        Assert.Equal([TrashReason.CueSheetIncomplete], Reasons((await Plan(id)).Refused));
    }

    [Theory]
    [InlineData("FILE \"a.wav\" WAVE\n  TRACK 01 AUDIO\n", true)] // нет INDEX 01
    [InlineData("FILE \"a.wav\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n  TRACK 01 AUDIO\n    INDEX 01 01:00:00\n", true)]
    [InlineData("FILE \"CDImage.wav\" WAVE\n  TRACK 01 AUDIO\n    TITLE \"a\"\n    INDEX 01 00:00:00\n", false)] // образа давно нет
    public async Task UnreadableSheetKeepsOnlyTheFileItNames(string text, bool kept)
    {
        var id = Add(Make("a.wav"));
        File.WriteAllText(At("sheet.cue"), text);
        var plan = await Plan(id);
        Assert.Equal(kept ? [TrashReason.CueSheetUnreadable] : [], Reasons(plan.Refused));
        Assert.Equal(kept, plan.IsEmpty);
    }

    [Fact]
    public async Task KnownSheetThatDoesNotNameTheImageRefuses()
    {
        Make("other.wav");
        var id = AddCue(Make("mine.wav"), Sheet("mine.cue", "other.wav", 0, 10), [0, 10], [1]);
        Assert.Equal([TrashReason.CueSheetUnreadable], Reasons((await Plan(id)).Refused));
    }

    [Fact]
    public async Task SheetEditedAfterPlanStopsImageAndSheet()
    {
        var ids = AddCue(Make("live.wav"), Sheet("live.cue", "live.wav", 0, 10), [0, 10]);
        var plan = await Plan(ids);
        Replace(At("live.cue"), "TITLE \"Другой\"\n" + Text("live.wav", 0, 10));
        var outcome = await TrackTrash.ExecuteAsync(plan, _trash, new SheetScan());
        Assert.Empty(_trash.Moved);
        Assert.Equal([TrashReason.Changed, TrashReason.CueSheetKept], Reasons(outcome.Failures));
        Assert.Equal(ids, outcome.ChangedTrackIds.Order());
    }

    /// <summary>M27: второй лист того же образа. Те же границы — не мешает; другие границы или меньше треков — другие треки.</summary>
    [Theory]
    [InlineData(new[] { 0, 10, 20 }, true)]
    [InlineData(new[] { 0, 4, 20 }, false)]
    [InlineData(new[] { 0, 10 }, false)]
    [InlineData(new[] { 0, 10, 20, 30 }, false)]
    public async Task SecondSheetOfTheSameImage(int[] second, bool goes)
    {
        var ids = AddCue(Make("source.wav"), Sheet("Album.cue", "source.wav", 0, 10, 20), [0, 10, 20]);
        Sheet("Album (UTF-8).cue", "source.wav", second);
        await Move(ids);
        Assert.Equal(goes ? ["source.wav", "Album.cue"] : [], _trash.Moved);
    }

    [Fact]
    public async Task PartlyImportedSecondSheetKeepsImage()
    {
        var image = Make("source.wav");
        var a = AddCue(image, Sheet("a.cue", "source.wav", 0, 10), [0, 10]);
        var b = AddCue(image, Sheet("b.cue", "source.wav", 0, 4, 14), [0, 4, 14], [3]);
        await Move([.. a, .. b]);
        Assert.Empty(_trash.Moved);
    }

    /// <summary>Лист появился, пока переносился первый файл группы: в базе его нет, но файл ему нужен.</summary>
    [Theory]
    [InlineData("new.cue", "two.wav", TrashReason.CueSheetIncomplete)]
    [InlineData("new.cue", "TWO.wav", TrashReason.CueSheetIncomplete)]
    [InlineData("lists/new.cue", "../two.wav", TrashReason.CueSheetIncomplete)]
    [InlineData("new.cue", "other.wav", null)]
    public async Task SheetCreatedDuringTheBatch(string sheet, string image, TrashReason? expected)
    {
        long one = Add(Make("one.wav")), two = Add(Make("two.wav"));
        Make("other.wav");
        _trash.Before = name => { if (name == "one.wav") Sheet(sheet, image, 0, 2); };
        var outcome = await Move(one, two);
        Assert.Equal(expected == null ? ["one.wav", "two.wav"] : ["one.wav"], _trash.Moved);
        Assert.Equal(expected is { } reason ? [reason] : [], Reasons(outcome.Failures));
    }

    [Fact]
    public async Task ExistingSheetRewrittenDuringTheBatchKeepsTheFile()
    {
        long one = Add(Make("one.wav")), two = Add(Make("two.wav"));
        Make("other.wav");
        Sheet("other.cue", "other.wav", 0, 2);
        _trash.Before = name => { if (name == "one.wav") Sheet("other.cue", "two.wav", 0, 2, 4); };
        await Move(one, two);
        Assert.Equal(["one.wav"], _trash.Moved);
    }

    // ── M29: лист в другой папке ─────────────────────────────────────────────

    [Theory]
    [InlineData("A/album.wav", "A/lists/cd.cue", "../album.wav")]
    [InlineData("A/album.wav", "cd.cue", "A/album.wav")]
    [InlineData("A/album.wav", "C/cd.cue", "..\\A\\album.wav")]
    [InlineData("x/y/album.wav", "листы/2026/декабрь/cd.cue", "../../../x/y/album.wav")] // не сосед — по обходу медиатеки
    public async Task SheetInAnotherFolderKeepsImage(string image, string sheet, string file)
    {
        var id = Add(Make(image), folder: _repo.AddFolder(_root));
        Sheet(sheet, file, 0, 2);
        Assert.Equal([TrashReason.CueSheetIncomplete], Reasons((await Plan(id)).Refused));
    }

    [Fact]
    public async Task WholeAlbumGoesWithSheetInSubfolder()
    {
        var ids = AddCue(Make("album.wav"), Sheet("lists/cd.cue", "../album.wav", 0, 2), [0, 2]);
        await Move(ids);
        Assert.Equal(["album.wav", "cd.cue"], _trash.Moved);
    }

    [Fact]
    public async Task DistantSheetHoldsOnlyTheFileItNames()
    {
        var folder = _repo.AddFolder(_root);
        long named = Add(Make("A/01.wav"), folder: folder), other = Add(Make("B/01.wav"), folder: folder);
        Directory.CreateDirectory(At("lists"));
        File.WriteAllText(At("lists/broken.cue"), "FILE \"..\\A\\01.wav\" WAVE\n  TRACK 01 AUDIO\n");
        var outcome = await Move(named, other);
        Assert.Equal([At("B/01.wav")], outcome.TrashedFiles.Keys);
        Assert.Equal([TrashReason.CueSheetUnreadable], Reasons(outcome.Failures));
    }

    // ── M28: один файл под разными путями ────────────────────────────────────

    /// <summary>Запись CUE на тот же файл под другим путём: пока она не выбрана, файл остаётся; выбраны обе — уходит один раз.</summary>
    private async Task AssertSameFile(string alias)
    {
        var plain = Add(Make("cd/Альбом й.wav"));
        var other = Add(alias + "#cue02", alias, At("gone.cue"), 2);
        Assert.Equal([TrashReason.CueSingleTrack], Reasons((await Plan(plain)).Refused));
        var outcome = await Move(plain, other);
        Assert.Equal(["Альбом й.wav"], _trash.Moved.Select(n => n.Normalize()));
        Assert.Empty(outcome.Failures);
        Assert.Empty(Left());
    }

    [Fact]
    public Task DottedPathIsTheSameFile() => AssertSameFile(_root + Path.DirectorySeparatorChar + Path.Combine("cd", "sub", "..", "Альбом й.wav"));

    [Fact]
    public Task DecomposedLettersAreTheSameFile() => AssertSameFile(At("cd/Альбом й.wav").Normalize(NormalizationForm.FormD));

    [PlatformFact(except: "linux")] // там это разные файлы
    public async Task OtherCaseIsTheSameFile()
    {
        await AssertSameFile(At("CD/АЛЬБОМ Й.WAV"));
    }

    [PlatformFact(except: "windows")] // ссылки там требуют прав; соединение папок — в WindowsTrashTests
    public async Task FolderLinkIsTheSameFile()
    {
        Directory.CreateDirectory(At("cd"));
        Directory.CreateSymbolicLink(Path.Combine(_dir, "link"), At("cd"));
        await AssertSameFile(Path.Combine(_dir, "link", "Альбом й.wav"));
    }

    /// <summary>Записи и на ссылку, и на сам файл: в Корзину идёт файл, а не ссылка.</summary>
    [PlatformFact(except: "windows")]
    public async Task FileLinkDoesNotReplaceTheFile()
    {
        var real = Make("real.wav");
        File.CreateSymbolicLink(At("ярлык.wav"), real);
        long link = Add(At("ярлык.wav")), file = Add(real);
        Assert.Equal([TrashReason.CueSingleTrack], Reasons((await Plan(link)).Refused));
        await Move(link, file);
        Assert.Equal(["real.wav"], _trash.Moved);
    }

    /// <summary>NTFS и ext4 хранят «й» одним знаком и двумя как два файла: уходит только выбранный.</summary>
    [PlatformFact(except: "macos")] // APFS их не различает
    public async Task TwoFilesDifferingOnlyInFormStayApart()
    {
        string composed = Make("й.wav".Normalize(NormalizationForm.FormC)), decomposed = Make("й.wav".Normalize(NormalizationForm.FormD));
        long a = Add(composed), b = Add(decomposed);
        await Move(a);
        Assert.False(File.Exists(composed));
        Assert.True(File.Exists(decomposed));
        Assert.Equal([b], Left());
    }

    [Fact]
    public void CanonicalPath()
    {
        Make("x.wav");
        var canon = new PathCanon();
        var key = canon.Key(At("x.wav"));
        Assert.Equal(key, canon.Key(_root + Path.DirectorySeparatorChar + Path.Combine("нет", "..", "x.wav")));
        Assert.Equal(key + "#cue02", canon.TrackKey(At("x.wav") + "#cue02"));
        Assert.NotEqual(key, canon.Key(At("y.wav")));
        Assert.Equal(canon.Key(At("й.wav")), canon.Key(At("й.wav").Normalize(NormalizationForm.FormD))); // нет на диске — форма не важна
        var strict = new PathCanon { CaseSensitiveOverride = true };
        Assert.NotEqual(strict.Key(At("ABBA/01.flac")), strict.Key(At("Abba/01.flac")));
        var loose = new PathCanon { CaseSensitiveOverride = false };
        Assert.Equal(loose.Key(At("ABBA/01.flac")), loose.Key(At("Abba/01.flac")));
    }

    [Fact]
    public void RowIndexIsReusedUntilTheLibraryChanges()
    {
        Add(Make("one.wav"));
        var first = _repo.TrashRows();
        Assert.Same(first, _repo.TrashRows(first));
        var two = Add(Make("two.wav"));
        Assert.Equal([two], _repo.TrashRows(first).Rows([At("two.wav")], []).Select(r => r.Id));
    }

    // ── Альбом отдельными файлами с одним листом ─────────────────────────────

    private (string[] Files, long[] Ids) Album(int count, string extension = "wav")
    {
        var files = Enumerable.Range(1, count).Select(n => Make($"{n:00} - Трек.flac")).ToArray();
        File.WriteAllText(At("album.cue"), string.Concat(files.Select((f, i) =>
            $"FILE \"{Path.GetFileNameWithoutExtension(f)}.{extension}\" WAVE\n  TRACK {i + 1:00} AUDIO\n    INDEX 01 00:00:00\n")));
        return (files, files.Select((f, i) => Add(CueImport.VirtualPath(f, i + 1), f, At("album.cue"), 0)).ToArray());
    }

    [Fact]
    public async Task AlbumOfFilesGoesWhole()
    {
        var outcome = await Move(Album(5).Ids);
        Assert.Empty(outcome.Failures);
        Assert.Equal(6, _trash.Moved.Count);
        Assert.Empty(Left());
    }

    [Fact]
    public async Task RestOfTheAlbumGoesLaterAndTheSheetStaysForTheLast()
    {
        var ids = Album(4).Ids;
        await Move(ids[0]);
        Assert.Equal(["01 - Трек.flac"], _trash.Moved);
        await Move(ids[1], ids[2]);
        Assert.Equal(3, _trash.Moved.Count);
        Assert.True(File.Exists(At("album.cue")));
    }

    [Fact]
    public async Task LyricsAndMissingDiscFolderDoNotBlock()
    {
        var (files, ids) = Album(3);
        foreach (var f in files) File.WriteAllText(Path.ChangeExtension(f, ".lrc"), "x");
        File.AppendAllText(At("album.cue"), "FILE \"CD0\\01.flac\" WAVE\n  TRACK 04 AUDIO\n    INDEX 01 00:00:00\n");
        var outcome = await Move(ids);
        Assert.Empty(outcome.Failures);
        Assert.Equal(3, outcome.RemovedTrackIds.Count);
    }

    /// <summary>Когда ушёл FLAC, лист по правилу «то же имя» указывает на MP3 — он тоже выбран, это не новая зависимость.</summary>
    [Fact]
    public async Task BothFormatsGoTogether()
    {
        var (files, ids) = Album(3, "flac");
        var copies = files.Select(f => Add(Make(Path.GetFileNameWithoutExtension(f) + ".mp3"))).ToArray();
        var outcome = await Move([.. ids, .. copies]);
        Assert.Empty(outcome.Failures);
        Assert.Equal(6, outcome.RemovedTrackIds.Count);
    }

    // ── W10: граница подтверждения и обрыв ───────────────────────────────────

    /// <summary>№1: файл заменили, пока Корзина ждала его освобождения, — ушла бы замена, а с ней запись.</summary>
    [Fact]
    public async Task FileReplacedInsideTheTrashIsNotTaken()
    {
        var path = Make("a.wav");
        var id = Add(path);
        _trash.Before = _ => Replace(path);
        var outcome = await Move(id);
        Assert.Empty(_trash.Moved);
        Assert.Equal("ДРУГОЙ ФАЙЛ", File.ReadAllText(path));
        Assert.Equal([TrashReason.Changed], Reasons(outcome.Failures));
        Assert.Equal([id], Left());
        Assert.Empty(Journal());
    }

    /// <summary>№2: глубокий лист появился, переименован или переписан после показа окна либо посреди переноса.</summary>
    [Theory]
    [InlineData("новый", false)]
    [InlineData("новый", true)]
    [InlineData("имя", false)]
    [InlineData("имя", true)]
    [InlineData("папка", false)]
    [InlineData("папка", true)]
    [InlineData("FILE", false)]
    [InlineData("FILE", true)]
    public async Task DeepSheetAppearingAfterTheConfirmationKeepsTheFile(string change, bool duringTheBatch)
    {
        var folder = _repo.AddFolder(_root);
        long one = Add(Make("x/y/one.wav"), folder: folder), two = Add(Make("x/y/two.wav"), folder: folder);
        Make("x/y/other.wav");
        var deep = At("листы/2026/декабрь");
        Directory.CreateDirectory(deep);
        const string image = "../../../x/y/two.wav";
        if (change == "имя") Sheet("листы/2026/декабрь/cd.txt", image, 0, 2);
        if (change == "папка") { Directory.CreateDirectory(Path.Combine(_dir, "вне")); File.WriteAllText(Path.Combine(_dir, "вне", "cd.cue"), Text(image, 0, 2)); }
        if (change == "FILE") Sheet("листы/2026/декабрь/cd.cue", "../../../x/y/not.wav", 0, 2);
        void Change()
        {
            if (change == "новый") Sheet("листы/2026/декабрь/новая/cd.cue", "../" + image, 0, 2);
            if (change == "имя") File.Move(Path.Combine(deep, "cd.txt"), Path.Combine(deep, "cd.cue"));
            if (change == "папка") { Directory.Delete(deep); Directory.Move(Path.Combine(_dir, "вне"), deep); }
            if (change == "FILE") Sheet("листы/2026/декабрь/cd.cue", image, 0, 2);
        }
        var mover = Mover();
        var plan = await mover.PlanAsync([one, two]);
        Assert.Equal(2, plan.Items.Count);
        if (duringTheBatch) _trash.Before = name => { if (name == "one.wav") Change(); }; else Change();
        var (outcome, _) = await mover.MoveAsync(plan);
        Assert.Equal(["one.wav"], _trash.Moved);
        Assert.Single(outcome.Failures);
        Assert.Equal([two], Left());
    }

    /// <summary>№18: отменили, пока плеер отпускал файл, — перенос не начинается, а плееру файл возвращается.</summary>
    [Fact]
    public async Task CancelDuringReleaseMovesNothing()
    {
        using var stop = new CancellationTokenSource();
        var id = Add(Make("a.wav"));
        var mover = Mover();
        var done = new List<bool>();
        var (outcome, _) = await mover.MoveAsync(await mover.PlanAsync([id]), new TrackTrash.Hooks
        {
            Release = _ => { stop.Cancel(); return Task.CompletedTask; },
            Done = (_, gone) => { done.Add(gone); return Task.CompletedTask; },
        }, ct: stop.Token);
        Assert.Empty(_trash.Moved);
        Assert.Equal([TrashReason.Cancelled], Reasons(outcome.Failures));
        Assert.Equal([false], done);
        Assert.Equal([id], Left());
    }

    /// <summary>Отменили, пока Корзина ждала освобождения файла.</summary>
    [Fact]
    public async Task CancelWhileTheTrashWaitsMovesNothing()
    {
        using var stop = new CancellationTokenSource();
        var id = Add(Make("a.wav"));
        _trash.Before = _ => stop.Cancel();
        var mover = Mover();
        var (outcome, _) = await mover.MoveAsync(await mover.PlanAsync([id]), ct: stop.Token);
        Assert.Empty(_trash.Moved);
        Assert.Equal([TrashReason.Cancelled], Reasons(outcome.Failures));
        Assert.Equal([id], Left());
        Assert.Empty(Journal());
    }

    /// <summary>Выход ждёт перенос в потоке окна, а плеер отвечает в нём же: после отмены ответа не ждём.</summary>
    [Fact]
    public async Task StopDoesNotWaitForABlockedWindow()
    {
        using var stop = new CancellationTokenSource();
        long[] ids = [Add(Make("one.wav")), Add(Make("two.wav"))];
        _trash.After = _ => stop.Cancel();
        var mover = Mover();
        var never = new TaskCompletionSource();
        var (outcome, _) = await mover.MoveAsync(await mover.PlanAsync(ids), new TrackTrash.Hooks { Done = (_, _) => never.Task }, ct: stop.Token);
        Assert.Equal(["one.wav"], _trash.Moved);
        Assert.Equal([ids[0]], outcome.RemovedTrackIds);
        Assert.Equal([ids[1]], Left());
        Assert.DoesNotContain("перенос в Корзину", CriticalWork.Names);
    }

    /// <summary>№1, остаток окна: файл подменили после последней сверки. Запись остаётся, человеку называют место.</summary>
    [Fact]
    public async Task ReplacementThatSlippedIntoTheTrashKeepsTheRecord()
    {
        long one = Add(Make("a.wav")), two = Add(Make("b.wav"));
        _trash.AtTheLastMoment = name => { if (name == "a.wav") Replace(At("a.wav")); };
        var outcome = await Move(one, two);
        Assert.Equal(["a.wav", "b.wav"], _trash.Moved);
        var failure = Assert.Single(outcome.Failures);
        Assert.Equal(TrashReason.OtherFile, failure.Reason);
        Assert.Contains("0-a.wav", failure.Text);
        Assert.Equal([one], Left());
        Assert.Empty(Journal()); // иначе следующий запуск удалил бы запись
        Assert.Equal(0, _repo.RecoverTrash());
    }

    /// <summary>Сбой на втором файле не теряет итог первого.</summary>
    [Fact]
    public async Task CrashOfOneFileKeepsTheOutcomeOfOthers()
    {
        long[] ids = [Add(Make("one.wav")), Add(Make("two.wav")), Add(Make("three.wav"))];
        _trash.Before = name => { if (name == "two.wav") throw new InvalidOperationException("сбой"); };
        var outcome = await Move(ids);
        Assert.Equal([ids[0]], outcome.RemovedTrackIds);
        Assert.Equal([TrashReason.Other, TrashReason.Cancelled], Reasons(outcome.Failures));
        Assert.Equal(ids[1..], Left());
    }

    /// <summary>Подмена образа или листа CUE в тот же миг: записи альбома остаются.</summary>
    [Fact]
    public async Task SheetChangedWhileTheTrashWaitsKeepsTheAlbum()
    {
        var ids = AddCue(Make("album.wav"), Sheet("lists/album.cue", "../album.wav", 0, 60), [0, 60]);
        _trash.Before = name => { if (name == "album.wav") Replace(At("lists/album.cue"), Text("../album.wav", 0, 60, 90)); };
        var outcome = await Move(ids);
        Assert.Empty(_trash.Moved);
        Assert.Equal([TrashReason.Changed, TrashReason.CueSheetKept], Reasons(outcome.Failures));
        Assert.Equal(ids, Left());
    }

    /// <summary>Лист или папку где угодно в медиатеке не прочитать — неизвестно, что они называют.</summary>
    [PlatformTheory(except: "windows")]
    [InlineData("лист", false)]
    [InlineData("лист", true)]
    [InlineData("папка", false)]
    [InlineData("папка", true)]
    [UnsupportedOSPlatform("windows")] // права Unix
    public async Task UnreadableSheetOrFolderAnywhereKeepsTheFile(string what, bool later)
    {
        var id = Add(Make("x/y/a.wav"), folder: _repo.AddFolder(_root));
        var sheet = Sheet("листы/2026/декабрь/cd.cue", "нет.wav", 0);
        var closed = what == "лист" ? sheet : Path.GetDirectoryName(sheet)!;
        var mode = File.GetUnixFileMode(closed);
        try
        {
            if (!later) File.SetUnixFileMode(closed, UnixFileMode.None);
            var mover = Mover();
            var plan = await mover.PlanAsync([id]);
            if (later)
            {
                _trash.Before = _ => File.SetUnixFileMode(closed, UnixFileMode.None);
                plan = new TrashPlan { Refused = (await mover.MoveAsync(plan)).Outcome.Failures };
            }
            var failure = Assert.Single(plan.Refused);
            Assert.Equal(TrashReason.CueSheetUnreadable, failure.Reason);
            Assert.Contains("декабрь", failure.Text);
            Assert.Empty(_trash.Moved);
        }
        finally { File.SetUnixFileMode(closed, mode); }
    }

    /// <summary>Указатель листов меняется вместе с диском: сам он не верит ни свежему времени папки, ни прежнему листу.</summary>
    [Fact]
    public void SheetIndexFollowsTheDisk()
    {
        Make("x/a.wav");
        var old = DateTime.UtcNow.AddDays(-1);
        foreach (var folder in new[] { "пусто", "листы/1", "листы/2" }) Directory.CreateDirectory(At(folder));
        Sheet("листы/1/cd.cue", "../../x/a.wav", 0);
        void Settle() // всё изменено давно — указатель доверяет времени
        {
            foreach (var file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, old);
            foreach (var folder in Directory.GetDirectories(_root, "*", SearchOption.AllDirectories).Append(_root)) Directory.SetLastWriteTimeUtc(folder, old);
        }
        Settle();
        var index = CueSheetIndex.Build([_root], []);
        var key = new PathCanon().Key(At("x/a.wav"));
        string[] Found() { index.Refresh(); return index.Naming(key).Select(s => Path.GetRelativePath(_root, s).Replace('\\', '/').Normalize()).Order().ToArray(); }
        Assert.Equal(["листы/1/cd.cue"], Found());
        File.Move(At("листы/1/cd.cue"), At("листы/2/другой.cue"));
        Assert.Equal(["листы/2/другой.cue"], Found());
        Settle();
        Directory.Move(At("листы"), At("пусто/листы"));
        Assert.Empty(Found()); // относительный путь теперь ведёт в другое место
        Sheet("пусто/листы/1/cd.cue", "../../../x/a.wav", 0);
        Assert.Equal(["пусто/листы/1/cd.cue"], Found());
        Directory.Delete(At("пусто"), true);
        Assert.Empty(Found());
        Assert.Empty(index.UnreadableFolders);
    }

    /// <summary>Ссылка внутрь самой себя не зацикливает обход, а лист за ссылкой находится.</summary>
    [PlatformFact(except: "windows")]
    public void LinkedFoldersAreWalkedOnce()
    {
        Make("x/a.wav");
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "вне")).FullName;
        File.WriteAllText(Path.Combine(outside, "cd.cue"), Text(At("x/a.wav"), 0));
        Directory.CreateSymbolicLink(At("x/вне"), outside);
        Directory.CreateSymbolicLink(Path.Combine(outside, "назад"), _root);
        var index = CueSheetIndex.Build([_root], []);
        Assert.Contains(index.Naming(new PathCanon().Key(At("x/a.wav"))), s => s.EndsWith("cd.cue", StringComparison.Ordinal));
        index.Refresh();
        Assert.Empty(index.UnreadableFolders);
    }

    // ── Обрыв между файлом и базой ───────────────────────────────────────────

    private List<string> Journal(LibraryRepository? repo = null)
    {
        using var cmd = (repo ?? _repo).Database.Connection.CreateCommand();
        cmd.CommandText = "SELECT path FROM win_trash_journal ORDER BY path";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>
    /// Компьютер выключился, когда файл уже в Корзине, а запись ещё нет: снимок базы в этот миг — то, что увидит следующий
    /// запуск. Альбом CUE теряет все свои записи разом, остальные файлы целы.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedMoveIsFinishedOnTheNextLaunch(bool returned)
    {
        var album = AddCue(Make("album.wav"), Sheet("album.cue", "album.wav", 0, 60), [0, 60]);
        long first = Add(Make("a.wav")), last = Add(Make("z.wav"));
        string? snapshot = null;
        _trash.After = name =>
        {
            if (name != "album.wav") return;
            snapshot = LibraryBackup.Create(_db, LibraryBackup.ManualKind);
            throw new IOException("выключение");
        };
        var mover = Mover();
        await mover.MoveAsync(await mover.PlanAsync([first, .. album, last]));
        Assert.Equal(["a.wav", "album.wav"], _trash.Moved);

        var restarted = Path.Combine(_dir, "снова", "library.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(restarted)!);
        File.Copy(snapshot!, restarted);
        if (returned) File.Copy(Path.Combine(_dir, "bin", "1-album.wav"), At("album.wav")); // вернули из Корзины до запуска
        using var db = new LibraryDatabase(restarted);
        var repo = new LibraryRepository(db);
        Assert.Equal(["album.wav"], Journal(repo).Select(Path.GetFileName)); // записи a.wav уже удалены, z.wav не начинали
        Assert.Equal(returned ? 0 : 2, repo.RecoverTrash());
        // Записи остаются с метками и оценками, только «нет файла»: человек мог сам переложить файл до запуска (ревью W13).
        Assert.Equal([.. album, last], repo.AllTracks().Select(t => t.Id).Order());
        Assert.Equal(returned ? [] : album.Order(), repo.AllTracks().Where(t => t.IsMissing).Select(t => t.Id).Order());
        Assert.Empty(Journal(repo));
        Assert.Equal(0, repo.RecoverTrash());
    }

    private async Task<long> Interrupted(string name)
    {
        var id = Add(Make(name));
        _repo.BeginTrash((await Plan(id)).Items.Single());
        return id;
    }

    /// <summary>Отключённый диск — не ушедший файл: строка ждёт, запись на месте.</summary>
    [Theory]
    [InlineData(TrashPlace.DiskUnavailable, false, 1)]
    [InlineData(TrashPlace.Gone, true, 0)]
    [InlineData(TrashPlace.Same, false, 0)]
    [InlineData(TrashPlace.Other, false, 0)]
    [InlineData(TrashPlace.Unclear, false, 0)]
    public async Task RecoveryDependsOnWhatIsOnTheDisk(TrashPlace place, bool missing, int journal)
    {
        var id = await Interrupted("a.wav");
        _repo.RecoverTrash((_, identity) => { Assert.Equal(FileIdentity.Read(At("a.wav")), identity); return place; });
        Assert.Equal([id], Left());
        Assert.Equal(missing, _repo.TrackById(id)!.IsMissing);
        Assert.Equal(journal, Journal().Count);
    }

    [Fact]
    public async Task RecoveryKeepsChangedRecordsAndBrokenRows()
    {
        var moved = await Interrupted("a.wav");
        var broken = await Interrupted("b.wav");
        Execute($"UPDATE tracks SET file_path = '{At("relocated.wav")}' WHERE id = {moved}");
        Execute("UPDATE win_trash_journal SET rows = '{нет' WHERE path LIKE '%b.wav'");
        File.Delete(At("a.wav"));
        File.Delete(At("b.wav"));
        Assert.Equal(0, _repo.RecoverTrash());
        Assert.Equal([moved, broken], Left());
        Assert.Empty(Journal());
    }

    [Fact]
    public async Task PlaceOfAnInterruptedFile()
    {
        await Interrupted("cd/a.wav");
        var path = At("cd/a.wav");
        var identity = FileIdentity.Read(path);
        Assert.Equal(TrashPlace.Same, TrashJournal.Look(path, identity));
        Replace(path);
        Assert.Equal(TrashPlace.Other, TrashJournal.Look(path, identity));
        File.Delete(path);
        Assert.Equal(TrashPlace.Gone, TrashJournal.Look(path, identity));
        Assert.Equal(TrashPlace.DiskUnavailable, TrashJournal.Look(path, identity!.Value with { Volume = 7 }));
        Directory.Delete(At("cd"));
        Assert.Equal(TrashPlace.Unclear, TrashJournal.Look(path, identity)); // папку могли переименовать
    }

    /// <summary>Перенумерация идёт после каждого файла: на большом плейлисте она не должна занимать секунды (было 14 с на 25 000).</summary>
    [Fact]
    public void RemovalFromHugePlaylistIsFast()
    {
        var list = _repo.CreatePlaylist("большой");
        Execute($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 25000)
            INSERT INTO tracks (file_path, title, duration, format, file_size, date_added) SELECT '/big/' || i || '.mp3', 't', 1, 'MP3', 1, 1 FROM n;
            INSERT INTO playlist_tracks (playlist_id, track_id, position) SELECT {list}, id, ROW_NUMBER() OVER (ORDER BY id) - 1 FROM tracks;
            """);
        var ids = _repo.PlaylistOwnTrackIds(list);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _repo.RemoveTrashed([new TrashRow(ids[100], _repo.TrackById(ids[100])!.FilePath, null, null, null, null)]);
        Assert.InRange(watch.ElapsedMilliseconds, 0, 3000);
        Assert.Equal(ids.Where((_, i) => i != 100), _repo.PlaylistOwnTrackIds(list));
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT MAX(position) FROM playlist_tracks";
        Assert.Equal(24_998L, cmd.ExecuteScalar());
    }

    /// <summary>Записи не удаляются — следующие файлы не уходят, а ушедший закончит следующий запуск.</summary>
    [Fact]
    public async Task DatabaseFailureStopsTheRestAndIsFinishedLater()
    {
        long a = Add(Make("a.mp3")), b = Add(Make("b.mp3"));
        Execute("CREATE TRIGGER boom BEFORE DELETE ON tracks BEGIN SELECT RAISE(ABORT, 'boom'); END");
        var outcome = await Move(a, b);
        Assert.Equal(["a.mp3"], _trash.Moved);
        Assert.Equal([TrashReason.Cancelled], Reasons(outcome.Failures));
        Execute("DROP TRIGGER boom");
        Assert.Equal(1, _repo.RecoverTrash());
        Assert.True(_repo.TrackById(a)!.IsMissing);
        Assert.False(_repo.TrackById(b)!.IsMissing);
    }

    /// <summary>Журнал не записывается — файл не трогаем.</summary>
    [Fact]
    public async Task WithoutJournalNothingIsMoved()
    {
        var id = Add(Make("a.mp3"));
        Execute("CREATE TRIGGER boom BEFORE INSERT ON win_trash_journal BEGIN SELECT RAISE(ABORT, 'boom'); END");
        var outcome = await Move(id);
        Assert.Empty(_trash.Moved);
        Assert.Contains("boom", Assert.Single(outcome.Failures).Text);
        Assert.Null(outcome.DatabaseError);
        Assert.Equal([id], Left());
    }

    /// <summary>Записи перечитываются, только если базу менял кто-то ещё: на большой медиатеке это секунды на каждый файл.</summary>
    [Fact]
    public async Task OwnRemovalsDoNotRereadTheLibrary()
    {
        long one = Add(Make("one.wav")), two = Add(Make("two.wav"));
        var plan = await Plan(one);
        var index = _repo.TrashRows();
        _repo.BeginTrash(plan.Items[0], index);
        Assert.Equal([one], _repo.FinishTrash(plan.Items[0].DiskPath, plan.Items[0].Rows, index));
        Assert.Same(index, _repo.TrashRows(index));
        Assert.Equal([two], index.Rows([At("one.wav"), At("two.wav")], []).Select(r => r.Id));
        Execute($"UPDATE tracks SET title = 'x' WHERE id = {two}");
        Assert.NotSame(index, _repo.TrashRows(index));
    }

    /// <summary>№3: запись уходит сразу за своим файлом, а не после всей пачки.</summary>
    [Fact]
    public async Task RecordLeavesRightAfterItsFile()
    {
        long one = Add(Make("one.wav")), two = Add(Make("two.wav"));
        long[]? during = null;
        _trash.Before = name => { if (name == "two.wav") during = Left(); };
        await Move(one, two);
        Assert.Equal<long>([two], during!);
        Assert.Empty(Left());
    }

    // ── Нагрузка ─────────────────────────────────────────────────────────────

    [Fact]
    public void ManyFilesWithTheSameNameAreFast()
    {
        var index = new TrashRowIndex(Enumerable.Range(0, 10_000).Select(i => new TrashRowIndex.Source(new(i, At($"{i}/01.flac"), null, null), false)), "t");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var n = 0; n < 500; n++) Assert.Equal([n], index.Rows([At($"{n}/01.flac")], []).Select(r => r.Id));
        Assert.True(watch.Elapsed.TotalSeconds < 10, $"{watch.Elapsed}");
    }
}

/// <summary>Настоящая Корзина Windows — эти тесты прогоняет облако; на Mac они пропускаются.</summary>
public sealed class WindowsTrashTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-recycle-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Make(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "DONSKIKH " + Guid.NewGuid());
        return path;
    }

    [SupportedOSPlatform("windows")]
    private static TrashMove Move(string path, FileIdentity? expected = null, Func<TrashObstacle?>? last = null) =>
        new WindowsTrash().Move(path, expected ?? FileIdentity.Read(path) ?? default, last ?? (() => null));

    /// <summary>Убрать за собой: файл Корзины и его описание ($R… и $I…).</summary>
    private static void Forget(string location)
    {
        File.Delete(location);
        File.Delete(Path.Combine(Path.GetDirectoryName(location)!, "$I" + Path.GetFileName(location)[2..]));
    }

    [PlatformFact(only: "windows")]
    [SupportedOSPlatform("windows")]
    public void FileGoesToTheRecycleBinAndCanBeRead()
    {
        foreach (var name in new[] { "обычный.mp3", "й двумя знаками.mp3".Normalize(NormalizationForm.FormD), "только чтение.mp3" })
        {
            var path = Make(name);
            var text = File.ReadAllText(path);
            if (name.StartsWith("только", StringComparison.Ordinal)) File.SetAttributes(path, FileAttributes.ReadOnly);
            var result = Move(path);
            Assert.True(result.Moved, $"{name}: {result.Reason} {result.Detail}");
            Assert.False(File.Exists(path));
            Assert.Contains("$Recycle.Bin", result.Location!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(text, File.ReadAllText(result.Location!));
            File.SetAttributes(result.Location!, FileAttributes.Normal);
            Forget(result.Location!);
        }
    }

    [PlatformFact(only: "windows")]
    [SupportedOSPlatform("windows")]
    public void OpenFileStays()
    {
        var path = Make("занят.mp3");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(TrashReason.Busy, Move(path).Reason);
        Assert.True(File.Exists(path));
        Assert.Equal(TrashReason.NotFound, Move(Path.Combine(_dir, "нет.mp3")).Reason);
    }

    /// <summary>Что Windows показывает колбэку: элемент с одним путём.</summary>
    private sealed class Item(string path) : IShellItem
    {
        public int GetDisplayName(uint kind, out nint name) { name = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUni(path); return 0; }
        public int BindToHandler(nint context, ref Guid handler, ref Guid iid, out nint result) { result = 0; return -1; }
        public int GetParent(out IShellItem parent) { parent = null!; return -1; }
        public int GetAttributes(uint mask, out uint attributes) { attributes = 0; return -1; }
        public int Compare(IShellItem other, uint hint, out int order) { order = 0; return -1; }
    }

    private const uint ToTheBin = 0x80;

    /// <summary>Windows не обещает Корзину (нет места, нет Корзины) — удаление прерывается, а не становится безвозвратным.</summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public void DeletionWithoutRecycleBinIsAborted()
    {
        var path = Make("a.mp3");
        WindowsTrash.Sink New(Func<TrashObstacle?>? last = null) => new(FileIdentity.Read(path)!.Value, last ?? (() => null));
        var sink = New();
        Assert.True(sink.PreDeleteItem(0, new Item(path)) < 0);
        Assert.Equal(TrashReason.NoTrash, sink.Obstacle!.Reason);
        sink = New();
        Assert.Equal(0, sink.PreDeleteItem(ToTheBin, new Item(path)));
        sink.PostDeleteItem(ToTheBin, new Item(path), 0, null);
        Assert.False(sink.Recycled); // стёрт насовсем — «в Корзине» не скажем
        // Последняя проверка нашла лист CUE, отмену или сама сломалась — тоже «прервать».
        sink = New(() => new(TrashReason.Cancelled));
        Assert.True(sink.PreDeleteItem(ToTheBin, new Item(path)) < 0);
        Assert.Equal(TrashReason.Cancelled, sink.Obstacle!.Reason);
        Assert.True(New(() => throw new InvalidOperationException("сбой")).PreDeleteItem(ToTheBin, new Item(path)) < 0);
    }

    /// <summary>W10 №1: сверяется с подтверждённым отпечатком, а не два текущих между собой; и после чтения листов.</summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public void ReplacementIsAbortedAtTheLastQuestion()
    {
        var path = Make("a.mp3");
        void Replace() { File.WriteAllText(path + ".new", "замена"); File.Move(path + ".new", path, overwrite: true); }
        var sink = new WindowsTrash.Sink(FileIdentity.Read(path)!.Value, () => { Replace(); return null; });
        Assert.True(sink.PreDeleteItem(ToTheBin, new Item(path)) < 0);
        Assert.Equal(TrashReason.Changed, sink.Obstacle!.Reason);
        Assert.True(new WindowsTrash.Sink(FileIdentity.Read(path)!.Value, () => null).PreDeleteItem(ToTheBin, new Item(path + ".нет")) < 0);
    }

    [Theory]
    [InlineData(@"D:\$RECYCLE.BIN\S-1-5-21\$RABC.mp3", @"D:\$Recycle.Bin\S-1-5-21\$rabc.mp3", true, TrashReason.Other)]
    [InlineData(@"D:\$RECYCLE.BIN\S-1-5-21\$RABC.mp3", null, true, TrashReason.Other)]
    [InlineData(@"D:\Музыка\старый a.mp3", @"D:\$Recycle.Bin\S-1-5-21\$RABC.mp3", false, TrashReason.OtherFile)] // подтверждённый переименовали, ушла замена
    [InlineData(@"D:\$RECYCLE.BIN\S-1-5-21\$RXYZ.mp3", @"D:\$Recycle.Bin\S-1-5-21\$RABC.mp3", false, TrashReason.OtherFile)] // подтверждённый убрал кто-то другой
    [InlineData(null, @"D:\$Recycle.Bin\S-1-5-21\$RABC.mp3", false, TrashReason.Unconfirmed)]
    [SupportedOSPlatform("windows")]
    public void OpenHandleTellsWhichFileHasGone(string? held, string? named, bool ours, TrashReason reason)
    {
        var move = WindowsTrash.Verdict(held, named);
        Assert.Equal((ours, reason), (move.Moved, move.Reason));
        Assert.Equal(ours ? held : named, move.Location);
    }

    /// <summary>Настоящая Корзина: замена до переноса, отказ в последний момент и проверка, что файл держат от записи.</summary>
    [PlatformFact(only: "windows")]
    [SupportedOSPlatform("windows")]
    public void ReplacedOrRefusedFileStays()
    {
        var path = Make("a.mp3");
        var confirmed = FileIdentity.Read(path);
        Assert.Equal(TrashReason.Cancelled, Move(path, confirmed, () => new(TrashReason.Cancelled)).Reason);
        var asked = false;
        var moved = Move(path, confirmed, () =>
        {
            asked = true;
            Assert.Throws<IOException>(() => File.AppendAllText(path, "ещё")); // пока файл уходит, в него не записать
            return new(TrashReason.Cancelled);
        });
        Assert.True(asked && !moved.Moved, moved.Detail);
        Assert.Equal(confirmed, FileIdentity.Read(path));

        var kept = Path.Combine(_dir, "прежний.mp3");
        moved = Move(path, confirmed, () => { File.Move(path, kept); File.WriteAllText(path, "замена"); return null; });
        Assert.Equal(TrashReason.Changed, moved.Reason);
        Assert.Equal("замена", File.ReadAllText(path));
        Assert.Equal(TrashReason.Changed, Move(path, confirmed).Reason);
        Assert.True(File.Exists(path) && File.Exists(kept));
    }

    /// <summary>В файл сейчас пишут (редактор тегов): уходит, когда закончат, — но уже изменённым, значит, не уходит.</summary>
    [PlatformFact(only: "windows")]
    [SupportedOSPlatform("windows")]
    public void FileBeingWrittenIsBusy()
    {
        var path = Make("a.mp3");
        using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            Assert.Equal(TrashReason.Busy, Move(path).Reason);
        Assert.True(File.Exists(path));
    }

    [PlatformFact(only: "windows")]
    [SupportedOSPlatform("windows")]
    public void InterruptedMoveIsRecognised()
    {
        var path = Make("a.mp3");
        var identity = FileIdentity.Read(path);
        Assert.Equal(TrashPlace.Same, TrashJournal.Look(path, identity));
        File.Delete(path);
        Assert.Equal(TrashPlace.Gone, TrashJournal.Look(path, identity));
        Assert.Equal(TrashPlace.Unclear, TrashJournal.Look(Path.Combine(_dir, "нет такой папки", "a.mp3"), identity));
        // Под этой буквой другой диск; буквы нет совсем.
        Assert.Equal(TrashPlace.DiskUnavailable, TrashJournal.Look(path, identity!.Value with { Volume = identity.Value.Volume + 1 }));
        var letter = "ZYXWVUTSRQPONM".First(l => !Directory.Exists(l + @":\"));
        Assert.Equal(TrashPlace.DiskUnavailable, TrashJournal.Look(letter + @":\Музыка\a.mp3", identity));
    }

    [PlatformFact(only: "windows")]
    [SupportedOSPlatform("windows")]
    public void NetworkFileIsRefusedWithoutTouchingIt()
    {
        var track = new Track { Id = 1, FilePath = @"\\donskikh-no-such-server\share\a.mp3", Title = "a", Format = "MP3" };
        var plan = TrackTrash.Plan([track], [TrashRow.Of(track)], check: new WindowsTrash().Check);
        Assert.Equal([TrashReason.Network], plan.Refused.Select(f => f.Reason));
        Assert.Equal(TrashReason.Network, Move(track.FilePath).Reason);
    }

    [PlatformFact(only: "windows")]
    [SupportedOSPlatform("windows")]
    public void JunctionAndReplacementAreRecognised()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "cd"));
        var path = Make(Path.Combine("cd", "a.wav"));
        using (var make = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{_dir}\\link\" \"{_dir}\\cd\"") { CreateNoWindow = true })!)
            make.WaitForExit();
        var canon = new PathCanon();
        Assert.Equal(canon.Key(path), canon.Key(Path.Combine(_dir, "link", "A.WAV")));
        var before = FileIdentity.Read(path);
        var time = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path + ".new", File.ReadAllText(path));
        File.Move(path + ".new", path, overwrite: true);
        File.SetLastWriteTimeUtc(path, time);
        Assert.NotEqual(before, FileIdentity.Read(path)); // тот же размер и время, но файл другой
        Directory.Delete(Path.Combine(_dir, "link"));
    }
}

using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;
using Donskikh.Core.Tags;

namespace Donskikh.App.Tests;

/// <summary>
/// Аудит Codex 0.19.5, №4–6: удалённая метка не возвращается из файла, новая метка Serato не стирается записью, правка,
/// сделанная перед самым выходом, доходит до файла. Порядок событий задают крючки и барьеры, а не задержки.
/// </summary>
public sealed class CueTagsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-cuetags-").FullName;
    private readonly string _path;
    private LibraryService _library;

    public CueTagsTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "CueTags");
        _path = Path.Combine(_dir, "a.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), _path);
        _library = new LibraryService(Path.Combine(_dir, "l.sqlite"));
    }

    public void Dispose()
    {
        SeratoCueSync.BeforeRead.Value = SeratoCueSync.AfterRead.Value = SafeRewrite.BeforeReplace.Value = null;
        _library.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static CuePoint Hot(int slot, double start, string? name = null) => new() { Kind = CueKind.Hot, Slot = slot, Start = start, Name = name };

    private static MixStructure Structure() =>
        new(120, 0, 0.9, 0, 16, 112, null, 6, Enumerable.Repeat((byte)8, 64).ToArray(), Enumerable.Repeat((byte)9, 64).ToArray());

    /// <summary>Трек (130 с, с анализом), метки файла уже прочитаны.</summary>
    private async Task<Track> AddAsync(params CuePoint[] inFile)
    {
        if (inFile.Length > 0) SeratoTags.WriteCues(_path, inFile);
        var track = (await _library.Run(r =>
        {
            r.UpsertTrack(MetadataReader.Read(_path, null, 1) with { Duration = 130 });
            var id = r.TrackIdByPath(_path)!.Value;
            r.SaveAnalysis(id, new AnalysisValues(120, "Am", 0, 0, 128, -9, 0.9, 120, Structure()));
            return r.TrackById(id);
        }))!;
        await SeratoCueSync.ImportAsync(_library, track, required: true);
        return track;
    }

    private async Task<string> Library(Track t) => Text(await _library.Run(r => r.Cues(t.Id)));
    private string InFile() => Text(SeratoTags.ReadCues(_path, 0, strict: true));
    private static string Text(IEnumerable<CuePoint> cues) =>
        string.Join(" ", cues.OrderBy(c => c.Kind).ThenBy(c => c.Slot).Select(c => FormattableString.Invariant($"{(c.Kind == CueKind.Loop ? "L" : "")}{c.Slot}@{c.Start:0.###}")));

    /// <summary>Serato дописывает свою метку к тем, что в файле.</summary>
    private static void Outside(string path, params CuePoint[] add)
    {
        var all = SeratoTags.ReadCues(path, 0, strict: true).Where(c => add.All(a => a.Slot != c.Slot || a.Kind != c.Kind)).Concat(add).ToList();
        var was = File.GetLastWriteTimeUtc(path);
        var hook = SafeRewrite.BeforeReplace.Value;
        SafeRewrite.BeforeReplace.Value = null;
        SeratoTags.WriteCues(path, all);
        SafeRewrite.BeforeReplace.Value = hook;
        if (File.GetLastWriteTimeUtc(path) <= was) File.SetLastWriteTimeUtc(path, was.AddSeconds(1));
    }

    private static Action<string> Once(Action<string> action)
    {
        var done = 0;
        return path => { if (Interlocked.Exchange(ref done, 1) == 0) action(path); };
    }

    // ── №5: внешняя метка между чтением и заменой ────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeratoCueAddedDuringWriteIsKept(bool afterCopy)
    {
        var track = await AddAsync(Hot(0, 50));
        await _library.Run(r => r.SaveCue(Hot(1, 20) with { TrackId = track.Id }, 130, writeTags: true));
        var outside = Once(p => Outside(p, Hot(5, 70, "S")));
        if (afterCopy) SafeRewrite.BeforeReplace.Value = outside; else SeratoCueSync.AfterRead.Value = outside;
        await SeratoCueSync.WriteAsync(_library, track);
        Assert.Equal("0@50 1@20 5@70", InFile());
        Assert.Equal("0@50 1@20 5@70", await Library(track));
        Assert.False(await _library.Run(r => r.AreTagsBehind(track.Id)));
        Assert.Empty(Directory.GetFiles(_dir, ".donskikh-*"));
    }

    /// <summary>Время и размер файла прежние (FAT, «сохранять дату» в редакторах тегов) — содержимое другое.</summary>
    [Fact]
    public async Task OutsideChangeWithSameTimeAndSizeIsNotOverwritten()
    {
        var track = await AddAsync(Hot(0, 50));
        await _library.Run(r => r.SaveCue(Hot(1, 20) with { TrackId = track.Id }, 130));
        CountPasses();
        SafeRewrite.BeforeReplace.Value = Once(p =>
        {
            var was = FileStamp.Read(p);
            Outside(p, Hot(0, 51));
            File.SetLastWriteTimeUtc(p, was.ModifiedUtc);
            Assert.Equal(was, FileStamp.Read(p));
        });
        await SeratoCueSync.WriteAsync(_library, track);
        // Метку 0 подвинули в Serato, в плеере её не трогали — побеждает Serato, хотя дата и размер файла прежние.
        Assert.Equal("0@51 1@20", InFile());
        Assert.Equal("0@51 1@20", await Library(track));
        Assert.Equal(3, _passes); // два чтения перед записью и одно — для подтверждения
    }
    private int _passes;
    private void CountPasses() => SeratoCueSync.AfterRead.Value = _ => _passes++;

    /// <summary>Файл меняют без остановки: отказ, чужая версия цела, отметка «отстаёт» осталась.</summary>
    [Fact]
    public async Task EndlessOutsideChangesRefuseWrite()
    {
        var track = await AddAsync(Hot(0, 50));
        await _library.Run(r => r.SaveCue(Hot(1, 20) with { TrackId = track.Id }, 130, writeTags: true));
        var n = 0;
        SafeRewrite.BeforeReplace.Value = p => Outside(p, Hot(5, 60 + ++n));
        await Assert.ThrowsAsync<FileChangedException>(() => SeratoCueSync.WriteAsync(_library, track));
        Assert.Equal($"0@50 5@{60 + n}", InFile());
        Assert.True(await _library.Run(r => r.AreTagsBehind(track.Id)));
    }

    /// <summary>Правка тегов в плеере: метка Serato, записанная перед самой заменой, остаётся в файле и приходит в медиатеку.</summary>
    [Fact]
    public async Task TagEditKeepsAndLaterImportsOutsideCue()
    {
        var track = await AddAsync(Hot(0, 50));
        SafeRewrite.BeforeReplace.Value = Once(p => Outside(p, Hot(5, 70)));
        var edit = new TagEdit();
        edit.Values[TagField.Genre] = "House";
        var result = await _library.Run(r => TagEditing.Apply(r, [track], edit));
        Assert.Empty(result.Errors);
        Assert.Equal("0@50 5@70", InFile());
        using (var f = TagLib.File.Create(_path)) Assert.Equal("House", f.Tag.FirstGenre);
        await SeratoCueSync.ImportAsync(_library, track);
        Assert.Equal("0@50 5@70", await Library(track));
    }

    /// <summary>Метка Serato за концом трека (длина в медиатеке меньше) медиатеке не нужна, но из файла не пропадает.</summary>
    [Fact]
    public async Task CueBeyondKnownDurationStaysInFile()
    {
        var track = await AddAsync(Hot(0, 50), Hot(6, 140));
        await _library.Run(r => r.SaveCue(Hot(1, 20) with { TrackId = track.Id }, 130, writeTags: true));
        await SeratoCueSync.WriteAsync(_library, track);
        Assert.Equal("0@50 1@20 6@140", InFile());
        Assert.False(await _library.Run(r => r.AreTagsBehind(track.Id)));
    }

    // ── №4: удалённая метка ──────────────────────────────────────────────────

    /// <summary>«Границы и метки», запись в теги выключена: удалённая не возвращается, новая в той же ячейке — приходит.</summary>
    [Fact]
    public async Task CueDeletedInEditorStaysDeletedButNewOneInSameSlotComes()
    {
        var track = await AddAsync(Hot(0, 50), Hot(1, 60));
        await _library.Run(r => r.SaveBoundsAndHotCues(track.Id, null, null, [Hot(0, 50)], 130));
        Outside(_path, Hot(7, 80));
        await SeratoCueSync.ImportAsync(_library, track);
        Assert.Equal("0@50 7@80", await Library(track));
        // Перезапуск: запрет — в медиатеке, а не в памяти.
        _library.Dispose();
        _library = new LibraryService(Path.Combine(_dir, "l.sqlite"));
        Outside(_path, Hot(6, 90));
        await SeratoCueSync.ImportAsync(_library, track);
        Assert.Equal("0@50 6@90 7@80", await Library(track));
        Outside(_path, Hot(1, 65, "новая"));
        await SeratoCueSync.ImportAsync(_library, track);
        Assert.Equal("0@50 1@65 6@90 7@80", await Library(track));
    }

    /// <summary>Передвинутая, а потом удалённая: в файле осталось прежнее место — оно тоже не возвращается.</summary>
    [Fact]
    public async Task MovedThenDeletedCueDoesNotReturnAtOldPlace()
    {
        var track = await AddAsync(Hot(0, 50));
        await _library.Run(r => r.SaveCue(Hot(0, 55) with { TrackId = track.Id }, 130));
        await _library.Run(r => r.DeleteCue(track.Id, CueKind.Hot, 0));
        Outside(_path, Hot(3, 80));
        await SeratoCueSync.ImportAsync(_library, track);
        Assert.Equal("3@80", await Library(track));
    }

    /// <summary>Метка появилась, пока окно «Границы и метки» открыто: сохранение её не удаляет.</summary>
    [Fact]
    public async Task EditorKeepsCueThatAppearedWhileOpen()
    {
        var track = await AddAsync(Hot(0, 50), Hot(1, 60));
        var known = await _library.Run(r => r.Cues(track.Id));
        Outside(_path, Hot(4, 80));
        await SeratoCueSync.ImportAsync(_library, track);
        await _library.Run(r => r.SaveBoundsAndHotCues(track.Id, null, null, [Hot(0, 50)], 130, known: known));
        Assert.Equal("0@50 4@80", await Library(track));
    }

    /// <summary>Авторасстановка обгоняет отложенную запись панели: файл ещё со старой меткой и уже изменён снаружи.</summary>
    [Fact]
    public async Task AutoCuesBeforeDelayedWriteDoNotReturnDeleted()
    {
        var track = await AddAsync(Hot(0, 50), Hot(1, 60));
        await _library.Run(r => r.DeleteCue(track.Id, CueKind.Hot, 1, writeTags: true));
        Outside(_path, Hot(7, 80));
        var report = await AutoCuePlacer.PlaceAsync(_library, [track.Id], writeTags: true);
        Assert.Equal(3, report.Placed);
        Assert.Equal("0@50 1@0 2@16 3@112 7@80", await Library(track));
        Assert.Equal("0@50 1@0 2@16 3@112 7@80", InFile());
        Assert.Empty(await _library.Run(r => r.RemovedCues(track.Id)));
    }

    /// <summary>Экспорт в Serato с записью меток — тот же запрет.</summary>
    [Fact]
    public async Task ExportDoesNotReturnDeleted()
    {
        var track = await AddAsync(Hot(0, 50), Hot(1, 60));
        await _library.Run(r =>
        {
            r.DeleteCue(track.Id, CueKind.Hot, 1);
            r.ReplacePlaylistEntries(r.CreatePlaylist("P"), [track.Id]);
        });
        Outside(_path, Hot(7, 80));
        var snapshot = await _library.Run(r => DJLibrarySnapshot.Make(r, includeWholeLibrary: false));
        Assert.Equal((1, 0, 0), await MainWindow.WriteSeratoCuesAsync(_library, snapshot));
        Assert.Equal("0@50 7@80", InFile());
        Assert.Equal("0@50 7@80", await Library(track));
    }

    /// <summary>Удалили, пока файл писался: метка попала в файл, но запрет и отметка «отстаёт» остались — следующая запись убирает.</summary>
    [Fact]
    public async Task CueDeletedDuringWriteIsRemovedByNextWrite()
    {
        var track = await AddAsync();
        await _library.Run(r => r.SaveCue(Hot(2, 30) with { TrackId = track.Id }, 130, writeTags: true));
        SafeRewrite.BeforeReplace.Value = Once(_ => _library.Run(r => r.DeleteCue(track.Id, CueKind.Hot, 2, writeTags: true)).GetAwaiter().GetResult());
        await SeratoCueSync.WriteAsync(_library, track);
        Assert.Equal("2@30", InFile());
        Assert.True(await _library.Run(r => r.AreTagsBehind(track.Id)));
        Assert.Equal("", await Library(track));
        await SeratoCueSync.WriteAsync(_library, track, onlyIfBehind: true);
        Assert.Equal("", InFile());
        Assert.Equal("", await Library(track));
        Assert.False(await _library.Run(r => r.AreTagsBehind(track.Id)));
    }

    /// <summary>Трек убрали из медиатеки, пока запись ждала: метки в файле остаются.</summary>
    [Fact]
    public async Task RemovedTrackKeepsCuesInFile()
    {
        var track = await AddAsync(Hot(0, 50));
        await _library.Run(r => r.RemoveTracks([track.Id]));
        await SeratoCueSync.WriteAsync(_library, track);
        Assert.Equal("0@50", InFile());
    }

    // ── №6: выход и перезапуск ───────────────────────────────────────────────

    private async Task<PlayerController> PlayerAsync()
    {
        await _library.Run(r => r.SetSetting("win.writeCuesToTags", "1"));
        var player = new PlayerController(_dir);
        await player.AttachAsync(_library, []);
        return player;
    }

    /// <summary>Закрытие сразу после правки: медиатека ещё занята, диспетчер ничего не выполнил — метка всё равно в файле.</summary>
    [AvaloniaFact]
    public async Task ClosingRightAfterEditWritesCue()
    {
        var track = await AddAsync(Hot(0, 50));
        using var player = await PlayerAsync();
        Assert.True(player.WritesCueTags(track));
        using var free = new ManualResetEventSlim();
        var busy = _library.Run(_ => free.Wait());
        var saved = _library.Run(r => r.DeleteCue(track.Id, CueKind.Hot, 0, writeTags: true));
        player.CuesChanging(track, saved);
        var exit = Task.Run(player.TakePendingTagWrites());
        Assert.True(SpinWait.SpinUntil(() => CriticalWork.Names.Contains($"метки трека #{track.Id}"), TimeSpan.FromMinutes(1)));
        Assert.False(exit.IsCompleted);
        free.Set();
        // Поток окна не отдаётся: так его держит закрытие.
#pragma warning disable xUnit1031
        Assert.True(exit.Wait(TimeSpan.FromMinutes(1)));
#pragma warning restore xUnit1031
        await busy;
        Assert.Equal("", InFile());
        Assert.False(await _library.Run(r => r.AreTagsBehind(track.Id)));
    }

    /// <summary>Файл занят до самого выхода: после перезапуска удалённая не возвращается, метки дописываются.</summary>
    [AvaloniaFact]
    public async Task BusyFileIsWrittenAfterRestart()
    {
        var track = await AddAsync(Hot(0, 50), Hot(1, 60));
        using var player = await PlayerAsync();
        var saved = _library.Run(r => r.DeleteCue(track.Id, CueKind.Hot, 1, writeTags: true));
        player.CuesChanging(track, saved);
        using (new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) await Task.Run(player.TakePendingTagWrites());
        player.Dispose();
        Assert.Equal("0@50 1@60", InFile());
        _library.Dispose();

        _library = new LibraryService(Path.Combine(_dir, "l.sqlite"));
        Outside(_path, Hot(7, 80));
        using var again = await PlayerAsync();
        await again.TagWritesResumed;
        Assert.Equal("0@50 7@80", InFile());
        Assert.Equal("0@50 7@80", await Library(track));
        Assert.Empty(await _library.Run(r => r.TracksWithTagsBehind()));
    }

    /// <summary>Запись в теги выключена — дозапись файлы не трогает.</summary>
    [AvaloniaFact]
    public async Task NothingIsResumedWhenWritingIsOff()
    {
        var track = await AddAsync(Hot(0, 50));
        await _library.Run(r => r.DeleteCue(track.Id, CueKind.Hot, 0, writeTags: true));
        using var player = new PlayerController(_dir);
        await player.AttachAsync(_library, []);
        await player.TagWritesResumed;
        Assert.Equal("0@50", InFile());
    }

    /// <summary>То же через настоящую панель звучащего трека.</summary>
    [AvaloniaFact]
    public async Task PanelEditThenExit()
    {
        var track = await AddAsync();
        using var player = await PlayerAsync();
        player.PlayList([track], 0);
        var watch = Stopwatch.StartNew();
        while (!player.IsLoaded && watch.ElapsedMilliseconds < 3000) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        Assert.SkipUnless(player.IsLoaded, "нет звукового устройства");
        player.SetHotCue(3, 0.5);
        Assert.Equal("3@0.5", Text(player.Cues));
        await Task.Run(player.TakePendingTagWrites());
        Assert.Equal("3@0.5", InFile());
    }
}

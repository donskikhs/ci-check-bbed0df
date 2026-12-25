using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>«Расставить hot cue…» (Mac 1.1.17): расстановка по медиатеке и файлам, окно, панель звучащего трека.</summary>
public sealed class AutoCuesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-autocues-").FullName;
    private LibraryService? _library;

    public AutoCuesTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "AutoCues");
    }

    public void Dispose()
    {
        _library?.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // 120 BPM: такт 2 с, 64 такта = 128 с; вступление до 16 с, концовка с 112 с — части 0, 16, 112.
    private static MixStructure Structure() =>
        new(120, 0, 0.9, 0, 16, 112, null, 6, Enumerable.Repeat((byte)8, 64).ToArray(), Enumerable.Repeat((byte)9, 64).ToArray());

    private LibraryService Library => _library ??= new LibraryService(Path.Combine(_dir, "auto.sqlite"));

    private string Copy(string fixture, string name)
    {
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), path);
        return path;
    }

    /// <summary>Трек с файлом (длина в базе — 130 с, чтобы части поместились) и, если нужно, анализом.</summary>
    private Task<long> AddAsync(string path, bool analyzed = true) => Library.Run(r =>
    {
        r.UpsertTrack(MetadataReader.Read(path, null, 1) with { Duration = 130 });
        var id = r.TrackIdByPath(path)!.Value;
        if (analyzed) r.SaveAnalysis(id, new AnalysisValues(120, "Am", 0, 0, 128, -9, 0.9, 120, Structure()));
        return id;
    });

    private Task<IReadOnlyList<CuePoint>> CuesAsync(long id) => Library.Run(r => r.Cues(id));

    private static CuePoint Hot(long id, int slot, double start, string? name = null) =>
        new() { TrackId = id, Kind = CueKind.Hot, Slot = slot, Start = start, Name = name };

    [Theory]
    [InlineData("tone.mp3")]
    [InlineData("tone.flac")]
    public async Task PlacesCuesWritesTagsAndDoesNotLookLikeChangedFile(string fixture)
    {
        var path = Copy(fixture, fixture);
        var id = await AddAsync(path);
        var steps = new List<int>();
        var told = new List<long>();
        var report = await AutoCuePlacer.PlaceAsync(Library, [id, id], writeTags: true, new Steps(steps), t => { told.Add(t); return Task.CompletedTask; });
        Assert.Equal(new AutoCuesReport(Placed: 3, TracksWithNewCues: 1), report);
        Assert.Equal([0, 16, 112], (await CuesAsync(id)).Select(c => c.Start));
        Assert.Equal([0, 16, 112], SeratoTags.ReadCues(path, id).Select(c => c.Start));
        Assert.Equal([0, 1], steps);
        Assert.Equal([id], told);
        // Файл изменили мы сами: размер и время в медиатеке новые, перечитывать метки не нужно.
        var info = new FileInfo(path);
        var track = (await Library.Run(r => r.TrackById(id)))!;
        Assert.Equal(info.Length, track.FileSize);
        Assert.False(await Library.Run(r => r.NeedsSeratoImport(id, info.LastWriteTimeUtc)));
        // Повтор ничего не добавляет.
        Assert.Equal(new AutoCuesReport(), await AutoCuePlacer.PlaceAsync(Library, [id], writeTags: true));
    }

    [Fact]
    public async Task SeratoCuesFromFileAndAuthorCuesKeepTheirPads()
    {
        var path = Copy("tone.mp3", "serato.mp3");
        SeratoTags.WriteCues(path, [Hot(0, 1, 50, "из Serato") with { Color = "123456" }]);
        var id = await AddAsync(path);
        await Library.Run(r => r.SaveCue(Hot(id, 0, 16.1, "моя"), 130)); // почти на начале основной части
        var report = await AutoCuePlacer.PlaceAsync(Library, [id], writeTags: true);
        Assert.Equal(2, report.Placed);
        var cues = await CuesAsync(id);
        Assert.Equal([(0, 16.1, "моя"), (1, 50, "из Serato"), (2, 0, "Вступление"), (3, 112, "Концовка")], cues.Select(c => (c.Slot, c.Start, c.Name!)));
        Assert.Equal(CueOrigin.Serato, cues[1].Origin);
        Assert.Equal("123456", SeratoTags.ReadCues(path, id).Single(c => c.Slot == 1).Color);
    }

    /// <summary>Микс на часы звуком не читается (память), метки ставятся по частям.</summary>
    [Fact]
    public async Task HoursLongMixGetsCuesByParts()
    {
        var id = await AddAsync(Copy("tone.mp3", "mix.mp3"));
        await Library.Run(r => r.SaveAnalysis(id, new AnalysisValues(120, "Am", 0, 0, 7200, -9, 0.9, 120, Structure() with
        {
            FadeStart = 7100, Bars = Enumerable.Repeat((byte)8, 3600).ToArray(), Bass = Enumerable.Repeat((byte)9, 3600).ToArray(),
        })));
        await Library.Run(r => r.UpsertTrack(r.TrackById(id)! with { Duration = 7200 }));
        var report = await AutoCuePlacer.PlaceAsync(Library, [id], writeTags: false);
        Assert.True(report.Placed >= 3);
        Assert.Contains(await CuesAsync(id), c => Math.Abs(c.Start - 7100) < 1);
    }

    [Fact]
    public async Task WithoutCheckmarkFileIsUntouched()
    {
        var path = Copy("tone.mp3", "a.mp3");
        var id = await AddAsync(path);
        var before = File.ReadAllBytes(path);
        Assert.Equal(3, (await AutoCuePlacer.PlaceAsync(Library, [id], writeTags: false)).Placed);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task CountsWhatWasSkippedAndWhy()
    {
        var plain = await AddAsync(Copy("tone.mp3", "без анализа.mp3"), analyzed: false);
        var full = await AddAsync(Copy("tone.mp3", "занят.mp3"));
        await Library.Run(r => { for (var i = 0; i < 8; i++) r.SaveCue(Hot(full, i, 60 + i), 130); });
        var gone = Copy("tone.mp3", "нет файла.mp3");
        var missing = await AddAsync(gone);
        File.Delete(gone);
        var wav = await AddAsync(Copy("tone.wav", "c.wav")); // в WAV метки Serato не пишутся — это не ошибка
        var image = Copy("tone.flac", "образ.flac");
        var cue = await Library.Run(r =>
        {
            var virtualPath = image + "#cue01";
            r.UpsertTrack(new Track { FilePath = virtualPath, Title = "1", Format = "FLAC", Duration = 130, MediaPath = image, CuePath = "/x.cue", CueStart = 0 });
            var id = r.TrackIdByPath(virtualPath)!.Value;
            r.SaveAnalysis(id, new AnalysisValues(120, "Am", 0, 0, 128, -9, 0.9, 120, Structure()));
            return id;
        });
        var report = await AutoCuePlacer.PlaceAsync(Library, [plain, full, missing, wav, cue, 424_242], writeTags: true);
        Assert.Equal(new AutoCuesReport(Placed: 3, TracksWithNewCues: 1, NotAnalyzed: 1, NoFreePads: 1, Unavailable: 1), report);
        // У недоступного файла могли быть метки Serato — ячейки не заняты.
        foreach (var id in new[] { plain, missing, cue }) Assert.Empty(await CuesAsync(id));
        Assert.Equal(8, (await CuesAsync(full)).Count);
    }

    [Fact]
    public async Task CancelStopsBetweenTracks()
    {
        var a = await AddAsync(Copy("tone.mp3", "a.mp3"));
        var b = await AddAsync(Copy("tone.mp3", "b.mp3"));
        using var cts = new CancellationTokenSource();
        var report = await AutoCuePlacer.PlaceAsync(Library, [a, b], writeTags: true, placed: _ => { cts.Cancel(); return Task.CompletedTask; }, ct: cts.Token);
        Assert.Equal(1, report.TracksWithNewCues);
        Assert.Equal(3, SeratoTags.ReadCues((await Library.Run(r => r.TrackById(a)))!.FilePath, a).Count); // начатый трек дописан
        Assert.Empty(await CuesAsync(b));
    }

    /// <summary>Метки, поставленные в Serato после прошлого чтения файла, запись из медиатеки не стирает.</summary>
    [Fact]
    public async Task WritingTagsFirstTakesNewSeratoCues()
    {
        var path = Copy("tone.mp3", "a.mp3");
        var id = await AddAsync(path);
        var track = (await Library.Run(r => r.TrackById(id)))!;
        await SeratoCueSync.ImportAsync(Library, track);
        await Library.Run(r => r.SaveCue(Hot(id, 0, 5), 130));
        SeratoTags.WriteCues(path, [Hot(id, 4, 70)]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        await SeratoCueSync.WriteAsync(Library, track);
        Assert.Equal([5, 70], SeratoTags.ReadCues(path, id).OrderBy(c => c.Slot).Select(c => c.Start));
    }

    private sealed class Steps(List<int> list) : IProgress<int> { public void Report(int value) => list.Add(value); }

    private static async Task<MainWindow> OpenAsync()
    {
        var window = new MainWindow(new StartupOptions(null, false, null, 5));
        window.Show();
        await TesterFeedback0191Tests.WaitUntil(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == 5, "строки");
        return window;
    }

    /// <summary>Окно: итог словами, галочка запоминается; по умолчанию — как общая настройка записи меток (выключена).</summary>
    [AvaloniaFact]
    public async Task WindowShowsResultAndRemembersCheckmark()
    {
        var window = await OpenAsync();
        var tracks = window.AllTracks.Take(2).ToList();
        var auto = (await window.CreateAutoCuesWindowAsync(tracks))!;
        auto.Show(window);
        Assert.False(auto.WriteTagsForTest);
        auto.WriteTagsForTest = true;
        await auto.RunAsync();
        Assert.NotNull(auto.Report);
        Assert.Contains(L.F("Поставлено меток: {0}, треков: {1}.", auto.Report.Placed, auto.Report.TracksWithNewCues), auto.ResultTextForTest);
        Assert.Equal(2, auto.Report.NotAnalyzed + auto.Report.Unavailable);
        await auto.RunAsync(); // «Готово»
        Assert.False(auto.IsVisible);
        var again = (await window.CreateAutoCuesWindowAsync(tracks))!;
        Assert.True(again.WriteTagsForTest);
        window.Close();
    }

    [AvaloniaFact]
    public async Task ClosingWindowCancelsWork()
    {
        var started = new TaskCompletionSource<CancellationToken>();
        var auto = new AutoCuesWindow(3, false, _ => { }, async (_, _, ct) =>
        {
            started.SetResult(ct);
            await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { });
            return new AutoCuesReport(1, 1);
        });
        auto.Show();
        var run = auto.RunAsync();
        var token = await started.Task;
        Assert.False(token.IsCancellationRequested);
        auto.Close();
        Assert.True(token.IsCancellationRequested);
        await run;
        Assert.Null(auto.Report);
    }

    /// <summary>Метки звучащего трека появляются на панели, «Нач.» петли не сбрасывается.</summary>
    [AvaloniaFact]
    public async Task StopAfterTrackPlayingTrackPanelShowsNewCues()
    {
        var window = await OpenAsync();
        var path = Copy("tone.mp3", "Играет.mp3");
        var id = (await window.ImportDroppedAsync([path]))[0];
        var player = window.Player!;
        player.PlayList([window.AllTracks.First(t => t.Id == id)], 0);
        var watch = Stopwatch.StartNew();
        while (!player.IsLoaded && watch.ElapsedMilliseconds < 3000) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        Assert.SkipUnless(player.IsLoaded, "нет звукового устройства");
        for (var settle = Stopwatch.StartNew(); settle.ElapsedMilliseconds < 500;) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        player.MarkLoopIn();
        var loopIn = player.LoopIn;
        await window.Library!.Run(r => r.ImportCues([Hot(id, 2, 0.1)], id, 1));
        await player.CuesAddedForAsync(id + 1000); // чужой трек панель не трогает
        Assert.Empty(player.Cues);
        await player.CuesAddedForAsync(id);
        Assert.Equal(2, Assert.Single(player.Cues).Slot);
        Assert.Equal(loopIn, player.LoopIn);
        Assert.NotNull(loopIn);
        player.Stop();
        window.Close();
    }
}

using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using Donskikh.Core.Sound;

namespace Donskikh.App.Tests;

/// <summary>Служба проверки качества, меню, колонка и окно «Спектр» — перенос QualityCheck116Tests и проверки окна Windows.</summary>
public sealed class QualityCheckTests : IDisposable
{
    private static readonly QualityResult Suspicious = new(QualityVerdict.Suspicious, 16_100, 128);
    private static readonly QualityResult Genuine = new(QualityVerdict.Genuine, 20_300, 320);
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-qc-").FullName;

    public QualityCheckTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UiTest");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Fixture(params string[] name) => Path.Combine([AppContext.BaseDirectory, "Fixtures", .. name]);

    /// <summary>Медиатека с копиями одного короткого файла; сама проверка подменяется.</summary>
    private async Task<(LibraryService Library, IReadOnlyList<Track> Tracks)> LibraryAsync(int count)
    {
        var music = Path.Combine(_dir, "music");
        Directory.CreateDirectory(music);
        for (var i = 0; i < count; i++) File.Copy(Fixture(i % 2 == 0 ? "tone.mp3" : "tone.flac"), Path.Combine(music, $"t{i}{(i % 2 == 0 ? ".mp3" : ".flac")}"));
        var library = new LibraryService(Path.Combine(_dir, "service.sqlite"));
        await library.Scan(i => i.ImportFolder(music));
        return (library, (await library.Run(r => r.AllTracks())).OrderBy(t => t.FilePath, StringComparer.Ordinal).ToList());
    }

    private static Task<QualityResult?[]> Saved(LibraryService library) =>
        library.Run(r => r.AllTracks().OrderBy(t => t.FilePath, StringComparer.Ordinal).Select(t => t.Quality).ToArray());

    private static Task Finish(Task work) => work.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

    private static async Task Until(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > 20_000) throw new TimeoutException(what);
            await Task.Delay(5);
        }
    }

    private static async Task UntilUi(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (watch.ElapsedMilliseconds > 20_000) throw new TimeoutException(what);
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    // ── Служба ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SavesResultsWithProgressAndTwoAtATime()
    {
        var (library, tracks) = await LibraryAsync(6);
        using var _ = library;
        File.Delete(tracks[5].FilePath); // диск отключён: в медиатеке есть, файла нет
        var service = new QualityCheckService(library);
        int now = 0, most = 0;
        var priorities = new System.Collections.Concurrent.ConcurrentBag<ThreadPriority>();
        service.Measure = (t, _) =>
        {
            var n = Interlocked.Increment(ref now);
            lock (priorities) most = Math.Max(most, n);
            priorities.Add(Thread.CurrentThread.Priority);
            Thread.Sleep(40);
            Interlocked.Decrement(ref now);
            return t.IsLosslessFormat ? Genuine : Suspicious;
        };
        var progress = new System.Collections.Concurrent.ConcurrentQueue<QualityCheckService.Progress?>();
        service.ProgressChanged += progress.Enqueue;
        var updated = new System.Collections.Concurrent.ConcurrentBag<long>();
        service.TrackChecked += updated.Add;
        service.Check(tracks.Select(t => t.Id).Append(tracks[0].Id)); // повтор в выделении — один раз
        Assert.True(service.IsRunning);
        await Finish(service.Completion);

        Assert.False(service.IsRunning);
        Assert.Equal(new QualityCheckService.Summary(Checked: 5, Suspicious: 3, Unavailable: 1, ByCommand: true), service.LastSummary);
        Assert.Equal(new[] { Suspicious, Genuine, Suspicious, Genuine, Suspicious, null }.AsEnumerable(), await Saved(library));
        Assert.Equal(tracks.Take(5).Select(t => t.Id).Order(), updated.Order());
        Assert.InRange(most, 1, QualityCheckService.Concurrency);
        Assert.All(priorities, p => Assert.Equal(ThreadPriority.Normal, p)); // ниже — сборка мусора останавливает звук (BackgroundThreads)
        Assert.Null(progress.Last());
        Assert.Equal((6, 6), (progress.ToArray()[^2]!.Processed, progress.ToArray()[^2]!.Total));
    }

    [Fact]
    public async Task UnreadableFileIsCountedAndNotSaved()
    {
        var (library, tracks) = await LibraryAsync(1);
        using var _ = library;
        File.WriteAllText(tracks[0].FilePath, "not audio"); // чтение — настоящее
        var service = new QualityCheckService(library);
        service.Check([tracks[0].Id]);
        await Finish(service.Completion);
        Assert.Equal(1, service.LastSummary!.Failed);
        Assert.Null((await Saved(library))[0]);
    }

    [Fact]
    public async Task CancelStopsReadingAndPausesAutomaticMode()
    {
        var (library, tracks) = await LibraryAsync(8);
        using var _ = library;
        var ids = tracks.Select(t => t.Id).ToList();
        var service = new QualityCheckService(library);
        var started = 0;
        service.Measure = (_, ct) =>
        {
            Interlocked.Increment(ref started);
            ct.WaitHandle.WaitOne(20_000);
            ct.ThrowIfCancellationRequested();
            return Genuine;
        };
        service.CheckUnchecked(ids);
        await Until(() => Volatile.Read(ref started) == QualityCheckService.Concurrency, "проверка началась");
        var watch = Stopwatch.StartNew();
        service.Cancel();
        await Finish(service.Completion);
        Assert.True(watch.ElapsedMilliseconds < 5_000);
        Assert.Equal(QualityCheckService.Concurrency, started); // ждавшие не начинались
        Assert.True(service.LastSummary!.Cancelled);
        Assert.All(await Saved(library), Assert.Null);

        // «При анализе» само не возобновляется; команда снимает паузу.
        service.Measure = (_, _) => Genuine;
        service.CheckUnchecked(ids);
        Assert.False(service.IsRunning);
        service.Check([ids[7]]);
        await Finish(service.Completion);
        Assert.False(service.IsAutomaticPaused);
        Assert.Equal(Genuine, (await Saved(library))[7]);
    }

    [Fact]
    public async Task AutomaticModeSkipsCheckedAndJoinsTheRunningQueue()
    {
        var (library, tracks) = await LibraryAsync(3);
        using var _ = library;
        await library.Run(r => r.SaveQuality(tracks[0], Genuine));
        var service = new QualityCheckService(library);
        using var gate = new ManualResetEventSlim();
        var calls = 0;
        service.Measure = (_, _) => { Interlocked.Increment(ref calls); gate.Wait(20_000); return Suspicious; };
        service.CheckUnchecked([tracks[0].Id, tracks[1].Id]);
        await Until(() => Volatile.Read(ref calls) == 1, "первый файл");
        var run = service.Completion;
        service.CheckUnchecked([tracks[2].Id]);
        gate.Set();
        await Finish(run);
        Assert.Equal(2, service.LastSummary!.Checked); // одним проходом
        Assert.False(service.LastSummary.ByCommand);
        Assert.Equal(new[] { Genuine, Suspicious, Suspicious }.AsEnumerable(), await Saved(library));
        service.Check([tracks[0].Id]); // по команде — заново
        await Finish(service.Completion);
        Assert.Equal(Suspicious, (await Saved(library))[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResultOfAReplacedFileIsDropped(bool replace)
    {
        var (library, tracks) = await LibraryAsync(1);
        using var _ = library;
        var service = new QualityCheckService(library)
        {
            Measure = (t, _) =>
            {
                if (replace) File.AppendAllBytes(t.FilePath, new byte[4096]);
                return Suspicious;
            },
        };
        service.Check([tracks[0].Id]);
        await Finish(service.Completion);
        Assert.Equal(replace ? null : Suspicious, (await Saved(library))[0]);
        Assert.Equal(replace ? 1 : 0, service.LastSummary!.Changed);
    }

    /// <summary>
    /// Файл (или лист CUE) заменили, пока итог ждал очереди базы, а проверка папок ещё не прошла: запись в базе прежняя, и
    /// старый итог записался бы новому файлу (W10 №15). Очередь базы держит барьер.
    /// </summary>
    [Theory]
    [InlineData("файл")]
    [InlineData("лист")]
    [InlineData("ничего")]
    public async Task ResultIsCheckedAgainJustBeforeSaving(string replaced)
    {
        var (library, tracks) = await LibraryAsync(1);
        using var _ = library;
        var sheet = Path.Combine(_dir, "music", "sheet.cue");
        File.WriteAllText(sheet, "лист");
        var track = tracks[0] with { MediaPath = tracks[0].FilePath, CuePath = sheet, CueStart = 0, CueEnd = 1 };
        await library.Run(r => { r.UpsertTrack(track); });
        track = Assert.Single(await library.Run(r => r.AllTracks()));
        Assert.True(track.IsCueTrack);
        using var measured = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task? queue = null;
        var service = new QualityCheckService(library)
        {
            Measure = (_, _) =>
            {
                // Очередь базы занята раньше, чем итог в неё встанет.
                using var busy = new ManualResetEventSlim();
                queue = library.Run(_ => { busy.Set(); release.Wait(); });
                busy.Wait();
                measured.Set();
                return Suspicious;
            },
        };
        service.Check([track.Id]);
        await Task.Run(measured.Wait, TestContext.Current.CancellationToken);
        var pending = typeof(LibraryService).GetField("_pending", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await Until(() => (int)pending.GetValue(library)! >= 2, "итог встал в очередь базы"); // измерение закончено, сверка после чтения пройдена
        if (replaced == "файл") File.AppendAllBytes(track.FilePath, new byte[4096]);
        if (replaced == "лист") File.AppendAllText(sheet, " другой");
        release.Set();
        await Finish(service.Completion);
        await queue!;
        Assert.Equal(replaced == "ничего" ? Suspicious : null, (await Saved(library))[0]);
        Assert.Equal(replaced == "ничего" ? 0 : 1, service.LastSummary!.Changed);
    }

    /// <summary>То же у анализа: сетка и громкость прежнего файла новому не записываются, трек ждёт нового анализа.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnalysisIsCheckedAgainJustBeforeSaving(bool replace)
    {
        var (library, tracks) = await LibraryAsync(1);
        using var _ = library;
        using var release = new ManualResetEventSlim();
        Task? queue = null;
        var service = new AnalysisService(library)
        {
            Analyzer = (_, _) =>
            {
                using var busy = new ManualResetEventSlim();
                queue = library.Run(_ => { busy.Set(); release.Wait(); });
                busy.Wait();
                return new Donskikh.Audio.Analysis.TrackAnalysis(124, 0.1, "Am", 0, 1, -9, 1);
            },
        };
        service.AnalyzePending();
        var pending = typeof(LibraryService).GetField("_pending", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await Until(() => queue != null && (int)pending.GetValue(library)! >= 2, "результат встал в очередь базы");
        if (replace) File.AppendAllBytes(tracks[0].FilePath, new byte[4096]);
        release.Set();
        await Finish(service.Completion);
        Assert.Equal(replace ? 1 : 0, await library.Run(r => r.CountNeedingAnalysis()));
    }

    // ── Окно ──────────────────────────────────────────────────────────────────

    private async Task<MainWindow> OpenAsync(params string[] files)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, 0));
        window.Show();
        await UntilUi(() => window.Library != null && window.ReloadCount > 0, "медиатека открыта");
        var music = Path.Combine(_dir, "ui-music");
        Directory.CreateDirectory(music);
        foreach (var f in files) File.Copy(f, Path.Combine(music, Path.GetFileName(f)));
        await window.ImportFolderAsync(music);
        await UntilUi(() => window.VisibleRows.Count == files.Length, "импорт");
        return window;
    }

    private static List<MenuItem> TrackMenu(MainWindow window)
    {
        var menu = new ContextMenu();
        window.BuildTrackMenu(menu);
        return menu.Items.OfType<MenuItem>().ToList();
    }

    [AvaloniaFact]
    public async Task MenuChecksSelectedTracksAndColumnShowsTheResult()
    {
        var window = await OpenAsync(Fixture("quality", "320-from-128.mp3"), Fixture("quality", "320.mp3"));
        Assert.False(window.QualityColumnOn); // по умолчанию скрыта, как на Mac
        window.SetQualityColumn(true);
        window.TrackGrid.SelectAll();
        var menu = TrackMenu(window);
        Assert.DoesNotContain(menu, i => (string?)i.Header == "Спектр…"); // окно — для одного трека
        menu.Single(i => (string?)i.Header == "Проверить качество выбранных").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await UntilUi(() => window.VisibleRows.All(r => r.Track.Quality != null), "качество в строках");
        var fake = window.VisibleRows.Single(r => r.Track.FileName == "320-from-128.mp3");
        var honest = window.VisibleRows.Single(r => r.Track.FileName == "320.mp3");
        Assert.Matches(@"^≈128 · 1[67],\d кГц \(подозрительно\)$", fake.Track.QualityText);
        Assert.Matches(@"^✓ 320 · 2\d,\d кГц$", honest.Track.QualityText);
        await UntilUi(() => !window.QualityProgress!.IsVisible && window.StatusText.Text!.StartsWith("Качество проверено: 2, подозрительных: 1"), "ход скрыт, итог в строке состояния");
        Assert.Contains(window.TrackGrid.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == fake.Track.QualityText);

        window.SortByHeader("Track.QualityKey");
        Assert.Equal([fake.Track.Id, honest.Track.Id], window.TrackGrid.ItemsSource.Cast<TrackRow>().Select(r => r.Track.Id));
        window.SortByHeader("Track.QualityKey");
        Assert.Equal([honest.Track.Id, fake.Track.Id], window.TrackGrid.ItemsSource.Cast<TrackRow>().Select(r => r.Track.Id));
        window.Close();
    }

    [AvaloniaFact]
    public async Task StopButtonCancelsTheCheck()
    {
        var window = await OpenAsync(Fixture("tone.mp3"), Fixture("tone.flac"));
        var started = false;
        window.Quality!.Measure = (_, ct) =>
        {
            Volatile.Write(ref started, true);
            ct.WaitHandle.WaitOne(20_000);
            ct.ThrowIfCancellationRequested();
            return Genuine;
        };
        window.TrackGrid.SelectedIndex = 0;
        TrackMenu(window).Single(i => (string?)i.Header == "Проверить качество").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await UntilUi(() => Volatile.Read(ref started) && window.QualityProgress!.IsVisible, "ход показан");
        Assert.False(TrackMenu(window).Single(i => (string?)i.Header == "Проверить качество").IsEnabled); // уже идёт
        window.QualityProgress!.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilUi(() => !window.Quality.IsRunning && !window.QualityProgress.IsVisible, "остановлено");
        Assert.All(await window.Library!.Run(r => r.AllTracks()), t => Assert.Null(t.Quality));
        window.Close();
    }

    [AvaloniaFact]
    public async Task DuringAnalysisSettingIsOffByDefaultAndPersists()
    {
        var window = await OpenAsync(Fixture("tone.mp3"));
        await UntilUi(() => window.VisibleRows.All(r => r.Track.IsAnalyzed) && !window.Analysis!.IsRunning, "анализ");
        Assert.False(window.QualityDuringAnalysis);
        Assert.Null(window.VisibleRows[0].Track.Quality);

        window.Quality!.Measure = (_, _) => Genuine;
        var box = window.CreateAutomixPanel().GetLogicalCheckBox("Проверять качество при анализе");
        box.IsChecked = true;
        Assert.True(window.QualityDuringAnalysis);
        await window.Analysis!.ReanalyzeAsync([window.VisibleRows[0].Track.Id]);
        await UntilUi(() => window.VisibleRows[0].Track.Quality == Genuine, "проверен после анализа");
        Assert.Equal("1", await window.Library!.Run(r => r.Setting(MainWindow.QualityDuringAnalysisSettingKey)));
        window.Close();
    }

    [AvaloniaFact]
    public async Task SpectrumWindowShowsCutoffAndVerdict()
    {
        var window = await OpenAsync(Fixture("quality", "320-from-128.mp3"));
        window.TrackGrid.SelectedIndex = 0;
        TrackMenu(window).Single(i => (string?)i.Header == "Спектр…").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var spectrum = Assert.IsType<SpectrumWindow>(window.OwnedWindows.Single());
        await UntilUi(() => spectrum.Completion.IsCompleted, "спектр построен");
        Assert.Null(spectrum.ErrorText);
        Assert.Equal(QualityVerdict.Suspicious, spectrum.Current!.Result.Verdict);
        Assert.Single(spectrum.GetVisualDescendants().OfType<SpectrogramPlot>());
        var texts = spectrum.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("Похоже на перекодирование из ≈128 кбит/с", texts);
        Assert.Contains("MP3 · 320 кбит/с · 44,1 кГц", texts);
        Assert.Matches(@"^Срез 1[67],\d кГц ≈ 128 кбит/с$", SpectrumWindow.CutoffLabel(spectrum.Current.Result));
        Assert.Null((await window.Library!.Run(r => r.AllTracks()))[0].Quality); // окно в медиатеку не пишет
        spectrum.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task SpectrumWindowErrorAndCloseWhileLoading()
    {
        var bad = Path.Combine(_dir, "bad.mp3");
        File.WriteAllText(bad, "not audio at all");
        var failed = new SpectrumWindow(new Track { FilePath = bad, Title = "bad", Format = "MP3" });
        failed.Show();
        await UntilUi(() => failed.Completion.IsCompleted, "ошибка показана");
        Assert.StartsWith("Файл не прочитан: ", failed.ErrorText);
        failed.Close();

        // 14 минут WAV: окно закрыто сразу — расчёт прерван, результата нет.
        var path = Path.Combine(_dir, "long.wav");
        using (var w = new BinaryWriter(File.Create(path)))
        {
            const int bytes = 44_100 * 4 * 840;
            w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)2);
            w.Write(44_100); w.Write(44_100 * 4); w.Write((short)4); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
            w.BaseStream.SetLength(44 + bytes);
        }
        var closing = new SpectrumWindow(new Track { FilePath = path, Title = "long", Format = "WAV" });
        closing.Show();
        await UntilUi(() => closing.ProgressValue > 0, "расчёт идёт");
        closing.Close();
        await Finish(closing.Completion);
        Assert.Null(closing.Current);
        Assert.True(closing.ProgressValue < 1);
        Assert.Null(closing.ErrorText);
        File.Delete(path); // файл отпущен (на Windows открытый не удалился бы)
    }

    [Fact]
    public void AxisHelpers()
    {
        Assert.Equal([0, 5_000, 10_000, 15_000, 16_000, 19_000, 20_000, 22_000], SpectrogramPlot.FrequencyTicks(24_000));
        Assert.Equal([0, 5_000, 10_000, 15_000, 16_000], SpectrogramPlot.FrequencyTicks(16_000));
        Assert.Equal("0:00", SpectrogramPlot.TimeLabel(0));
        Assert.Equal("1:15", SpectrogramPlot.TimeLabel(75));
        Assert.Equal("15:00", SpectrogramPlot.TimeLabel(900));
        Assert.Equal(2, SpectrogramPlot.TimeStep(12));
        Assert.Equal(30, SpectrogramPlot.TimeStep(240));
        Assert.Equal(120, SpectrogramPlot.TimeStep(900));
        Assert.Null(SpectrumWindow.CutoffLabel(new(QualityVerdict.Genuine)));
    }
}

file static class Find
{
    public static CheckBox GetLogicalCheckBox(this Control root, string title) =>
        Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(root).OfType<CheckBox>().Single(c => (string?)c.Content == title);
}

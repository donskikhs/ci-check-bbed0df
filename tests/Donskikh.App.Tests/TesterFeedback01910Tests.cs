using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>0.19.10: нехватка памяти (fdbe48, чат 24.12) и средний плеер (6ec836).</summary>
public sealed class TesterFeedback01910Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-01910-").FullName;

    public TesterFeedback01910Tests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UiTest");
    }

    public void Dispose()
    {
        MemoryState.ForTest = null;
        AnalysisService.MemoryPoll = TimeSpan.FromSeconds(5);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), what);
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenAsync(int count = 5)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, count));
        window.Show();
        await Until(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == count, "таблица");
        return window;
    }

    private static CompactPlayerWindow OpenMedium(MainWindow window)
    {
        window.ShowCompact(CompactMode.Medium);
        window.CompactWindow!.Height = 1000; // все строки на экране
        Dispatcher.UIThread.RunJobs();
        return window.CompactWindow!;
    }

    private static void Render()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Средний плеер, открытый на плейлисте с этими треками.</summary>
    private static async Task<(CompactPlayerWindow Compact, CompactPlaylistPanel Panel, long Id)> OpenPlaylistAsync(MainWindow window, IReadOnlyList<long> ids)
    {
        long id = 0;
        await window.ChangeAsync(r => { id = r.CreatePlaylist("Свадьба"); r.AppendToPlaylist(id, ids.ToList()); });
        var compact = OpenMedium(window);
        var panel = compact.Panel!;
        panel.Select(panel.Options.First(o => o.PlaylistId == id));
        await Until(() => !panel.IsLoading && panel.VisibleRows.Count == ids.Count, "строки плейлиста");
        Render();
        return (compact, panel, id);
    }

    private static Point Center(CompactPlayerWindow window, CompactPlaylistPanel panel, int row)
    {
        var item = panel.List.ContainerFromIndex(row)!;
        return item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window)!.Value;
    }

    private static void Click(Window window, Point at, MouseButton button = MouseButton.Left)
    {
        window.MouseDown(at, button);
        window.MouseUp(at, button);
        Dispatcher.UIThread.RunJobs();
    }

    // ── Память ────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task AnalysisWaitsWhenMemoryIsLowAndMusicPlays()
    {
        var window = await OpenAsync();
        await window.ChangeAsync(r => r.ResetAnalysis(window.VisibleRows.Select(x => x.Track.Id).ToList()));
        var free = 300L << 20;
        MemoryState.ForTest = () => new MemoryState(8L << 30, Volatile.Read(ref free), 900L << 20);
        AnalysisService.MemoryPoll = TimeSpan.FromMilliseconds(20);
        var playing = true;
        var analyzed = 0;
        var service = new AnalysisService(window.Library!)
        {
            IsMusicPlaying = () => Volatile.Read(ref playing),
            Analyzer = (_, _) => { Interlocked.Increment(ref analyzed); throw new InvalidOperationException("проба"); },
        };
        service.AnalyzePending();
        await Until(() => service.IsWaitingForMemory, "анализ ждёт");
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(0, Volatile.Read(ref analyzed));

        Volatile.Write(ref playing, false); // музыку поставили на паузу — анализ идёт, хотя памяти мало
        await Until(() => service.Completion.IsCompleted, "анализ закончен");
        Assert.False(service.IsWaitingForMemory);

        // Памяти хватает — музыка не мешает; загруженной модели довольно меньшего запаса.
        Volatile.Write(ref playing, true);
        Volatile.Write(ref free, 800L << 20);
        Assert.True(service.ShouldWaitForMemory(modelLoaded: false));
        Assert.False(service.ShouldWaitForMemory(modelLoaded: true));
        MemoryState.ForTest = () => null; // узнать нельзя — не ждём
        Assert.False(service.ShouldWaitForMemory(modelLoaded: false));
        window.Close();
    }

    [AvaloniaFact]
    public async Task WaitingAnalysisStopsAtOnce()
    {
        var window = await OpenAsync();
        await window.ChangeAsync(r => r.ResetAnalysis(window.VisibleRows.Select(x => x.Track.Id).ToList()));
        MemoryState.ForTest = () => new MemoryState(8L << 30, 100L << 20, 900L << 20);
        var service = new AnalysisService(window.Library!) { IsMusicPlaying = () => true }; // обычный опрос раз в 5 с
        service.AnalyzePending();
        await Until(() => service.IsWaitingForMemory, "анализ ждёт");
        var watch = Stopwatch.StartNew();
        service.Cancel();
        await Until(() => service.Completion.IsCompleted, "анализ остановлен");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"остановка заняла {watch.Elapsed}");
        window.Close();
    }

    // ── Средний плеер ─────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task EnterPlaysSelectedRow()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var (compact, panel, _) = await OpenPlaylistAsync(window, ids);
        Click(compact, Center(compact, panel, 2));
        compact.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ids, window.Player!.QueueTracks.Select(t => t.Id)); // до 0.19.10 Enter забирал список, очередь оставалась пустой
        Assert.NotNull(window.Player.CurrentTrack);
        window.Close();
    }

    [AvaloniaFact]
    public async Task DeleteKeepsPlaceInList()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var (compact, panel, _) = await OpenPlaylistAsync(window, ids);
        Click(compact, Center(compact, panel, 1));
        for (var left = 4; left >= 2; left--)
        {
            compact.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            await Until(() => panel.VisibleRows.Count == left, $"осталось {left}");
            Render();
            Assert.Equal(1, panel.List.SelectedIndex); // следующий встал на место удалённого
        }
        compact.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        await Until(() => panel.VisibleRows.Count == 1, "остался один");
        Render();
        Assert.Equal(0, panel.List.SelectedIndex); // удалили последний — выделен новый последний
        Assert.Equal(ids[0], panel.VisibleRows[0].Track.Id);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SettingsStayOpenWhenPlayerSwitches()
    {
        var window = await OpenAsync();
        window.OpenSettings(SettingsWindow.Tab.Library);
        var compact = OpenMedium(window);
        Assert.True(window.SettingsWindowInstance is { IsVisible: true }, "настройки закрылись при переходе в средний плеер");
        Assert.Equal(SettingsWindow.Tab.Library, window.SettingsWindowInstance!.SelectedTab);
        Assert.Same(compact, window.SettingsWindowInstance.Owner);
        var settings = window.SettingsWindowInstance;
        window.ShowCompact(CompactMode.Mini);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(window.SettingsWindowInstance);
        Assert.Same(settings, window.SettingsWindowInstance);
        Assert.Same(window.CompactWindow, settings.Owner);
        Assert.True(settings.IsVisible);
        window.CompactWindow!.ShowFull();
        Dispatcher.UIThread.RunJobs();
        Assert.Same(window, window.SettingsWindowInstance!.Owner);
        window.SettingsWindowInstance.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task MediumPlayerOpensSettings()
    {
        var window = await OpenAsync();
        var compact = OpenMedium(window);
        Assert.Contains(compact.ContextMenu!.Items.OfType<MenuItem>(), i => (string?)i.Header == "Настройки…");
        compact.KeyPressQwerty(PhysicalKey.Comma, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.SettingsWindowInstance is { IsVisible: true });
        window.SettingsWindowInstance!.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task ClickOnPlayerClosesItsMenu()
    {
        var window = await OpenAsync();
        var compact = OpenMedium(window);
        Render();
        compact.ContextMenu!.Open(compact);
        Dispatcher.UIThread.RunJobs();
        Assert.True(compact.ContextMenu.IsOpen);
        Click(compact, new Point(30, 120)); // пустое место рядом с обложкой: там окно ещё и таскается
        Assert.False(compact.ContextMenu.IsOpen);
        window.Close();
    }

    // ── Панель задач ──────────────────────────────────────────────────────────

    /// <summary>Обычный трек: волна рисуется по разу на полточки курсора, а не 30 раз в секунду; индикатор молчит в тишине.</summary>
    [AvaloniaFact]
    public void WaveAndMeterAreRedrawnOnlyWhenSomethingMoves()
    {
        var wave = new WaveformView { Width = 800, Height = 40 };
        var compact = new CompactWaveView { Width = 250, Height = 30 };
        var meter = new LevelMeterView { Width = 100, Height = 4 };
        var window = new Window { Width = 900, Content = new StackPanel { Children = { wave, compact, meter } } };
        window.Show();
        Render();
        var moves = 0;
        wave.PropertyChanged += (_, e) => { if (e.Property == WaveformView.ProgressProperty) moves++; };
        // Трек 4 минуты, 10 секунд игры по 30 кадров: курсор проходит 33 точки.
        for (var i = 1; i <= 300; i++) wave.MoveCursor(i / 30.0 / 240);
        Assert.InRange(moves, 30, 70);
        Assert.InRange(wave.Progress, 10.0 / 240 - 0.5 / 800, 10.0 / 240);
        wave.MoveCursor(0);
        Assert.Equal(0, wave.Progress);
        compact.Progress = 0.5;
        compact.Progress = 0.5001;
        Assert.Equal(0.5, compact.Progress);

        for (var i = 0; i < 20; i++) meter.Update(0.5f, 0.5f, 0.7f, 0.7f);
        Assert.Equal(1, meter.Redrawn);
        for (var i = 0; i < 40; i++) meter.Update(0, 0, 0, 0); // стихает
        var quiet = meter.Redrawn;
        for (var i = 0; i < 50; i++) meter.Update(0, 0, 0, 0);
        Assert.Equal(quiet, meter.Redrawn);
        window.Close();
    }

    [Fact]
    public void TaskbarShowsTrackProgressSparingly()
    {
        var calls = new List<(nint, TaskbarProgress.State, int)>();
        var bar = new TaskbarProgress((w, s, v) => calls.Add((w, s, v)));
        var track = TimeSpan.FromMinutes(4);
        Assert.Equal((TaskbarProgress.State.None, 0), TaskbarProgress.For(false, false, default, default));
        Assert.Equal((TaskbarProgress.State.Playing, 1), TaskbarProgress.For(true, true, TimeSpan.Zero, track));
        Assert.Equal((TaskbarProgress.State.Paused, 100), TaskbarProgress.For(true, false, track / 2, track));
        Assert.Equal((TaskbarProgress.State.Playing, 200), TaskbarProgress.For(true, true, track * 2, track));

        // 10 с трека по 80 мс — 125 обновлений окна, а до панели доходят только сдвиги полосы.
        for (var t = 0; t < 10_000; t += 80)
        {
            var (state, step) = TaskbarProgress.For(true, true, TimeSpan.FromSeconds(60) + TimeSpan.FromMilliseconds(t), track);
            bar.Show(7, state, step, t);
        }
        Assert.InRange(calls.Count, 8, 10);
        bar.Show(8, TaskbarProgress.State.Paused, 60, 10_000); // другой вид плеера — другой значок
        bar.Show(8, TaskbarProgress.State.Paused, 60, 10_500);
        bar.Show(8, TaskbarProgress.State.Paused, 60, 12_100); // пауза: повтор раз в 2 с — значок мог появиться позже
        Assert.Equal(2, calls.Count(c => c.Item1 == 8));

        var broken = new TaskbarProgress((_, _, _) => throw new InvalidOperationException("нет панели"));
        broken.Show(1, TaskbarProgress.State.Playing, 1, 0); // не роняет плеер
    }

    // ── Перетаскивание строк ──────────────────────────────────────────────────

    private static void Drop(Window window, Point at, MainWindow.TrackDrag drag)
    {
        var item = new DataTransferItem();
        item.Set(MainWindow.TracksFormat, drag);
        var data = new DataTransfer();
        data.Add(item);
        window.DragDrop(at, Avalonia.Input.Raw.RawDragEventType.DragEnter, data, DragDropEffects.Copy | DragDropEffects.Move);
        window.DragDrop(at, Avalonia.Input.Raw.RawDragEventType.DragOver, data, DragDropEffects.Copy | DragDropEffects.Move);
        window.DragDrop(at, Avalonia.Input.Raw.RawDragEventType.Drop, data, DragDropEffects.Copy | DragDropEffects.Move);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Нажать на строку и потянуть: что плеер начал переносить (null — ничего).</summary>
    private static MainWindow.TrackDrag? Pull(CompactPlayerWindow window, CompactPlaylistPanel panel, int row)
    {
        MainWindow.TrackDrag? got = null;
        panel.DragForTest = d => got = d;
        var at = Center(window, panel, row);
        window.MouseDown(at, MouseButton.Left);
        window.MouseMove(at + new Point(2, 2), RawInputModifiers.LeftMouseButton);
        Assert.Null(got); // дрогнула рука — ещё не перенос
        window.MouseMove(at + new Point(0, 14), RawInputModifiers.LeftMouseButton);
        window.MouseUp(at + new Point(0, 14), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        return got;
    }

    [AvaloniaFact]
    public async Task RowsMoveInsidePlaylistAndQueueFollows()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var (compact, panel, _) = await OpenPlaylistAsync(window, ids);
        panel.Play(panel.VisibleRows[0]);
        await Until(() => window.Player!.QueueTracks.Count == 5, "очередь");
        Render();

        // Две выделенные строки тащатся вместе, за какую ни возьми.
        Click(compact, Center(compact, panel, 1));
        compact.MouseDown(Center(compact, panel, 2), MouseButton.Left, RawInputModifiers.Control);
        compact.MouseUp(Center(compact, panel, 2), MouseButton.Left, RawInputModifiers.Control);
        var drag = Pull(compact, panel, 1);
        Assert.Equal([ids[1], ids[2]], drag!.TrackIds);

        Drop(compact, Center(compact, panel, 4) + new Point(0, 12), drag); // под последнюю
        long[] expected = [ids[0], ids[3], ids[4], ids[1], ids[2]];
        await Until(() => panel.VisibleRows.Select(r => r.Track.Id).SequenceEqual(expected), "новый порядок плейлиста");
        Assert.Equal(expected, window.Player!.QueueTracks.Select(t => t.Id)); // играет этот плейлист — очередь идёт за ним
        Assert.Equal([3, 4], panel.List.Selection.SelectedIndexes);
        window.Close();
    }

    /// <summary>Перенос под играющий трек делает его следующим, а очередь и дальше идёт за плейлистом.</summary>
    [AvaloniaFact]
    public async Task QueueKeepsFollowingAfterDropUnderPlayingTrack()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var (compact, panel, _) = await OpenPlaylistAsync(window, ids);
        panel.Play(panel.VisibleRows[0]);
        await Until(() => window.Player!.QueueTracks.Count == 5, "очередь");
        // Демо-треки без файлов: играющим становится тот, на котором плеер остановился.
        await Until(() => window.Player!.CurrentTrack != null, "играющий");
        var playing = panel.VisibleRows.ToList().FindIndex(r => r.Track.Id == window.Player!.CurrentTrack!.Id);
        var moved = playing == 3 ? 1 : 3;
        await MoveAsync(moved, playing + 1);
        var link = window.FollowLink;
        Assert.NotNull(link);
        var order = panel.VisibleRows.Select(r => r.Track.Id).ToList();
        await MoveAsync(0, 5);
        Assert.NotEqual(order, panel.VisibleRows.Select(r => r.Track.Id));
        Assert.Equal(panel.VisibleRows.Select(r => r.Track.Id), window.Player!.QueueTracks.Select(t => t.Id));
        window.Close();

        async Task MoveAsync(int from, int at)
        {
            var before = panel.VisibleRows.Select(r => r.Track.Id).ToList();
            var row = panel.VisibleRows[from];
            await panel.MoveRowsAsync(new([row.Track.Id], null, [row.EntryId!.Value], []), at);
            await Until(() => !panel.VisibleRows.Select(r => r.Track.Id).SequenceEqual(before), "новый порядок");
        }
    }

    /// <summary>Строку отпустили мимо списка: в переносе есть и файл, но плеер не добавляет свой же трек.</summary>
    [AvaloniaFact]
    public async Task RowDroppedOutsideTheListIsNotImported()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var (compact, panel, _) = await OpenPlaylistAsync(window, ids);
        var effects = new List<DragDropEffects>();
        compact.AddHandler(DragDrop.DragOverEvent, (_, e) => effects.Add(e.DragEffects), Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        var item = new DataTransferItem();
        item.Set(MainWindow.TracksFormat, new MainWindow.TrackDrag([ids[0]], null, [], []));
        item.Set(DataFormat.Text, "/нет/трек.mp3");
        var data = new DataTransfer();
        data.Add(item);
        foreach (var type in new[] { Avalonia.Input.Raw.RawDragEventType.DragEnter, Avalonia.Input.Raw.RawDragEventType.DragOver, Avalonia.Input.Raw.RawDragEventType.Drop })
            compact.DragDrop(new Point(8, 8), type, data, DragDropEffects.Copy | DragDropEffects.Move);
        Dispatcher.UIThread.RunJobs();
        Assert.NotEmpty(effects);
        Assert.All(effects, e => Assert.Equal(DragDropEffects.None, e));
        Assert.Equal(5, panel.VisibleRows.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task RowsMoveInsideQueue()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        window.Player!.AddToQueue(window.VisibleRows.Select(r => r.Track).ToList());
        var compact = OpenMedium(window);
        var panel = compact.Panel!;
        await Until(() => panel.VisibleRows.Count == 5, "очередь в панели");
        Render();
        var drag = Pull(compact, panel, 4)!;
        Assert.Equal([4], drag.QueueIndexes);
        Drop(compact, Center(compact, panel, 0) - new Point(0, 12), drag);
        Assert.Equal([ids[4], ids[0], ids[1], ids[2], ids[3]], window.Player!.QueueTracks.Select(t => t.Id));
        // Очередь сменилась, пока тащили: на этом месте уже другой трек — ничего не трогаем.
        await panel.MoveRowsAsync(drag, 1);
        Assert.Equal(ids[4], window.Player!.QueueTracks[0].Id);
        window.Close();
    }

    [AvaloniaFact]
    public async Task RowsGoToPlaylistButton()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        long other = 0;
        await window.ChangeAsync(r => other = r.CreatePlaylist("Другой"));
        var (compact, panel, _) = await OpenPlaylistAsync(window, ids);
        await Until(() => panel.QuickButtons.Count == 2, "кнопки плейлистов");
        Render();
        var button = panel.QuickButtons.First(b => (long?)b.Tag == other);
        var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), compact)!.Value;
        Drop(compact, at, Pull(compact, panel, 3)!);
        IReadOnlyList<TrackRow> rows = [];
        await Until(() => panel.SummaryText.Contains("Другой"), "сообщение о добавлении");
        rows = await window.RowsForPanelAsync(new TrackSource.Playlist(other));
        Assert.Equal([ids[3]], rows.Select(r => r.Track.Id));
        Assert.Equal(5, panel.VisibleRows.Count); // из своего плейлиста трек не ушёл
        window.Close();
    }

    [AvaloniaFact]
    public async Task ReorderIsExplainedWhereItIsImpossible()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var (compact, panel, id) = await OpenPlaylistAsync(window, ids);
        panel.Select(panel.Options.First(o => o.Source is TrackSource.AllTracks));
        await Until(() => !panel.IsLoading && panel.VisibleRows.Count == 5, "все треки");
        Render();
        var drag = Pull(compact, panel, 0)!;
        Drop(compact, Center(compact, panel, 0), drag); // на своё место — объяснять нечего
        Assert.DoesNotContain("Порядок", panel.SummaryText);
        Drop(compact, Center(compact, panel, 3), drag);
        Assert.Equal("Порядок меняется в очереди и в обычных плейлистах.", panel.SummaryText);
        Assert.Equal(ids, (await window.RowsForPanelAsync(new TrackSource.Playlist(id))).Select(r => r.Track.Id));
        window.Close();
    }
}

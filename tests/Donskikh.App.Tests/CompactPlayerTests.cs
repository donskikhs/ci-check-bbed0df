using System.Diagnostics;
using System.Reflection;
using Donskikh.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.Models;

// Классы тестов окна меняют общую для процесса папку данных (DONSKIKH_DATA_DIR) — параллельно они мешали бы друг другу
// (InstalledInstallersAreRemoved видел чужую папку). Поэтому тесты этой сборки идут по очереди.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Donskikh.App.Tests;

/// <summary>
/// Средний и мини-плеер (шаг 0.19.0 сверки с Mac): панель списка вместо текстового «ДАЛЕЕ», поиск, двойной щелчок,
/// Delete, «что показывать», мини-плеер и восстановление режима окна при запуске.
/// </summary>
public sealed class CompactPlayerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-compact-").FullName;

    public CompactPlayerTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UiTest");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 20_000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException($"Не дождались: {what}");
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenDemoAsync(int count)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, count));
        window.Show();
        // Медиатека открывается в фоне: без неё импорт в пустом окне молча пропускался (облако 09.12).
        await WaitUntil(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == count, $"{count} строк в таблице");
        return window;
    }

    private static async Task<(CompactPlayerWindow Compact, CompactPlaylistPanel Panel)> OpenMediumAsync(MainWindow window)
    {
        window.ShowCompact(CompactMode.Medium);
        Dispatcher.UIThread.RunJobs();
        var compact = Assert.IsType<CompactPlayerWindow>(window.CompactWindow);
        var panel = Assert.IsType<CompactPlaylistPanel>(compact.Panel);
        await WaitUntil(() => !panel.IsLoading, "панель списка загрузилась");
        return (compact, panel);
    }

    private static async Task SelectAsync(CompactPlaylistPanel panel, Func<PanelSource, bool> which, int rows)
    {
        panel.Select(panel.Options.First(which));
        await WaitUntil(() => !panel.IsLoading && panel.VisibleRows.Count == rows, $"{rows} строк в панели");
    }

    private static void DoubleClick(Window window, Control target)
    {
        var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)
                     ?? throw new InvalidOperationException("элемент не на экране");
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Render(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Отчёт тестера: «Далее» было просто текстом. Теперь — выбор списка ‹ ›, разделы, папки и плейлисты.</summary>
    [AvaloniaFact]
    public async Task PanelPicksListsAndPlaylists()
    {
        var window = await OpenDemoAsync(20);
        var ids = window.VisibleRows.Take(3).Select(r => r.Track.Id).ToList();
        await window.Library!.Run(r => r.AppendToPlaylist(r.CreatePlaylist("Свадьба", null), ids));
        await window.ReloadAsync();
        var (compact, panel) = await OpenMediumAsync(window);

        // Без «ДАЛЕЕ» текстом: вместо него панель списка.
        Assert.DoesNotContain(compact.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "ДАЛЕЕ");
        Assert.True(panel.Current.IsQueue);
        Assert.Contains(panel.Options, o => o.Group == "Медиатека" && o.Source is TrackSource.AllTracks);
        Assert.Contains(panel.Options, o => o.Group == "Папки");
        Assert.Contains(panel.Options, o => o.Group == "Плейлисты" && o.Title == "Свадьба");

        // ‹ › — соседний список; во всплывающем выборе — заголовки групп и тот же выбор.
        panel.Step(1);
        await WaitUntil(() => !panel.IsLoading && panel.VisibleRows.Count == 20, "все треки в панели");
        Assert.IsType<TrackSource.AllTracks>(panel.Current.Source);
        Assert.Equal("Все треки", ((ComboBoxItem)panel.Picker.SelectedItem!).Content?.ToString());
        Assert.StartsWith("20 треков · ", panel.SummaryText);
        panel.Step(-1);
        Assert.True(panel.Current.IsQueue);

        // Плейлист — выбором во всплывающем списке.
        var item = panel.Picker.Items.OfType<ComboBoxItem>().First(i => i.Content?.ToString() == "Свадьба");
        panel.Picker.SelectedItem = item;
        await WaitUntil(() => !panel.IsLoading && panel.VisibleRows.Count == 3, "плейлист в панели");
        Assert.Equal(ids, panel.VisibleRows.Select(r => r.Track.Id));
        Assert.StartsWith("3 трека · ", panel.SummaryText);
        compact.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task PanelSearchFiltersAndEscapeClears()
    {
        var window = await OpenDemoAsync(20);
        var (compact, panel) = await OpenMediumAsync(window);
        await SelectAsync(panel, o => o.Source is TrackSource.AllTracks, 20);
        var target = panel.VisibleRows[7].Track;

        // Ctrl+F — курсор в поиск.
        compact.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
        Dispatcher.UIThread.RunJobs();
        Assert.True(panel.SearchBox.IsFocused);

        panel.ApplySearchNow(target.DisplayTitle);
        Assert.Contains(panel.VisibleRows, r => r.Track.Id == target.Id);
        Assert.True(panel.VisibleRows.Count < 20);
        Assert.All(panel.VisibleRows, r => Assert.Contains(target.DisplayTitle.ToLowerInvariant(), r.Track.DisplayTitle.ToLowerInvariant()));
        // Номера строк остаются как в списке.
        Assert.Equal(8, panel.VisibleRows.First(r => r.Track.Id == target.Id).Number);

        panel.ApplySearchNow("нет-такого-трека-xyz");
        Assert.Empty(panel.VisibleRows);
        Assert.StartsWith("0 треков", panel.SummaryText);

        // Esc — поиск очищается, список снова целиком.
        compact.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("", panel.SearchBox.Text);
        Assert.Equal(20, panel.VisibleRows.Count);
        compact.Close();
        window.Close();
    }

    /// <summary>Двойной щелчок по строке играет: список становится очередью, этот трек — текущим.</summary>
    [AvaloniaFact]
    public async Task DoubleClickPlaysRowAndDeleteRemovesFromQueue()
    {
        var window = await OpenDemoAsync(20);
        var player = window.Player!;
        var (compact, panel) = await OpenMediumAsync(window);
        await SelectAsync(panel, o => o.Source is TrackSource.AllTracks, 20);
        Render(compact);
        var row = panel.VisibleRows[2];
        var container = panel.List.ContainerFromItem(row) as Control ?? throw new InvalidOperationException("строка не показана");
        DoubleClick(compact, container);
        await WaitUntil(() => player.QueueTracks.Count == 20, "очередь из списка");
        Assert.Equal(panel.VisibleRows.Select(r => r.Track.Id), player.QueueTracks.Select(t => t.Id));
        // Файлов демо-медиатеки нет на диске — плеер пропускает их дальше; подсветка идёт за текущим треком.
        var current = player.CurrentTrack?.Id;
        await WaitUntil(() => panel.VisibleRows.Where(r => r.IsCurrent).Select(r => (long?)r.Track.Id).SingleOrDefault() == current,
            "играющая строка подсвечена");

        // В очереди: Delete убирает выбранное.
        await SelectAsync(panel, o => o.IsQueue, 20);
        Render(compact);
        var victim = panel.VisibleRows[10];
        panel.List.SelectedItem = victim;
        panel.List.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Delete, Source = panel.List });
        await WaitUntil(() => panel.VisibleRows.Count == 19, "трек убран из очереди");
        Assert.DoesNotContain(player.QueueTracks, t => t.Id == victim.Track.Id);
        Assert.Contains("Сейчас играет", panel.NowPlayingText);
        compact.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task DeleteRemovesFromPlaylist()
    {
        var window = await OpenDemoAsync(20);
        var ids = window.VisibleRows.Take(4).Select(r => r.Track.Id).ToList();
        await window.Library!.Run(r => r.AppendToPlaylist(r.CreatePlaylist("Банкет", null), ids));
        await window.ReloadAsync();
        var (compact, panel) = await OpenMediumAsync(window);
        await SelectAsync(panel, o => o.Title == "Банкет", 4);
        panel.List.SelectedItem = panel.VisibleRows[1];
        panel.RemoveSelected();
        await WaitUntil(() => !panel.IsLoading && panel.VisibleRows.Count == 3, "трек убран из плейлиста");
        Assert.Equal([ids[0], ids[2], ids[3]], panel.VisibleRows.Select(r => r.Track.Id));
        Assert.Equal(20, (await window.Library!.Run(r => r.AllTracks())).Count); // медиатека не тронута
        compact.Close();
        window.Close();
    }

    /// <summary>«Что показывать»: блоки меток прячутся и показываются, выбор помнится.</summary>
    [AvaloniaFact]
    public async Task SectionsMenuHidesCueBlocksAndArtwork()
    {
        var window = await OpenDemoAsync(5);
        var (compact, _) = await OpenMediumAsync(window);
        var pads = Assert.IsType<CompactCuePads>(compact.Pads);
        Assert.True(pads.IsVisible && pads.HotRowVisible && pads.LoopRowVisible && pads.SavedRowVisible);
        compact.ToggleSection(CompactPrefs.Loop);
        Assert.False(pads.LoopRowVisible);
        Assert.True(pads.HotRowVisible);
        compact.ToggleArtwork();
        Assert.False(compact.ArtBox!.IsVisible);
        Assert.False(compact.Topmost);
        compact.TogglePin();
        Assert.True(compact.Topmost);
        var saved = await window.Library!.Run(r => r.Setting(MainWindow.CompactSettingKey));
        var prefs = CompactPrefs.Parse(saved);
        Assert.False(prefs.Has(CompactPrefs.Loop));
        Assert.True(prefs.HideArtwork);
        Assert.True(prefs.MediumOnTop);
        compact.Close();
        window.Close();
    }

    /// <summary>Волна рисует флажки меток; время слева и «−оставшееся» справа.</summary>
    [AvaloniaFact]
    public void WaveDrawsCueFlags()
    {
        var wave = new CompactWaveView { Width = 300, Height = 40, Levels = Enumerable.Repeat(0.5f, 500).ToArray() };
        var host = new Window { Width = 300, Height = 40, Content = wave };
        host.Show();
        wave.SetCues(
        [
            new Donskikh.Core.DJ.CuePoint { Kind = Donskikh.Core.DJ.CueKind.Hot, Slot = 0, Start = 15 },
            new Donskikh.Core.DJ.CuePoint { Kind = Donskikh.Core.DJ.CueKind.Hot, Slot = 4, Start = 131 },
            new Donskikh.Core.DJ.CuePoint { Kind = Donskikh.Core.DJ.CueKind.Loop, Slot = 0, Start = 77, End = 85 },
        ], 210, null);
        Render(host);
        Assert.Equal(2, wave.FlagsDrawn);
        Assert.Equal(0, wave.CueAt(new Point(15 / 210.0 * 300 + 4, 5))!.Slot);
        Assert.Null(wave.CueAt(new Point(250, 5)));
        Assert.Equal(4, wave.CueAt(new Point(131 / 210.0 * 300 + 4, 5))!.Slot);
        host.Close();
    }

    /// <summary>Мини-плеер: без рамки, поверх окон, булавка и «развернуть», волна с временами.</summary>
    [AvaloniaFact]
    public async Task MiniPlayerHasPinExpandAndWave()
    {
        var window = await OpenDemoAsync(5);
        window.ShowCompact(CompactMode.Mini);
        Dispatcher.UIThread.RunJobs();
        var mini = Assert.IsType<CompactPlayerWindow>(window.CompactWindow);
        Assert.Equal(WindowDecorations.None, mini.WindowDecorations);
        Assert.True(mini.Topmost);
        Assert.Equal(18, mini.Wave.Height);
        Assert.Contains(mini.GetVisualDescendants(), v => v == mini.Wave);
        var expand = mini.GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b) as string == "Развернуть: средний плеер");
        expand.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => window.CompactWindow is { Mode: CompactMode.Medium }, "мини → средний");
        Assert.False(window.IsVisible);
        Assert.Equal("medium", await window.Library!.Run(r => r.Setting(MainWindow.PlayerModeSettingKey)));
        window.CompactWindow!.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task ClosingFullWindowLeavesVisibleMediumPlayerRunning()
    {
        var window = await OpenDemoAsync(5);
        (UiSettings.Load() with { ConfirmQuit = false }).Save();
        var (compact, _) = await OpenMediumAsync(window);
        var player = window.Player;
        window.PerformHotkey(HotkeyAction.ShowPlayer);
        Assert.True(window.IsVisible);
        Assert.True(compact.IsVisible);

        try
        {
            var handleClosing = typeof(Window).GetMethod("HandleClosing", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.Equal(true, handleClosing.Invoke(window, [WindowCloseReason.WindowClosing]));
            Assert.False(window.IsVisible);
            Assert.True(compact.IsVisible);
            Assert.Same(player, window.Player);
            Assert.Equal("medium", await window.Library!.Run(r => r.Setting(MainWindow.PlayerModeSettingKey)));

            window.PerformHotkey(HotkeyAction.ShowPlayer);
            Assert.True(window.IsVisible);
            Assert.Same(compact, window.CompactWindow);
            Assert.Same(player, window.Player);
        }
        finally
        {
            window.Close();
            Assert.False(compact.IsVisible);
        }
    }

    [AvaloniaFact]
    public async Task PreviewReportsUnreadableM4aEvenWithUnknownDuration()
    {
        var window = await OpenDemoAsync(5);
        try
        {
            var player = window.Player!;
            var path = Path.Combine(_dir, "unreadable.m4a");
            File.WriteAllText(path, "invalid audio container");
            var track = window.VisibleRows[0].Track with { FilePath = path, Duration = 0 };
            string? message = null;
            player.Message += value => message = value;
            player.TogglePreview(track);
            await WaitUntil(() => message != null, "плеер объяснил, почему файл не читается", 3000);
            Assert.Null(player.PreviewTrackId);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Режим окна помнится между запусками: закрыли в мини-плеере — мини-плеер и откроется.</summary>
    [AvaloniaFact]
    public async Task PlayerModeIsRestoredOnStart()
    {
        Assert.Equal(CompactMode.Mini, MainWindow.ParsePlayerMode("mini"));
        Assert.Equal(CompactMode.Medium, MainWindow.ParsePlayerMode("medium"));
        Assert.Null(MainWindow.ParsePlayerMode("full"));
        Assert.Null(MainWindow.ParsePlayerMode(null));

        var first = await OpenDemoAsync(5);
        first.ShowCompact(CompactMode.Mini);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("mini", await first.Library!.Run(r => r.Setting(MainWindow.PlayerModeSettingKey)));
        first.Close(); // выход из программы в мини-плеере
        Dispatcher.UIThread.RunJobs();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var second = new MainWindow(new StartupOptions(null, false, null));
        second.Show();
        await WaitUntil(() => second.CompactWindow is { Mode: CompactMode.Mini }, "мини-плеер при запуске");
        Assert.False(second.IsVisible);
        // Вернулись в полный — и при следующем запуске будет полный.
        second.CompactWindow!.Close();
        await WaitUntil(() => second.IsVisible && second.CompactWindow == null, "полный плеер");
        Assert.Equal("full", await second.Library!.Run(r => r.Setting(MainWindow.PlayerModeSettingKey)));
        second.Close();
    }
}

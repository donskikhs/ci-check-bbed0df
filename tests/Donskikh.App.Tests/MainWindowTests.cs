using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

[assembly: AvaloniaTestApplication(typeof(Donskikh.App.Tests.TestAppBuilder))]
// W6 (14.12): при изоляции «на каждый тест» Avalonia перед каждым тестом заново строит приложение
// (HeadlessUnitTestSession.EnsureIsolatedApplication → AvaloniaHeadlessPlatform.Initialize), и новый
// компоновщик иногда регистрировался в цикле отрисовки, принадлежащем потоку прежнего приложения:
// «Test Case Cleanup Failure … VerifyAccess → DefaultRenderLoop.Add» в двух случайных тестах (1 мс, до самого теста).
// Одно приложение на сборку не пересоздаётся — гонки нет. Состояние между тестами и так разведено: своя папка
// данных у каждого класса, окна закрываются в тестах, классы идут по очереди.
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace Donskikh.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_LANGUAGE", "ru");
        return BuildApp();
    }

    /// <summary>Папка снимков обхода окон; задана — окна рисуются по-настоящему, но в памяти, экран не занят.</summary>
    internal static string? ShotsFolder => Environment.GetEnvironmentVariable("DONSKIKH_TOUR_SHOTS") is { Length: > 0 } f ? f : null;

    private static AppBuilder BuildApp()
    {
        var app = AppBuilder.Configure<App>();
        if (ShotsFolder != null) app = app.UseSkia();
        return app.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = ShotsFolder == null }).WithInterFont();
    }
}

/// <summary>
/// Робот в окне без экрана: та же программа, что у пользователя, на демо-медиатеке во временной папке.
/// Щелчки — настоящими событиями мыши (как у человека), а не через внутренние методы.
/// </summary>
public sealed class MainWindowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-ui-").FullName;

    public MainWindowTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UiTest");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 20_000, Func<string>? detail = null)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException($"Не дождались: {what}" + (detail == null ? "" : $" ({detail()})"));
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Без звуковой карты (основная облачная проверка) — пропуск; окно сначала закрывается: иначе оно жило дальше с
    /// фоновым анализом на той же медиатеке и следующие тесты не дожидались импорта (облако 08.12).
    /// </summary>
    internal static void SkipWithoutSound(MainWindow window, PlayerController player)
    {
        // Карта открывается в фоне, и до её ответа трек уже «играет»: есть ли звук, видно только после этого.
        for (var watch = Stopwatch.StartNew(); player.IsOutputBusy && watch.ElapsedMilliseconds < 20_000;) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Dispatcher.UIThread.RunJobs();
        if (player.OutputDeviceName != null) return;
        window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.Skip("нет устройства вывода звука");
    }

    private static async Task<MainWindow> OpenDemoAsync(int count)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, count));
        window.Show();
        // Медиатека открывается в фоне: без неё импорт в пустом окне молча пропускался (облако 09.12).
        await WaitUntil(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == count, $"{count} строк в таблице");
        return window;
    }

    private static void Click(Window window, Control target)
    {
        var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)
                     ?? throw new InvalidOperationException("элемент не на экране");
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task OpensBigLibraryQuicklyAndShowsCounts()
    {
        var watch = Stopwatch.StartNew();
        var window = await OpenDemoAsync(25_000);
        Assert.True(watch.ElapsedMilliseconds < 20_000, $"открытие 25 000 треков: {watch.ElapsedMilliseconds} мс");
        var all = Assert.IsType<SidebarNode>(window.LibraryList.SelectedItem);
        Assert.Equal("all", all.Key);
        Assert.Equal("25 000", all.CountText.Replace(' ', ' '));
        Assert.Contains("25 000 треков", window.CountText.Text!.Replace(' ', ' '));
        window.Close();
    }

    [AvaloniaFact]
    public async Task TrackRefreshKeepsVisibleRowsAndSelection()
    {
        var window = await OpenDemoAsync(500);
        try
        {
            var grid = window.TrackGrid;
            var target = window.VisibleRows[250];
            grid.SelectedItem = target;
            grid.ScrollIntoView(target, null);
            await WaitUntil(() => grid.GetVisualDescendants().OfType<DataGridRow>()
                .Any(row => row.IsVisible && row.DataContext is TrackRow track && track.Track.Id == target.Track.Id), "исходная позиция");

            await window.RefreshTracksAsync([target.Track.Id]);

            await WaitUntil(() => grid.GetVisualDescendants().OfType<DataGridRow>()
                .Any(row => row.IsVisible && row.DataContext is TrackRow track && track.Track.Id == target.Track.Id), "позиция после обновления", timeoutMs: 2000);
            Assert.Equal(target.Track.Id, Assert.IsType<TrackRow>(grid.SelectedItem).Track.Id);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task HeaderClickSortsAndSortSurvivesSearch()
    {
        var window = await OpenDemoAsync(3000);
        var bpmHeader = window.TrackGrid.GetVisualDescendants().OfType<DataGridColumnHeader>()
            .First(h => Equals(h.Content, "BPM"));
        Click(window, bpmHeader);
        await WaitUntil(() => IsSortedByBpm(window.DisplayedRows()), "сортировка по BPM щелчком");

        window.SearchBox.Text = "зима";
        var before = window.VisibleRows.Count;
        await WaitUntil(() => window.VisibleRows.Count < before && window.VisibleRows.Count > 0, "поиск");
        var shown = window.DisplayedRows();
        Assert.All(shown, r => Assert.Contains("зима", (r.Track.Title + r.Track.Album + r.Track.FileName).ToLowerInvariant()));
        Assert.True(IsSortedByBpm(shown), "после поиска сортировка по BPM сохранилась");
        window.Close();
    }

    private static bool IsSortedByBpm(IReadOnlyList<TrackRow> rows)
    {
        // Без BPM — в конце при любом направлении, как на Mac.
        var bpms = rows.TakeWhile(r => r.Track.Bpm > 0).Select(r => r.Track.Bpm!.Value).ToList();
        if (rows.Skip(bpms.Count).Any(r => r.Track.Bpm > 0)) return false;
        var asc = bpms.Zip(bpms.Skip(1)).All(p => p.First <= p.Second);
        var desc = bpms.Zip(bpms.Skip(1)).All(p => p.First >= p.Second);
        return rows.Count > 2 && (asc || desc) && bpms.Distinct().Count() > 2;
    }

    [AvaloniaFact]
    public async Task HarmonicSortFromListMatchesCore()
    {
        var window = await OpenDemoAsync(2000);
        window.SortBox.SelectedIndex = 1; // Тональность + BPM ↑
        Dispatcher.UIThread.RunJobs();
        var expected = TrackSorting.KeyThenTempo(window.VisibleRows.Select(r => r.Track)).Select(t => t.Id).ToList();
        Assert.Equal(expected, window.DisplayedRows().Select(r => r.Track.Id).ToList());
        window.Close();
    }

    [AvaloniaFact]
    public async Task SidebarFolderAndSubfolderShowTheirTracks()
    {
        var window = await OpenDemoAsync(4000);
        var folders = Assert.IsAssignableFrom<IEnumerable<SidebarNode>>(window.FolderTree.ItemsSource).ToList();
        var root = Assert.Single(folders);
        Assert.Equal(4000, root.Count);
        Assert.Equal(40, root.Children.Count); // «Сет 1» … «Сет 40»
        Assert.Equal("Сет 1", root.Children[0].Title);
        Assert.Equal("Сет 2", root.Children[1].Title); // числа по значению: 2 раньше 10

        window.FolderTree.SelectedItem = root.Children[1];
        await WaitUntil(() => window.VisibleRows.Count == root.Children[1].Count, "треки подпапки");
        Assert.All(window.VisibleRows, r => Assert.Contains($"Сет 2{Path.DirectorySeparatorChar}", r.Track.FilePath));
        Assert.Null(window.LibraryList.SelectedItem); // выбор только в одном списке

        var favorites = ((IEnumerable<SidebarNode>)window.LibraryList.ItemsSource!).First(n => n.Key == "favorites");
        window.LibraryList.SelectedItem = favorites;
        await WaitUntil(() => window.VisibleRows.Count == 0, "пустое избранное");
        Assert.Null(window.FolderTree.SelectedItem);
        window.Close();
    }

    [AvaloniaFact]
    public async Task DuplicatesSectionShowsGroupColumn()
    {
        var window = await OpenDemoAsync(3000);
        var duplicates = ((IEnumerable<SidebarNode>)window.LibraryList.ItemsSource!).First(n => n.Key == "duplicates");
        window.LibraryList.SelectedItem = duplicates;
        await WaitUntil(() => window.VisibleRows.Count > 0 && window.VisibleRows[0].DuplicateGroup != null, "дубликаты");
        var group = window.TrackGrid.Columns.First(c => (string?)c.Tag == "group");
        Assert.True(group.IsVisible);
        Assert.False(window.TrackGrid.Columns.First(c => (string?)c.Tag == "played").IsVisible);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(960)]
    [InlineData(1024)]
    [InlineData(1280)]
    public async Task ToolbarDoesNotOverlapOnNarrowWindow(int width)
    {
        // Облако Windows (экран 1024): поле поиска наезжало на сортировку и «О программе».
        var window = await OpenDemoAsync(10);
        window.Width = width;
        Dispatcher.UIThread.RunJobs();
        await WaitUntil(() => window.SearchBox.Bounds.Width > 0, "разметка");
        Rect Box(Control c) => new(c.TranslatePoint(new Point(0, 0), window)!.Value, c.Bounds.Size);
        var sort = Box(window.SortButton);
        var search = Box(window.SearchBox);
        // 0.19.18, порядок как на Mac: вид, фильтр, сортировка, «+», шестерёнка, последним справа — поиск.
        var gear = Box(window.SettingsButton);
        var menuBar = Box(window.MenuBar!);
        Assert.True(search.X >= sort.Right, $"ширина {width}: поиск {search} наезжает на сортировку {sort}");
        Assert.True(search.X >= gear.Right, $"ширина {width}: поиск {search} наезжает на шестерёнку {gear}");
        Assert.True(Box(window.SearchScopeButton).Right <= width + 0.5, $"ширина {width}: поиск за краем окна {search}");
        Assert.True(window.SectionTitleText.Bounds.Width > 40, $"ширина {width}: названию раздела нет места");
        Assert.True(menuBar.Bottom <= sort.Y, $"ширина {width}: строка меню {menuBar} наезжает на шапку {sort}");
        window.Close();
    }

    [AvaloniaFact]
    public async Task MediumPlayerFullButtonReturnsToMainWindow()
    {
        var window = await OpenDemoAsync(20);
        window.ShowCompact(CompactMode.Medium);
        Dispatcher.UIThread.RunJobs();
        var compact = Assert.IsType<CompactPlayerWindow>(window.CompactWindow);
        Assert.False(window.IsVisible);
        Assert.False(compact.Topmost);
        // Шаг 0.19.0: «Полный плеер» — значок в строке сверху (как на Mac), а не кнопка внизу.
        var full = compact.GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b) as string == L.T("Полный плеер с медиатекой"));
        Click(compact, full);
        await WaitUntil(() => window.IsVisible && window.CompactWindow == null, "возврат в полный плеер");
        window.Close();
    }

    /// <summary>
    /// Отчёт тестера 09.12: «Cannot show window with non-visible owner» — окно над скрытым главным (средний плеер)
    /// не открывалось. Теперь хозяином становится средний плеер, главное окно остаётся скрытым.
    /// </summary>
    [AvaloniaFact]
    public async Task WindowsOpenWhileMainWindowIsHidden()
    {
        var window = await OpenDemoAsync(20);
        window.ShowCompact(CompactMode.Medium);
        Dispatcher.UIThread.RunJobs();
        var compact = Assert.IsType<CompactPlayerWindow>(window.CompactWindow);
        Assert.False(window.IsVisible);
        var report = window.OpenReport(idea: false, afterCrash: true);
        Assert.True(report.IsVisible);
        Assert.Same(compact, report.Owner);
        Assert.False(window.IsVisible);
        report.Close();
        compact.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task MiniPlayerIsTopmostAndClosingReturnsToMain()
    {
        var window = await OpenDemoAsync(20);
        window.ShowCompact(CompactMode.Mini);
        Dispatcher.UIThread.RunJobs();
        var mini = Assert.IsType<CompactPlayerWindow>(window.CompactWindow);
        Assert.True(mini.Topmost);
        // Отчёт тестера 02.12: из мини-плеера виден путь назад — «развернуть» (как на Mac) и «Полный плеер» в меню.
        Assert.Contains(mini.GetVisualDescendants().OfType<Button>(), b => ToolTip.GetTip(b) as string == L.T("Развернуть: средний плеер"));
        Assert.Contains(mini.ContextMenu!.Items.OfType<MenuItem>(), i => i.Header as string == L.T("Полный плеер"));
        mini.Close();
        await WaitUntil(() => window.IsVisible && window.CompactWindow == null, "главное окно после закрытия мини-плеера");
        window.Close();
    }

    /// <summary>Отчёт тестера 02.12: из текста перетаскивания берутся существующие файлы («file:///…» и пути), ссылки — нет.</summary>
    [Fact]
    public void DroppedTextGivesExistingPaths()
    {
        var file = Path.Combine(Path.GetTempPath(), $"donskikh-drop-{Guid.NewGuid():N}.mp3");
        File.WriteAllText(file, "x");
        try
        {
            var uri = new Uri(file).AbsoluteUri;
            Assert.Equal([file], MainWindow.PathsFromText(uri));
            Assert.Equal([file], MainWindow.PathsFromText("\"" + file + "\"\r\n"));
            Assert.Empty(MainWindow.PathsFromText("https://example.com/track.mp3"));
            Assert.Empty(MainWindow.PathsFromText(null));
        }
        finally { File.Delete(file); }
    }

    [AvaloniaFact]
    public void WaveformClickSeeksToThatPlace()
    {
        var wave = new WaveformView { Width = 400, Height = 40, Levels = Enumerable.Repeat(0.5f, 1000).ToArray() };
        var host = new Window { Width = 400, Height = 40, Content = wave };
        host.Show();
        Dispatcher.UIThread.RunJobs();
        double? sought = null;
        wave.SeekRequested += p => sought = p;
        var point = wave.TranslatePoint(new Point(100, 20), host)!.Value;
        host.MouseDown(point, MouseButton.Left);
        host.MouseMove(wave.TranslatePoint(new Point(300, 20), host)!.Value);
        Assert.True(wave.IsDragging);
        Assert.Null(sought); // пока держат — не переходим
        host.MouseUp(wave.TranslatePoint(new Point(300, 20), host)!.Value, MouseButton.Left);
        Assert.Equal(0.75, sought!.Value, 2);
        Assert.Equal(0.75, wave.Progress, 2);
        host.Close();
    }

    /// <summary>Mac 1.1.14 «ноутбук греется»: столбики волны строятся один раз на трек и размер, а не каждый кадр.</summary>
    [AvaloniaFact]
    public void WaveformBarsAreBuiltOncePerTrack()
    {
        var wave = new WaveformView { Width = 400, Height = 40, Levels = Enumerable.Repeat(0.5f, 1000).ToArray() };
        var host = new Window { Width = 400, Height = 40, Content = wave };
        host.Show();
        for (var i = 0; i <= 30; i++)
        {
            wave.Progress = i / 30.0;
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Assert.Equal(1, wave.BarsBuilt);
        Assert.Equal(1, wave.PicturesDrawn); // и рисуются один раз: кадр выводит готовую картинку
        wave.PlayedBrush = Avalonia.Media.Brushes.Orange;   // сменили схему — картинка новая, столбики те же
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Assert.Equal((1, 2), (wave.BarsBuilt, wave.PicturesDrawn));
        wave.Levels = Enumerable.Repeat(0.3f, 1000).ToArray(); // новый трек — строятся заново
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Assert.Equal(2, wave.BarsBuilt);
        host.Close();
    }

    private static void WriteWav(string path, double seconds = 1)
    {
        const int rate = 44100;
        var frames = (int)(rate * seconds);
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + frames * 4); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
        w.Write("data"u8); w.Write(frames * 4);
        for (var i = 0; i < frames; i++) { var v = (short)(Math.Sin(i * 0.05) * 8000); w.Write(v); w.Write(v); }
    }

    [AvaloniaFact]
    public async Task DroppedFilesAndFoldersGoToLibraryPlaylistAndQueue()
    {
        var window = await OpenDemoAsync(50);
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Перетащено")).FullName;
        var single = Path.Combine(drop, "Один.wav");
        WriteWav(single);
        var folder = Directory.CreateDirectory(Path.Combine(drop, "Папка")).FullName;
        WriteWav(Path.Combine(folder, "Два.wav"));
        File.WriteAllText(Path.Combine(drop, "не музыка.txt"), "x");

        var ids = await window.ImportDroppedAsync([single, folder, Path.Combine(drop, "не музыка.txt")]);
        Assert.Single(ids);
        await WaitUntil(() => window.AllTracks.Any(t => t.FilePath.EndsWith("Два.wav")), "трек из папки");
        Assert.Contains(window.AllTracks, t => t.Id == ids[0] && t.FilePath == Path.GetFullPath(single));
        // Повторный бросок — тот же трек, без дубля.
        Assert.Equal(ids, await window.ImportDroppedAsync([single]));

        // В плейлист.
        var pid = await window.Library!.Run(r => r.CreatePlaylist("Брошенное"));
        await window.ReloadAsync();
        await window.AddToPlaylistAsync(pid, ids);
        Assert.Equal(ids, await window.Library.Run(r => r.PlaylistOwnTrackIds(pid).ToList()));

        // В очередь: на пустую — играет, вставка перед позицией.
        window.AddTracksToQueue(window.AllTracks.Take(3).Select(t => t.Id).ToList(), null);
        window.AddTracksToQueue(ids, 1);
        Assert.Equal(ids[0], window.Player!.QueueTracks[1].Id);
        window.Close();
    }

    [AvaloniaFact]
    public async Task FilesOpenedFromExplorerAreAddedAndPlayed()
    {
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Открыто")).FullName;
        var a = Path.Combine(drop, "А.wav");
        var b = Path.Combine(drop, "Б.wav");
        WriteWav(a); WriteWav(b);
        // Разбор командной строки: файлы — открыть, параметры проверок не путаются с путями.
        var options = StartupOptions.Parse([a, "--screenshot", Path.Combine(drop, "снимок.png"), "нет такого.mp3", drop]);
        Assert.Equal([a, drop], options.Paths);

        var window = await OpenDemoAsync(20);
        // Второй запуск передал файлы открытому плееру.
        MainWindow.HandOffPaths([b]);
        MainWindow.HandOffPaths([a]);
        var handed = MainWindow.TakeHandedOffPaths();
        Assert.Equal([b, a], handed);
        Assert.Empty(MainWindow.TakeHandedOffPaths());

        await window.OpenPathsAsync(handed);
        Assert.Equal(Path.GetFullPath(b), window.Player!.QueueTracks[0].FilePath);
        Assert.Equal(2, window.Player.QueueTracks.Count);
        // Плейлист «Открытые из Проводника»: следующее открытие дописывается, очередь — с только что открытого.
        var opened = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).Single(n => n.Title == "Открытые из Проводника");
        var c = Path.Combine(drop, "В.wav");
        WriteWav(c);
        await window.OpenPathsAsync([c]);
        Assert.Equal(3, window.Player.QueueTracks.Count);
        Assert.Equal(2, window.Player.QueueIndex);
        Assert.Equal(3, (await window.Library!.Run(r => r.PlaylistOwnTrackIds(opened.PlaylistId!.Value))).Count);

        // Играть/пауза: повтор с клавиатуры быстрее 0,25 с не переключает обратно.
        Assert.True(window.TogglePlayPause("тест", debounce: true));
        Assert.False(window.TogglePlayPause("тест", debounce: true));
        Assert.True(window.TogglePlayPause("кнопка")); // щелчок по кнопке — без задержки
        window.Close();
    }

    /// <summary>
    /// Аудит 08.12: первый кадр курсора вычитал из TimeSpan.MinValue — переполнение, цикл кадров «зависал включённым»,
    /// курсор на волне стоял до перезапуска. Кадры подряд (в том числе первый) — без ошибки, курсор двигается.
    /// </summary>
    [AvaloniaFact]
    public async Task StopAfterTrackCursorFramesDoNotFreeze()
    {
        var window = await OpenDemoAsync(5);
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Кадры")).FullName;
        var a = Path.Combine(drop, "1.wav");
        // Короткий трек успевает доиграть, пока загруженная Windows CI возвращает управление окну.
        WriteWav(a, 15);
        var ids = await window.ImportDroppedAsync([a]);
        var player = window.Player!;
        player.PlayList([window.AllTracks.First(t => t.Id == ids[0])], 0);
        var watch = Stopwatch.StartNew();
        while (!player.IsPlaying && watch.ElapsedMilliseconds < 3000) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        SkipWithoutSound(window, player);
        Assert.True(player.IsPlaying, $"Трек должен ещё играть: {player.Position} из {player.Duration}");
        window.EnsureFrameLoop();
        Assert.True(window.FrameLoopRunning);
        window.OnFrame(TimeSpan.FromSeconds(1)); // первый кадр
        Assert.True(window.FrameLoopRunning, "цикл кадров жив после первого кадра");
        // На занятом компьютере карта отдаёт первый звук позже: кадры идут, пока курсор не сдвинется.
        watch.Restart();
        for (var frame = 1.5; window.Waveform.Progress <= 0 && watch.ElapsedMilliseconds < 5000; frame += 0.05)
        {
            await Task.Delay(50);
            window.OnFrame(TimeSpan.FromSeconds(frame));
        }
        Assert.True(window.Waveform.Progress > 0, "курсор сдвинулся");
        Assert.True(window.FrameLoopRunning);
        player.Stop();
        window.Close();
    }

    /// <summary>
    /// Аудит 08.12: дальняя петля ещё готовится (звук читается), а человек перемотал — петля не включается позже и не
    /// утягивает звук назад; кнопка петли во время подготовки её отменяет.
    /// </summary>
    [AvaloniaFact]
    public async Task StopAfterTrackPendingLoopIsCancelledBySeek()
    {
        var window = await OpenDemoAsync(5);
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Петля")).FullName;
        var a = Path.Combine(drop, "long.wav");
        WriteWav(a, 90);
        var ids = await window.ImportDroppedAsync([a]);
        var player = window.Player!;
        player.PlayList([window.AllTracks.First(t => t.Id == ids[0])], 0);
        var watch = Stopwatch.StartNew();
        while (!player.IsPlaying && watch.ElapsedMilliseconds < 3000) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        SkipWithoutSound(window, player);
        Donskikh.Audio.PlaybackService.LoopReadDelayForTest = 600;
        try
        {
            player.StartLoopForTest(70, 72);
            Assert.True(player.LoopPending, "дальняя петля готовится");
            await Task.Delay(100);
            player.Seek(0.1); // перемотали, пока петля готовится
            await WaitUntil(() => !player.LoopPending, "подготовка петли закончилась", 5000);
            await Task.Delay(300);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(player.ActiveLoop);
            Assert.True(player.Position.TotalSeconds < 60, $"звук не утянуло в петлю: {player.Position.TotalSeconds:F1} с");
            // Кнопка петли во время подготовки — отмена, а не прежняя петля.
            player.StartLoopForTest(70, 72);
            Assert.True(player.LoopPending);
            player.ToggleLoop();
            Assert.False(player.LoopPending);
            await Task.Delay(1000);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(player.ActiveLoop);
        }
        finally { Donskikh.Audio.PlaybackService.LoopReadDelayForTest = 0; }
        player.Stop();
        window.Close();
    }

    [AvaloniaFact]
    public async Task StopAfterTrackStopsOnTheSameTrack()
    {
        var window = await OpenDemoAsync(20);
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Коротко")).FullName;
        var a = Path.Combine(drop, "1.wav");
        var b = Path.Combine(drop, "2.wav");
        WriteWav(a, 0.6); WriteWav(b, 0.6);
        var ids = await window.ImportDroppedAsync([a, b]);
        var player = window.Player!;

        // «Не переходить к следующему»: доиграл первый — стоит на нём же, на начале; настройка сохраняется.
        player.StopAfterTrack = true;
        Assert.Equal("1", await window.Library!.Run(r => r.Setting("win.stopAfter")));
        player.PlayList(ids.Select(id => window.AllTracks.First(t => t.Id == id)).ToList(), 0);
        var watch = Stopwatch.StartNew();
        while (!player.IsPlaying && watch.ElapsedMilliseconds < 3000) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        // Без звуковой карты (основная облачная проверка) трек не играет — там это проверяет windows-sound со Scream.
        SkipWithoutSound(window, player);
        await WaitUntil(() => !player.IsPlaying, "остановка после трека", 10_000);
        Assert.Equal(0, player.QueueIndex);
        Assert.True(player.Position.TotalSeconds < 0.1);
        player.StopAfterTrack = false;
        window.Close();
    }

    [AvaloniaFact]
    public async Task CopyPasteCutAndQuitQuestion()
    {
        var window = await OpenDemoAsync(20);
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Буфер")).FullName;
        var a = Path.Combine(drop, "1.wav");
        var b = Path.Combine(drop, "2.wav");
        WriteWav(a, 0.3); WriteWav(b, 0.3);
        var ids = await window.ImportDroppedAsync([a, b]);

        // Копировать → вставить в плейлист (пути текстом и файлами).
        var pid = await window.Library!.Run(r => r.CreatePlaylist("Вставка"));
        await window.ReloadAsync();
        Assert.Equal(2, await window.CopySelectionAsync(window.VisibleRows.Where(r => ids.Contains(r.Track.Id)).ToList()));
        window.PlaylistTree.SelectedItem = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == pid);
        await WaitUntil(() => window.VisibleRows.Count == 0, "пустой плейлист открыт");
        await window.PasteAsync();
        Assert.Equal(ids, await window.Library.Run(r => r.PlaylistOwnTrackIds(pid).ToList()));
        // Вырезать из плейлиста — записи убраны, треки в медиатеке остались.
        await WaitUntil(() => window.VisibleRows.Count == 2, "плейлист с треками");
        await window.CutSelectionAsync([window.VisibleRows[0]]);
        Assert.Equal([ids[1]], await window.Library.Run(r => r.PlaylistOwnTrackIds(pid).ToList()));
        Assert.Contains(window.AllTracks, t => t.Id == ids[0]);
        // Delete в плейлисте (как на Mac): строка сразу убрана из плейлиста, трек в медиатеке остался.
        await WaitUntil(() => window.VisibleRows.Count == 1, "плейлист после вырезания");
        window.TrackGrid.SelectedItem = window.VisibleRows[0];
        Assert.False(window.DeleteSelection(window.SearchBox));            // фокус не в списке — клавиша не наша
        Assert.True(window.DeleteSelection(window.TrackGrid));
        await WaitUntil(() => window.VisibleRows.Count == 0, "Delete убрал строку");
        Assert.Empty(await window.Library.Run(r => r.PlaylistOwnTrackIds(pid).ToList()));
        Assert.Contains(window.AllTracks, t => t.Id == ids[1]);

        // «Закрыть плеер?» по умолчанию включён; программное закрытие — без вопроса.
        Assert.True(new UiSettings().ConfirmQuit);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<UiSettings>("{\"language\":\"ru\"}")!.ConfirmQuit);
        window.Close();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task PinnedItemsAndTitlesFromFileName()
    {
        var window = await OpenDemoAsync(30);
        var pid = await window.Library!.Run(r => r.CreatePlaylist("Закреп"));
        await window.ReloadAsync();
        var folderKey = ((IEnumerable<SidebarNode>)window.FolderTree.ItemsSource!).First().Key;
        await window.SetPinnedAsync($"playlist:{pid}", true);
        await window.SetPinnedAsync(folderKey, true);
        var pinned = ((IEnumerable<SidebarNode>)window.PinnedList.ItemsSource!).ToList();
        Assert.Equal([$"playlist:{pid}", folderKey], pinned.Select(n => n.Key));
        Assert.True(window.PinnedList.IsVisible);
        await window.MovePinAsync(folderKey, -1);
        Assert.Equal([folderKey, $"playlist:{pid}"], ((IEnumerable<SidebarNode>)window.PinnedList.ItemsSource!).Select(n => n.Key));
        // Выбор закреплённого плейлиста открывает его.
        window.PinnedList.SelectedItem = ((IEnumerable<SidebarNode>)window.PinnedList.ItemsSource!).Last();
        await WaitUntil(() => window.VisibleRows.Count == 0, "закреплённый плейлист открыт");
        // Сохраняется в медиатеке; удалённый плейлист из закреплённых пропадает.
        Assert.Equal($"{folderKey}\nplaylist:{pid}", await window.Library.Run(r => r.Setting("win.pins")));
        await window.Library.Run(r => { r.DeletePlaylist(pid); return 0; });
        await window.ReloadAsync();
        Assert.Single((IEnumerable<SidebarNode>)window.PinnedList.ItemsSource!);

        // Названия из имени файла: показ меняется, теги — нет.
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Имена")).FullName;
        var file = Path.Combine(drop, "124 - 8A - Alex Bold - Блеск шик.wav");
        WriteWav(file, 0.3);
        var id = (await window.ImportDroppedAsync([file]))[0];
        var track = window.AllTracks.First(t => t.Id == id);
        try
        {
            await window.SetTitlesFromFileNameAsync(true);
            Assert.Equal("Блеск шик", track.DisplayTitle);
            Assert.Equal("Alex Bold", track.DisplayArtist);
            Assert.NotEqual("Блеск шик", track.Title);
        }
        finally { await window.SetTitlesFromFileNameAsync(false); }
        Assert.Equal(track.Title, track.DisplayTitle);
        window.Close();
    }

    [AvaloniaFact]
    public async Task OverviewAndAlbumGrid()
    {
        var window = await OpenDemoAsync(300);
        var nodes = ((IEnumerable<SidebarNode>)window.LibraryList.ItemsSource!).ToList();
        Assert.Equal(["overview", "all"], nodes.Take(2).Select(n => n.Key)); // «Альбомы» — в переключателе вида, не в панели
        Assert.True(window.ViewListButton.IsChecked);
        Assert.Equal("all", Assert.IsType<SidebarNode>(window.LibraryList.SelectedItem).Key); // по умолчанию — «Все треки»

        window.LibraryList.SelectedItem = nodes[0];
        await WaitUntil(() => window.AltView.IsVisible && !window.TrackGrid.IsVisible, "обзор");
        var stats = Donskikh.Core.Library.LibraryOverview.Make(window.AllTracks);
        Assert.Equal(300, stats.Tracks);
        Assert.True(stats.Albums > 0 && stats.Formats.Count > 0);

        window.ShowAlbumsView();
        await WaitUntil(() => window.ShownAlbums.Count > 0 && window.AltView.IsVisible, "сетка альбомов");
        Assert.True(window.ViewAlbumsButton.IsChecked);
        Assert.False(window.ViewListButton.IsChecked);
        Assert.Equal("all", Assert.IsType<SidebarNode>(window.LibraryList.SelectedItem).Key); // у «Обзора» альбомов нет — «Все треки»
        await WaitUntil(() => window.ShownAlbums.Count == stats.Albums, "все альбомы");
        var album = window.ShownAlbums[0];
        await window.OpenAlbumAsync(album);
        await WaitUntil(() => window.TrackGrid.IsVisible && window.VisibleRows.Count == album.TrackCount, "альбом списком");
        Assert.All(window.VisibleRows, r => Assert.Equal(album.Title, r.Track.Album));

        // Поиск сужает сетку.
        window.ShowAlbumsView();
        await WaitUntil(() => window.AltView.IsVisible, "снова сетка");
        window.SearchBox.Text = album.Title;
        await WaitUntil(() => window.ShownAlbums.Count < stats.Albums && window.ShownAlbums.Contains(album), "поиск по альбомам");
        window.SearchBox.Text = "";
        window.ShowListView();
        await WaitUntil(() => window.TrackGrid.IsVisible && window.ViewListButton.IsChecked == true, "назад к списку");
        Assert.Equal("all", Assert.IsType<SidebarNode>(window.LibraryList.SelectedItem).Key);
        window.Close();
    }

    [AvaloniaFact]
    public async Task HelpSearchAndLibraryTransfer()
    {
        var window = await OpenDemoAsync(40);
        window.OpenHelp();
        var help = Assert.IsType<HelpWindow>(window.HelpWindowInstance);
        Assert.Equal(HelpWindow.Topics.Length, help.ShownTopics);
        help.Query = "Ctrl+C";
        Dispatcher.UIThread.RunJobs();
        Assert.InRange(help.ShownTopics, 1, HelpWindow.Topics.Length - 1);
        help.Query = "нет такого слова";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, help.ShownTopics); // «Ничего не найдено»
        Assert.Empty(HelpWindow.Filter("нет такого слова"));
        help.Close();

        // Перенос: файл медиатеки — проверяемая копия базы; открытие ставит восстановление на следующий запуск.
        var file = Path.Combine(_dir, "перенос.donskikhlibrary");
        await window.ExportLibraryToAsync(file);
        Donskikh.Core.Database.LibraryBackup.Verify(file);
        window.ScheduleLibraryImport(file);
        Assert.True(Donskikh.Core.Database.LibraryBackup.HasPendingRestore(window.Library!.Path));
        Donskikh.Core.Database.LibraryBackup.CancelRestore(window.Library.Path);
        File.WriteAllText(Path.Combine(_dir, "битый.donskikhlibrary"), "не база");
        Assert.ThrowsAny<Exception>(() => window.ScheduleLibraryImport(Path.Combine(_dir, "битый.donskikhlibrary")));
        Assert.False(Donskikh.Core.Database.LibraryBackup.HasPendingRestore(window.Library.Path));
        window.Close();
    }

    [AvaloniaFact]
    public async Task SearchByFieldAndSortRememberedPerList()
    {
        var window = await OpenDemoAsync(300);
        var nodes = ((IEnumerable<SidebarNode>)window.LibraryList.ItemsSource!).ToList();
        // Поиск по BPM: только темп из диапазона.
        window.SetSearchScope(Donskikh.Core.Library.SearchScope.Bpm);
        window.SearchBox.Text = "120-125";
        await WaitUntil(() => window.VisibleRows.Count > 0 && window.VisibleRows.Count < 300, "поиск по BPM");
        Assert.All(window.VisibleRows, r => Assert.InRange(r.Track.Analysis?.Bpm ?? r.Track.Bpm ?? 0, 119.5, 125.5));
        window.SearchBox.Text = "";
        window.SetSearchScope(Donskikh.Core.Library.SearchScope.All);
        await WaitUntil(() => window.VisibleRows.Count == 300, "поиск снят");

        // Сортировка «Все треки» по исполнителю, в «Избранном» — своя; вернулись — снова по исполнителю.
        window.SortBox.SelectedIndex = 5;
        Dispatcher.UIThread.RunJobs();
        window.LibraryList.SelectedItem = nodes.First(n => n.Key == "favorites");
        await WaitUntil(() => window.SortBox.SelectedIndex == 0, "в другом списке — свой порядок");
        window.LibraryList.SelectedItem = nodes.First(n => n.Key == "all");
        await WaitUntil(() => window.SortBox.SelectedIndex == 5 && window.VisibleRows.Count == 300, "сортировка вспомнилась");
        var artists = window.VisibleRows.Select(r => r.Track.DisplayArtist).ToList();
        Assert.Equal(artists.Order(StringComparer.CurrentCultureIgnoreCase), artists);
        window.Close();
    }

    [AvaloniaFact]
    public async Task MidiLearnAndKnobCrossesMiddleOnce()
    {
        var window = await OpenDemoAsync(20);
        window.PlayFromList(window.VisibleRows[0].Track);
        // «Назначить» → нажатие на любом контроллере назначает элемент; повтор сразу после — не выполняется.
        window.MidiLearnTarget = Donskikh.Core.DJ.AssignableAction.ToggleAutomix;
        window.HandleController("Akai MPK", new Donskikh.Core.DJ.MidiMessage(0xB0, 20, 0));
        Assert.Null(window.MidiLearnTarget);
        Assert.Equal(new Donskikh.Core.DJ.MidiBinding("Akai MPK", 0xB0, 0, 20), window.MidiMapping.Bindings[Donskikh.Core.DJ.AssignableAction.ToggleAutomix]);
        Assert.Contains("toggleAutomix", await window.Library!.Run(r => r.Setting("win.midiUserMapping")));
        // Ручка на кнопочном действии: срабатывает один раз при переходе через 64 вверх.
        Donskikh.Core.DJ.ControllerAction? A(byte v) => window.ControllerActionFor("Akai MPK", new Donskikh.Core.DJ.MidiMessage(0xB0, 20, v));
        Assert.Null(A(10));
        Assert.IsType<Donskikh.Core.DJ.ControllerAction.ToggleAutomix>(A(70));
        Assert.Null(A(80));
        Assert.Null(A(64));
        Assert.Null(A(30));
        Assert.IsType<Donskikh.Core.DJ.ControllerAction.ToggleAutomix>(A(65));
        // Не назначенное и не XP2 — ничего; XP2 — готовая раскладка.
        Assert.Null(window.ControllerActionFor("Akai MPK", new Donskikh.Core.DJ.MidiMessage(0x90, 1, 100)));
        Assert.IsType<Donskikh.Core.DJ.ControllerAction.Play>(window.ControllerActionFor("DDJ-XP2", new Donskikh.Core.DJ.MidiMessage(0x97, 0x0D, 100)));
        window.Close();
    }

    [AvaloniaFact]
    public async Task BoundsAndCuesWindowSnapsAndSaves()
    {
        var window = await OpenDemoAsync(20);
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Метки")).FullName;
        var file = Path.Combine(drop, "Метки.wav");
        WriteWav(file, 8);
        var id = (await window.ImportDroppedAsync([file]))[0];
        // Сетка задаётся самому треку окна: фоновый анализ плеера может успеть переанализировать файл
        // и записать свою сетку (стенд Release, 01.12) — проверяется привязка, а не анализ.
        var track = window.AllTracks.First(t => t.Id == id) with
        {
            AnalyzedAt = 1, AnalyzedBpm = 120, BeatOffset = 0.25, GridConfidence = 0.9, Bpm = null, SeratoBpm = null, SeratoFirstBeat = null,
        };
        var bounds = BoundsCuesWindow.Create(track, window.Player!, [], () => Task.FromResult<(double, double)?>(null));
        bounds.Show(window);
        // Привязка к долям: 120 BPM, первая доля 0,25 — ближайшая к 1,1 с доля 1,25.
        Assert.Equal(1.25, bounds.Detail.Snap(1.1), 6);
        bounds.Detail.CursorTime = bounds.Detail.Snap(3.4);
        bounds.Detail.Start = 0.75;
        // Метка 3 — «Поставить в курсор» (кнопка в ячейке 3).
        var rows = ((StackPanel)bounds.Content!).Children.OfType<StackPanel>().First(p => p.Children.Count == 8 && p.Children.All(c => c is StackPanel));
        var toCursor = ((StackPanel)rows.Children[2]).Children.OfType<Button>().First(); // цвет — кружками в своей полосе (0.23.0)
        toCursor.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(3.25, bounds.EditedCues[2].Start, 6);
        await window.ApplyBoundsAndCuesAsync(track, new BoundsCuesWindow.Result(0.75, null, bounds.EditedCues.Values.ToList()));
        bounds.Close();
        var library = Assert.IsType<LibraryService>(window.Library);
        var cues = await library.Run(r => r.Cues(id));
        Assert.Equal(3.25, Assert.Single(cues).Start, 6);
        Assert.Equal(0.75, window.AllTracks.First(t => t.Id == id).PlayStart);
        window.Close();
    }

    [AvaloniaFact]
    public async Task TrackSectionsAreEditedOnWaveAndSaved()
    {
        var window = await OpenDemoAsync(20);
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Части")).FullName;
        var file = Path.Combine(drop, "Части.wav");
        WriteWav(file, 8);
        var id = (await window.ImportDroppedAsync([file]))[0];
        // 120 BPM, такт 2 с; вступление до 2 с, концовка с 6 с.
        var structure = new Donskikh.Core.Mixing.MixStructure(120, 0, 0.9, 0, 2, 6, null, 6, [8, 8, 8, 8], [9, 9, 9, 9]);
        var track = window.AllTracks.First(t => t.Id == id) with
        {
            AnalyzedAt = 1, AnalyzedBpm = 120, BeatOffset = 0, GridConfidence = 0.9, CueIn = 0, CueOut = 8, MixStructure = structure,
        };
        var bounds = BoundsCuesWindow.Create(track, window.Player!, [], () => Task.FromResult<(double, double)?>(null), structure);
        var closing = bounds.ShowDialog<BoundsCuesWindow.Result?>(window);
        Assert.Equal([Donskikh.Core.Mixing.TrackSections.Kind.Intro, Donskikh.Core.Mixing.TrackSections.Kind.Main, Donskikh.Core.Mixing.TrackSections.Kind.Outro],
            bounds.Detail.Sections!.Select(x => x.Kind));
        // Масштаб до ×128.
        bounds.Detail.SetView(1000, 0);
        Assert.Equal(DetailWaveView.MaxZoom, bounds.Detail.Zoom);
        bounds.Detail.SetView(1, 0);
        // Разделить середину в курсоре и сделать вторую половину дропом.
        bounds.Detail.CursorTime = 4;
        bounds.SplitAtCursorForTest();
        Assert.Equal(2, bounds.Detail.SelectedSection);
        bounds.SetSelectedKindForTest(Donskikh.Core.Mixing.TrackSections.Kind.Drop);
        Assert.Equal(new Donskikh.Core.Mixing.TrackSections.Section(Donskikh.Core.Mixing.TrackSections.Kind.Drop, 4, 6), bounds.Detail.Sections![2]);
        // Полоса частей и линии фраз рисуются без ошибок.
        Dispatcher.UIThread.RunJobs();
        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        bounds.SaveForTest();
        var result = await closing;
        Assert.NotNull(result?.Structure);
        Assert.Equal(4, result!.Structure!.DropAt);
        await window.ApplyBoundsAndCuesAsync(track, result);
        Assert.Equal(4, (await window.Library!.Run(r => r.TrackById(id)))!.MixStructure!.DropAt);
        // Сведение берёт новые части, даже если в очереди трек с прежним строением.
        Assert.Equal(4, window.Player!.WithStructure(track).MixStructure!.DropAt);
        // Без правки частей строение не сохраняется заново.
        var again = BoundsCuesWindow.Create(track, window.Player!, [], () => Task.FromResult<(double, double)?>(null), structure);
        var closingAgain = again.ShowDialog<BoundsCuesWindow.Result?>(window);
        again.SaveForTest();
        Assert.Null((await closingAgain)!.Structure);
        // Новый анализ (другая сетка) пришёл из медиатеки — сведение берёт его, а не правку из памяти (аудит 08.12).
        var reanalyzed = result.Structure with { GridBpm = 130 };
        var fresh = window.AllTracks.Select(t => t.Id == id ? t with { MixStructure = reanalyzed } : t).ToList();
        window.Player!.LibraryChanged(fresh);
        Assert.Equal(130, window.Player!.WithStructure(fresh.First(t => t.Id == id)).MixStructure!.GridBpm);
        window.Close();
    }

    [AvaloniaFact]
    public async Task TrackDroppedUnderPlayingPlaysNext()
    {
        var window = await OpenDemoAsync(10);
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Следующим")).FullName;
        var files = Enumerable.Range(1, 4).Select(i => Path.Combine(drop, $"{i}.wav")).ToList();
        foreach (var f in files) WriteWav(f, 4);
        var ids = await window.ImportDroppedAsync(files);
        var tracks = ids.Select(id => window.AllTracks.First(t => t.Id == id)).ToList();
        var player = window.Player!;
        player.PlayList(tracks.Take(3).ToList(), 0);
        Assert.Equal(ids[0], player.CurrentTrack?.Id);
        var rows = tracks.Select((t, i) => new TrackRow(t, EntryId: 100 + i)).ToList();
        // Четвёртый перенесли прямо под играющий — он следующий (в очереди его не было — добавлен).
        var next = window.DroppedUnderPlaying(rows, [103], 1);
        Assert.Equal([ids[3]], next.Select(t => t.Id));
        player.MakeNext(next);
        Assert.Equal([ids[0], ids[3], ids[1], ids[2]], player.QueueTracks.Select(t => t.Id));
        // Перенос не под играющий — очередь не трогается.
        Assert.Empty(window.DroppedUnderPlaying(rows, [102], 3));
        window.Close();
    }

    /// <summary>Раздел DJ-программы — после своих плейлистов, со значком синхронизации; «Убрать раздел» убирает его.</summary>
    [AvaloniaFact]
    public async Task DJSectionGoesLastAndCanBeRemoved()
    {
        var window = await OpenDemoAsync(3);
        var files = window.VisibleRows.Select(r => r.Track.FilePath).ToList();
        var key = $"win.djsync.{Donskikh.Core.DJ.DJLibrarySync.Key(Donskikh.Core.DJ.DJLibrarySync.Source.Serato)}.owned";
        await window.Library!.Run(r =>
        {
            var owned = new Donskikh.Core.DJ.DJLibrarySync.Ownership();
            Donskikh.Core.DJ.DJLibrarySync.Apply(r, new([new(["Свадьба"], files)], new Dictionary<string, int>(), 0), Donskikh.Core.DJ.DJLibrarySync.Source.Serato, owned);
            r.SetSetting(key, owned.ToJson());
            r.CreatePlaylist("Я свой");
        });
        await window.ReloadAsync();
        var top = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).ToList();
        Assert.Equal(["Я свой", "Serato"], top.Select(n => n.Title));
        Assert.Equal(Donskikh.Core.DJ.DJLibrarySync.Source.Serato, top[1].DJSource);
        Assert.Equal("IconRefresh", top[1].Icon);

        await window.RemoveDJSectionAsync(Donskikh.Core.DJ.DJLibrarySync.Source.Serato, ask: false);
        await WaitUntil(() => ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).Select(n => n.Title).SequenceEqual(["Я свой"]), "раздел Serato убран");
        window.Close();
    }

    /// <summary>Узкое окно (1366×768 при 125 %): служебные колонки не сжимаются в полоску — лучше прокрутка вбок.</summary>
    [AvaloniaFact]
    public async Task NarrowWindowKeepsKeyColumnReadable()
    {
        var window = await OpenDemoAsync(20);
        window.Width = 1092;
        window.Height = 600;
        await WaitUntil(() => window.TrackGrid.Bounds.Width is > 0 and < 900, "узкая таблица", detail: () => $"{window.TrackGrid.Bounds.Width}");
        await Task.Delay(100);
        var key = window.TrackGrid.Columns.First(c => (string?)c.Tag == "key");
        var bpm = window.TrackGrid.Columns.First(c => (string?)c.Tag == "bpm");
        Assert.True(key.ActualWidth >= 84, $"«Тональность» {key.ActualWidth}");
        Assert.True(bpm.ActualWidth >= 54, $"BPM {bpm.ActualWidth}");
        window.Close();
    }

    [Fact]
    public void SidebarMoveToPlacesItemOnTarget()
    {
        Assert.Equal([2L, 3, 1, 4], MainWindow.MoveTo([1L, 2, 3, 4], 1L, 3L)); // вниз — после цели
        Assert.Equal([1L, 4, 2, 3], MainWindow.MoveTo([1L, 2, 3, 4], 4L, 2L)); // вверх — перед целью
        Assert.Equal([1L, 2, 3], MainWindow.MoveTo([1L, 2, 3], 2L, 2L));
        Assert.Equal([1L, 2, 3], MainWindow.MoveTo([1L, 2, 3], 9L, 2L));
    }

    /// <summary>0.20: порядок папок, плейлистов и закреплённых перетаскиванием сохраняется в медиатеке.</summary>
    [AvaloniaFact]
    public async Task SidebarOrderByDragIsSaved()
    {
        var window = await OpenDemoAsync(0);
        var dirs = new[] { "Первая", "Вторая" }.Select(n => Directory.CreateDirectory(Path.Combine(_dir, "Порядок", n)).FullName).ToList();
        foreach (var d in dirs) WriteWav(Path.Combine(d, "1.wav"), 2);
        foreach (var d in dirs) await window.ImportFolderAsync(d);
        List<long> Ours() => window.RootFolders().Where(r => r.Title is "Первая" or "Вторая").Select(r => r.Id).ToList();
        await WaitUntil(() => Ours().Count == 2, "две папки", 10000);
        var folders = Ours();
        await window.MoveFolderToAsync(folders[1], folders[0]);
        await WaitUntil(() => Ours().SequenceEqual([folders[1], folders[0]]), "папки поменялись местами");

        var a = await window.Library!.Run(r => r.CreatePlaylist("А"));
        var b = await window.Library!.Run(r => r.CreatePlaylist("Б"));
        var c = await window.Library!.Run(r => r.CreatePlaylist("В"));
        await window.ReloadAsync();
        await window.MovePlaylistToAsync(c, a);
        await WaitUntil(() => ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).Select(n => n.PlaylistId!.Value).SequenceEqual([c, a, b]), "плейлист «В» первым");

        await window.SetPinnedAsync($"playlist:{a}", true);
        await window.SetPinnedAsync($"playlist:{b}", true);
        await window.MovePinToAsync($"playlist:{b}", $"playlist:{a}");
        Assert.Equal([$"playlist:{b}", $"playlist:{a}"], window.Pins);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SeveralFoldersAreRemovedAndSortedByName()
    {
        var window = await OpenDemoAsync(0);
        var dirs = new[] { "Я папка", "А папка" }.Select(n => Directory.CreateDirectory(Path.Combine(_dir, "Папки", n)).FullName).ToList();
        foreach (var d in dirs) WriteWav(Path.Combine(d, "1.wav"), 2);
        foreach (var d in dirs) await window.ImportFolderAsync(d);
        bool Ours((long Id, string Title, int Tracks) r) => r.Title.EndsWith("папка", StringComparison.Ordinal);
        await WaitUntil(() => window.RootFolders().Count(Ours) == 2, "две папки в боковой панели", 10000);
        var before = window.RootFolders().Select(r => r.Title).ToList();
        // Упорядочить по имени и вернуть.
        await window.SortFoldersByNameAsync();
        Assert.Equal(["А папка", "Я папка"], window.RootFolders().Where(Ours).Select(r => r.Title));
        await window.SortFoldersByNameAsync(); // второй раз — прежний порядок для отмены не затирается
        await window.RestoreFolderOrderAsync();
        Assert.Equal(before, window.RootFolders().Select(r => r.Title));
        var roots = window.RootFolders().Where(Ours).ToList();
        // Окно выбора: отмеченная заранее и «Отметить все».
        var choose = RemoveFoldersWindow.Create(roots, new HashSet<long> { roots[0].Id });
        Assert.Equal([roots[0].Id], choose.Checked);
        choose.CheckAllForTest();
        Assert.Equal(2, choose.Checked.Count);
        // Убрать все сразу.
        await window.RemoveFoldersAsync(choose.Checked, confirmed: true);
        Assert.DoesNotContain(window.RootFolders(), Ours);
        Assert.DoesNotContain(window.AllTracks, t => dirs.Any(d => t.FilePath.StartsWith(d, StringComparison.Ordinal)));
        window.Close();
    }

    [AvaloniaFact]
    public async Task StopAfterTrackPreviewPausesAndResumesMain()
    {
        var window = await OpenDemoAsync(10);
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Прослушка")).FullName;
        var a = Path.Combine(drop, "основной.wav");
        var b = Path.Combine(drop, "прослушка.wav");
        WriteWav(a, 6); WriteWav(b, 6);
        var ids = await window.ImportDroppedAsync([a, b]);
        var player = window.Player!;
        player.PlayList([window.AllTracks.First(t => t.Id == ids[0])], 0);
        var watch = Stopwatch.StartNew();
        while (!player.IsPlaying && watch.ElapsedMilliseconds < 3000) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        SkipWithoutSound(window, player);
        // Прослушка в общий выход: основной на паузе, после остановки — дальше с того же места.
        Assert.True(player.PreviewSharesMainOutput);
        player.StartPreview(window.AllTracks.First(t => t.Id == ids[1]), 1.0);
        Assert.Equal(ids[1], player.PreviewTrackId);
        await WaitUntil(() => !player.IsPlaying, "основной на паузе (после затухания)", 3000);
        await WaitUntil(() => player.PreviewPosition > 1.05, "прослушка идёт с 1 с", 3000);
        Assert.InRange(player.PreviewPosition, 1.0, 4.0);
        player.StopPreview();
        Assert.Null(player.PreviewTrackId);
        await WaitUntil(() => player.IsPlaying, "основной трек продолжил", 3000);
        window.Close();
    }

    [AvaloniaFact]
    public async Task M3UFromAnotherComputerBecomesPlaylist()
    {
        var window = await OpenDemoAsync(200);
        var picked = window.VisibleRows.Take(5).Select(r => r.Track).ToList();
        // M3U с Mac: другие корневые папки, «/» вместо «\» — треки находятся по имени файла и папке.
        var m3u = Path.Combine(_dir, "сет.m3u8");
        File.WriteAllText(m3u, "#EXTM3U\n" + string.Join("\n", picked.Select(t =>
            "/Volumes/USB/" + Path.GetFileName(Path.GetDirectoryName(t.FilePath)) + "/" + Path.GetFileName(t.FilePath))) + "\n/Volumes/USB/нет такого.mp3\n");
        await window.ImportPlaylistFileAsync(m3u);
        await WaitUntil(() => window.VisibleRows.Count == 5, "плейлист из M3U");
        Assert.Equal(picked.Select(t => t.Id), window.VisibleRows.Select(r => r.Track.Id));
        var node = Assert.IsType<SidebarNode>(window.PlaylistTree.SelectedItem);
        Assert.Equal("сет", node.Title);
        Assert.Contains("найдено 5 из 6", window.StatusText.Text);
        window.Close();
    }

    [AvaloniaFact]
    public async Task MacPortablePlaylistIsMatchedByTags()
    {
        var window = await OpenDemoAsync(200);
        var t = window.VisibleRows[7].Track;
        var file = Path.Combine(_dir, "от друга.donskikhplaylist");
        File.WriteAllText(file, $$"""
            {"format":"donskikh-playlist","version":1,"name":"От друга","createdAt":"2026-11-24T10:00:00Z",
             "tracks":[{"title":"{{t.Title.ToUpperInvariant()}}","artist":"{{t.Artist}}","duration":{{(t.Duration + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)}},"fileName":"нет.mp3"}]}
            """);
        await window.ImportPlaylistFileAsync(file);
        await WaitUntil(() => window.PlaylistTree.SelectedItem is SidebarNode { Title: "От друга" } && window.VisibleRows.Count == 1, "плейлист от друга");
        Assert.Equal(t.Id, window.VisibleRows[0].Track.Id);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SmartAndNestedPlaylistsShowInSidebar()
    {
        var window = await OpenDemoAsync(500);
        var lib = window.Library!;
        var expected = window.VisibleRows.Count(r => r.Track.CamelotKey == "8A");
        var parent = await lib.Run(r => r.CreatePlaylist("Свадьба"));
        await lib.Run(r => r.CreatePlaylist("Медленные", parent));
        await lib.Run(r => r.CreatePlaylist("Всё в 8A", null, new Donskikh.Core.Playlists.SmartPlaylistDefinition
        {
            Root = new() { Rules = [new() { Field = Donskikh.Core.Playlists.SmartField.Camelot, Operator = Donskikh.Core.Playlists.SmartOperator.EqualTo, Value = "8A" }] },
        }));
        await window.ReloadAsync();
        var nodes = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).ToList();
        Assert.Equal(["Свадьба", "Всё в 8A"], nodes.Select(n => n.Title));
        Assert.Equal("Медленные", Assert.Single(nodes[0].Children).Title);
        Assert.True(nodes[1].IsSmart);
        Assert.Equal(expected, nodes[1].Count);
        window.PlaylistTree.SelectedItem = nodes[1];
        await WaitUntil(() => window.VisibleRows.Count == expected, "треки умного плейлиста");
        Assert.All(window.VisibleRows, r => Assert.Equal("8A", r.Track.CamelotKey));
        Assert.Null(window.LibraryList.SelectedItem);
        Assert.Null(window.FolderTree.SelectedItem);
        window.Close();
    }

    /// <summary>0.20: «Музыкальная библиотека», «Статистика» пунктом и страницей, сворачивание разделов запоминается.</summary>
    [AvaloniaFact]
    public async Task SidebarSectionsCollapseAndStatisticsIsAPage()
    {
        var window = await OpenDemoAsync(10);
        var nodes = ((IEnumerable<SidebarNode>)window.LibraryList.ItemsSource!).ToList();
        Assert.Equal("Музыкальная библиотека", nodes[0].Title);
        var statsIndex = nodes.FindIndex(n => n.Key == "statistics");
        Assert.True(statsIndex > nodes.FindIndex(n => n.Key == "history") && statsIndex < nodes.FindIndex(n => n.Key == "duplicates"),
            "«Статистика» между «Историей» и «Дубликатами», как на Mac");

        window.OpenStatistics();
        await WaitUntil(() => window.StatisticsPage != null && window.AltView.IsVisible && !window.TrackGrid.IsVisible, "страница статистики");
        await WaitUntil(() => window.StatisticsPage!.Report != null, "отчёт статистики");
        Assert.Equal("statistics", Assert.IsType<SidebarNode>(window.LibraryList.SelectedItem).Key);
        window.LibraryList.SelectedItem = nodes.First(n => n.Key == "all");
        await WaitUntil(() => window.TrackGrid.IsVisible && window.StatisticsPage == null, "назад к таблице");

        Assert.False(window.IsSectionCollapsed("Folders"));
        window.FoldersToggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(window.IsSectionCollapsed("Folders"));
        Assert.False(window.FoldersSection.IsVisible);
        Assert.Contains("collapsed", window.FoldersToggle.Classes);
        Assert.Equal("Folders", await window.LibrarySettingAsync(MainWindow.SidebarCollapsedSettingKey));
        window.FoldersToggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(window.FoldersSection.IsVisible);
        window.Close();
    }

    /// <summary>0.20: «Все папки» — строка в разделе «Папки» и страница-таблица с меню.</summary>
    [AvaloniaFact]
    public async Task AllFoldersPageListsFolders()
    {
        var window = await OpenDemoAsync(10);
        // На Windows рядом ещё «Загрузки».
        var node = Assert.Single((IEnumerable<SidebarNode>)window.AllFoldersList.ItemsSource!, n => n.Source is TrackSource.AllFolders);
        Assert.Equal("allFolders", node.Key);
        window.AllFoldersList.SelectedItem = node;
        await WaitUntil(() => window.AltView.IsVisible && !window.TrackGrid.IsVisible, "страница папок");
        Assert.Null(window.LibraryList.SelectedItem);
        var folder = Assert.Single(window.FoldersPageRows);
        Assert.Equal("Ожидает проверки", MainWindow.FolderStatusText(folder with { ScanStatus = "pending" }, true));
        Assert.Equal("Недоступна", MainWindow.FolderStatusText(folder, false));
        Assert.Equal("Готово", MainWindow.FolderStatusText(folder with { ScanStatus = "done" }, true));
        window.Close();
    }

    [Fact]
    public void AlbumGridStretchesWithWindow()
    {
        foreach (var width in new[] { 400.0, 800, 985, 1400, 2200 })
        {
            var (card, art) = MainWindow.AlbumCardSize(width);
            Assert.InRange(card, 150, 200);
            Assert.Equal(card - 16, art);
            var columns = Math.Floor(width / (card + 14));
            Assert.True(columns * (card + 14) <= width, $"{width}: карточки помещаются в ряд");
            Assert.True(width - columns * (card + 14) < card + 14 || card == 200, $"{width}: справа не пусто");
        }
    }

    /// <summary>Правый щелчок по волне: без трека меню нет; с треком — «Поставить метку здесь» 1–8, затем переход и удаление.</summary>
    [AvaloniaFact]
    public async Task StopAfterTrackWaveMenuSetsJumpsAndDeletesCue()
    {
        var window = await OpenDemoAsync(5);
        Assert.Null(window.BuildWaveMenu(0.5));
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Волна")).FullName;
        var a = Path.Combine(drop, "1.wav");
        WriteWav(a, 6);
        var ids = await window.ImportDroppedAsync([a]);
        var player = window.Player!;
        player.PlayList([window.AllTracks.First(t => t.Id == ids[0])], 0);
        var watch = Stopwatch.StartNew();
        while (!player.IsPlaying && watch.ElapsedMilliseconds < 3000) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        SkipWithoutSound(window, player);
        player.SetQuantizeCues(false);
        // Метки трека читаются из базы в фоне после загрузки — дождаться, чтобы чтение не затёрло новую метку.
        for (var settle = Stopwatch.StartNew(); settle.ElapsedMilliseconds < 500;) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        var menu = Assert.IsType<ContextMenu>(window.BuildWaveMenu(0.5));
        var set = Assert.IsType<MenuItem>(menu.Items[0]);
        Assert.Equal(Donskikh.Core.DJ.CuePoint.SlotCount, set.Items.Count);
        ((MenuItem)set.Items[2]!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Donskikh.Core.DJ.CuePoint? cue = null;
        await WaitUntil(() => (cue = player.Cue(Donskikh.Core.DJ.CueKind.Hot, 2)) != null, "метка 3 поставлена");
        Assert.InRange(cue!.Start, 2.5, 3.5);
        Assert.Equal(0.5, player.WaveFraction(cue.Start)!.Value, 1);
        menu = window.BuildWaveMenu(0.1)!;
        Assert.Equal(4, menu.Items.Count); // поставить, перейти, черта, удалить
        var delete = Assert.IsType<MenuItem>(menu.Items[3]);
        ((MenuItem)delete.Items[0]!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        await WaitUntil(() => player.Cue(Donskikh.Core.DJ.CueKind.Hot, 2) == null, "метка удалена");
        player.Stop();
        window.Close();
    }

    [AvaloniaFact]
    public async Task EqualizerThumbsAreNotClipped()
    {
        var window = await OpenDemoAsync(10);
        window.OpenEqualizer();
        Dispatcher.UIThread.RunJobs();
        var eq = Assert.IsType<EqualizerWindow>(window.EqualizerWindowInstance);
        var thumb = eq.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>().First();
        // Ни один предок кружка в пределах ползунка не обрезает его (раньше рамка шаблона резала кружок наполовину).
        for (var v = thumb.GetVisualParent(); v is not null and not Slider; v = v.GetVisualParent())
            Assert.False(v.ClipToBounds, $"{v.GetType().Name} обрезает кружок ползунка");
        eq.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task EqualizerWindowDrivesPlayerAndRemembersSettings()
    {
        var window = await OpenDemoAsync(10);
        window.OpenEqualizer();
        Dispatcher.UIThread.RunJobs();
        var eq = Assert.IsType<EqualizerWindow>(window.EqualizerWindowInstance);
        var sliders = eq.GetVisualDescendants().OfType<Slider>().Where(s => s.Orientation == Avalonia.Layout.Orientation.Vertical).ToList();
        Assert.Equal(31, sliders.Count); // предусиление + 30 полос
        sliders[17].Value = 6; // полоса 1 кГц (после предусиления)
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.Player!.Equalizer.IsEnabled);
        Assert.Equal(6, window.Player.Equalizer.Gains[16]);
        Assert.Null(window.Player.Equalizer.PresetId); // вручную
        eq.SelectPreset("bass"); // «Усиление баса» в группе «Встроенные»
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("bass", window.Player.Equalizer.PresetId);
        eq.Close();
        var saved = await window.Library!.Run(r => r.Setting("win.eq"));
        Assert.Contains("\"presetID\":\"bass\"", saved);
        window.Close();
    }

    [AvaloniaFact]
    public async Task LoudnessIsCalculatedForTracksWithoutTags()
    {
        var window = await OpenDemoAsync(0);
        var music = Path.Combine(_dir, "music");
        Directory.CreateDirectory(music);
        foreach (var f in new[] { "tone.flac", "tone.wav", "tone.mp3" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", f), Path.Combine(music, f));
        await window.ImportFolderAsync(music);
        // На облачной Windows импорт однажды не дал строк (09.12) — в сообщении сбоя строка состояния и число строк.
        await WaitUntil(() => window.VisibleRows.Count == 3, "импорт",
                        detail: () => $"строк {window.VisibleRows.Count}, состояние «{window.StatusText.Text}»");
        Assert.All(window.VisibleRows, r => Assert.Null(r.Track.ReplayGain));
        var messages = new List<string>();
        await window.CalculateLoudnessAsync(new Progress<string>(messages.Add));
        await WaitUntil(() => window.VisibleRows.All(r => r.Track.ReplayGain != null), "громкость");
        Assert.All(window.VisibleRows, r => Assert.True(r.Track.ReplayGainIsCalculated));
        var gains = window.VisibleRows.Select(r => r.Track.RgCalcTrackGain!.Value).ToList();
        Assert.True(gains.Max() - gains.Min() < 0.5, "один и тот же тон — одна громкость");
        window.Close();
    }

    [AvaloniaFact]
    public async Task ImportedTracksAreAnalyzedInBackground()
    {
        var window = await OpenDemoAsync(0);
        var music = Path.Combine(_dir, "music");
        Directory.CreateDirectory(music);
        foreach (var f in new[] { "tone.flac", "tone.wav", "tone.mp3", "tone-aac.m4a" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", f), Path.Combine(music, f));
        await window.ImportFolderAsync(music);
        await WaitUntil(() => window.VisibleRows.Count == 4 && window.VisibleRows.All(r => r.Track.IsAnalyzed), "анализ после импорта");
        Assert.All(window.VisibleRows, r =>
        {
            Assert.NotNull(r.Track.Loudness);
            Assert.True(r.Track.CueOut > r.Track.CueIn);
        });
        Assert.Equal((4, 0, 4), await window.Library!.Run(r => r.AnalysisCounts()));
        await WaitUntil(() => !window.Analysis!.IsRunning && !window.AnalysisStrip.IsVisible, "строка анализа скрыта");

        // «Проанализировать заново» — трек снова в очереди и снова проанализирован.
        var first = window.VisibleRows[0].Track;
        var before = first.AnalyzedAt;
        await Task.Delay(20);
        await window.Analysis!.ReanalyzeAsync([first.Id]);
        await WaitUntil(() => window.VisibleRows.First(r => r.Track.Id == first.Id).Track.AnalyzedAt > before, "повторный анализ");
        window.Close();
    }

    [Fact]
    public void AnalysisOutcomeKeepsMissingFilesInQueue()
    {
        var track = new Track { Id = 1, FilePath = Path.Combine(_dir, "нет-такого.mp3"), Title = "x", Format = "MP3" };
        var gone = AnalysisService.Evaluate(track, (_, _) => throw new InvalidOperationException(), CancellationToken.None);
        Assert.IsType<AnalysisService.Outcome.Unavailable>(gone);

        var broken = Path.Combine(_dir, "битый.mp3");
        File.WriteAllBytes(broken, new byte[1000]);
        var badTrack = track with { FilePath = broken };
        var failed = AnalysisService.Evaluate(badTrack, (t, ct) => Donskikh.Audio.Analysis.AudioAnalyzer.Analyze(t.AudioPath, ct: ct), CancellationToken.None);
        Assert.IsType<AnalysisService.Outcome.Failed>(failed);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.IsType<AnalysisService.Outcome.Cancelled>(AnalysisService.Evaluate(badTrack, (_, _) => throw new OperationCanceledException(), cts.Token));
    }

    /// <summary>Mac 1.1.14: файл перезаписали, пока шёл анализ, — результат про старый звук не записывается.</summary>
    [Fact]
    public void AnalysisOfChangedFileIsNotSaved()
    {
        var file = Path.Combine(_dir, "трек.mp3");
        File.WriteAllBytes(file, new byte[1000]);
        var track = new Track { Id = 1, FilePath = file, Title = "x", Format = "MP3" };
        var result = new Donskikh.Audio.Analysis.TrackAnalysis(120, 0, "Am", 0, 10, -10, 0.9);
        Assert.IsType<AnalysisService.Outcome.Analyzed>(AnalysisService.Evaluate(track, (_, _) => result, CancellationToken.None));
        var changed = AnalysisService.Evaluate(track, (_, _) => { File.WriteAllBytes(file, new byte[2000]); return result; }, CancellationToken.None);
        Assert.IsType<AnalysisService.Outcome.Unavailable>(changed);
    }

    /// <summary>Mac 1.1.15: установщики, скачанные плеером, удаляются, когда их версия уже стоит; чужие — нет.</summary>
    [Fact]
    public void InstalledInstallersAreRemoved()
    {
        var old = Path.Combine(_dir, "DONSKIKH-Media-Player-0.16.4-setup.exe");
        var newer = Path.Combine(_dir, "DONSKIKH-Media-Player-9.0.0-setup.exe");
        var foreign = Path.Combine(_dir, "DONSKIKH-Media-Player-0.10.0-setup.exe");
        foreach (var f in new[] { old, newer, foreign }) File.WriteAllBytes(f, [1]);
        AppState.Update(s => s with { DownloadedInstallers = new() { [old] = "0.16.4", [newer] = "9.0.0" } });
        Assert.Equal(1, UpdateService.RemoveInstalledInstallers("0.17.0"));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(newer));   // ещё не установлен
        Assert.True(File.Exists(foreign)); // не скачивался плеером
        Assert.Equal(["9.0.0"], AppState.Load().DownloadedInstallers!.Values.ToArray());
    }

    [AvaloniaFact]
    public async Task CuePadsPanelAndControllerBrowse()
    {
        var window = await OpenDemoAsync(50);
        window.ShowCuePads(true);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(window.CuePads);
        Assert.True(window.CuePadsHost.IsVisible);
        Assert.False(window.CuePads!.IsEnabled, "без трека пэды неактивны");
        // Энкодер браузера XP2: с пустого выделения — первая строка, дальше на 3 вниз и на 1 вверх.
        window.TrackGrid.SelectedItem = null;
        window.PerformController(new Donskikh.Core.DJ.ControllerAction.Browse(1));
        window.PerformController(new Donskikh.Core.DJ.ControllerAction.Browse(3));
        window.PerformController(new Donskikh.Core.DJ.ControllerAction.Browse(-1));
        Assert.Equal(window.DisplayedRows()[2], window.TrackGrid.SelectedItem);
        window.ShowCuePads(false);
        Assert.Null(window.CuePads);
        Assert.Equal("0", await window.Library!.Run(r => r.Setting("win.cuePads")));
        window.Close();
    }

    [AvaloniaFact]
    public async Task ProblemReportCollectsLibraryAndHidesNames()
    {
        var window = await OpenDemoAsync(50);
        var text = await window.ReportTextAsync(new Donskikh.Core.DiagnosticReport.Options("Не играет", "@tester"));
        Assert.Contains("Треков: 50", text);
        Assert.Contains("Названия файлов: скрыты", text);
        Assert.Contains("Не играет", text);
        Assert.Contains("== Журнал ==", text);
        Assert.DoesNotContain(Environment.UserName + "\\", text);
        var report = window.OpenReport(idea: false, afterCrash: true);
        Dispatcher.UIThread.RunJobs();
        Assert.True(report.IsVisible);
        Assert.Equal("Отчёт о проблеме", report.Title);
        report.Close();
        window.Close();
    }

    [AvaloniaFact]
    public void UpdateWindowShowsNotesAsText()
    {
        Assert.Equal("Что нового\n• Иконка\n  • вложенный", UpdateWindow.NotesText("## Что нового\n- **Иконка**\n  - вложенный"));
        var release = new Donskikh.Core.AppRelease("9.0.0", "9.0.0", "- Новое", "https://example.com", "https://example.com/a-win-x64-setup.exe", 52_000_000);
        var window = new UpdateWindow(new UpdateService(new HttpClient(), "0.11.0"), release);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Доступна новая версия", window.Title);
        window.Close();
    }

    [Fact]
    public void UpdateStorageOnlyAcceptsTheWindowsObjectForThisVersion()
    {
        const string prefix = "https://s3.cloud.ru/donskikh-player/windows-releases/";
        const string name = "DONSKIKH-Media-Player-0.19.0-win-x64-setup.exe";
        var url = prefix + new string('a', 64) + "/" + name + "?X-Amz-Signature=test";
        Assert.True(UpdateService.IsWindowsStorage(new Uri(url), "0.19.0"));
        Assert.False(UpdateService.IsWindowsStorage(new Uri(url), "0.18.0"));
        Assert.False(UpdateService.IsWindowsStorage(new Uri(url.Replace("windows-releases", "releases")), "0.19.0"));
        Assert.False(UpdateService.IsWindowsStorage(new Uri(url.Replace("s3.cloud.ru", "s3.cloud.ru.example")), "0.19.0"));
    }

    [Fact]
    public void DownloadedUpdateMustBeAnInstaller()
    {
        var dir = Directory.CreateTempSubdirectory("donskikh-upd-").FullName;
        try
        {
            var page = Path.Combine(dir, "page.exe");
            File.WriteAllText(page, "<html>Not Found</html>");
            Assert.Throws<IOException>(() => UpdateService.CheckInstaller(page, null));
            var exe = Path.Combine(dir, "setup.exe");
            File.WriteAllBytes(exe, [(byte)'M', (byte)'Z', 0, 0, 1, 2]);
            UpdateService.CheckInstaller(exe, 6);
            Assert.Throws<IOException>(() => UpdateService.CheckInstaller(exe, 1000)); // оборвалось
        }
        finally { Directory.Delete(dir, true); }
    }

    [AvaloniaFact]
    public async Task PlayUpdatesOnlyItsRowWithoutFullReload()
    {
        // Mac 1.1.6–1.1.7: после прослушивания обновляется строка, медиатека не перечитывается целиком.
        var window = await OpenDemoAsync(200);
        var track = window.VisibleRows[5].Track;
        await window.Library!.Run(r => r.RecordPlay(track.Id));
        var reloadsBefore = window.ReloadCount;
        await window.RefreshTracksAsync([track.Id]);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(reloadsBefore, window.ReloadCount);
        Assert.Equal(track.PlayCount + 1, window.VisibleRows.Single(r => r.Track.Id == track.Id).Track.PlayCount);
        Assert.Equal(200, window.VisibleRows.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task DonorWindowsAndLinkParsing()
    {
        Assert.Equal("donskikh://confirm?t=abc", StartupOptions.Parse(["donskikh://confirm?t=abc"]).DonorLink);
        Assert.Equal("C:\\Загрузки\\Ключ дона.donskikhkey", StartupOptions.Parse(["C:\\Загрузки\\Ключ дона.donskikhkey"]).DonorLink);
        Assert.Null(StartupOptions.Parse(["--play"]).DonorLink);
        // Перезапуск: новый плеер знает, чьего выхода ждать; со ссылкой дона — отбрасывается, как остальные ключи.
        Assert.Equal(1234, StartupOptions.Parse(["--restarted-from", "1234"]).RestartedFrom);
        Assert.Null(StartupOptions.Parse(["donskikh://confirm?t=abc", "--restarted-from", "1234"]).RestartedFrom);
        // Аудит 01.12: кавычка в ссылке не протаскивает проверочные ключи — при ссылке всё остальное отбрасывается.
        var smuggled = StartupOptions.Parse(["donskikh://confirm?t=abc", "--record", "C:\\x.wav", "--import", "C:\\", "--update-now"]);
        Assert.Equal("donskikh://confirm?t=abc", smuggled.DonorLink);
        Assert.Null(smuggled.RecordPath);
        Assert.Null(smuggled.ImportFolder);
        Assert.False(smuggled.UpdateNow);
        // Подставной сервер обновлений — только на этом компьютере.
        Assert.True(UpdateService.IsLocal("http://127.0.0.1:8765/latest"));
        Assert.True(UpdateService.IsLocal("http://localhost:8765/latest"));
        Assert.False(UpdateService.IsLocal("https://evil.example/latest"));
        Assert.False(UpdateService.IsLocal("http://127.0.0.1.evil.example/latest"));
        var window = await OpenDemoAsync(5);
        Assert.False(MainWindow.Donor.IsConfirmed);
        var update = window.OpenDonor(DonorWindow.Mode.Update, "9.9.9");
        Dispatcher.UIThread.RunJobs();
        Assert.True(update.IsVisible);
        update.Close();
        var confirm = window.OpenDonor(DonorWindow.Mode.Confirm, acceptedFromLink: false);
        Dispatcher.UIThread.RunJobs();
        await confirm.CheckAsync(); // пустой код в сеть не уходит
        Assert.False(MainWindow.Donor.IsConfirmed);
        confirm.Close();
        // Закрытая проверка: окно ключа сразу с полем кода и кнопкой «Выйти» вместо «Позже».
        var gate = window.OpenDonor(DonorWindow.Mode.Tester);
        Dispatcher.UIThread.RunJobs();
        var texts = gate.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains(L.T("Тестовая версия — только для донов"), texts);
        Assert.NotNull(gate.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == L.T("Тестовая версия — только для донов")).Foreground); // заголовок виден
        var buttons = gate.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string).ToList();
        Assert.Contains(L.T("Выйти"), buttons);
        Assert.Contains(L.T("Подтвердить"), buttons);
        Assert.DoesNotContain(L.T("Позже"), buttons);
        gate.Close();
        window.Close();
    }

    /// <summary>Выключение Windows (WM_ENDSESSION): плеер закрывается сам и до конца — отметка запуска снята,
    /// следующий запуск не пишет «завершился неожиданно»; последующее закрытие окна ничего не делает второй раз.</summary>
    [AvaloniaFact]
    public async Task WindowsShutdownClosesCleanly()
    {
        var window = await OpenDemoAsync(50);
        var flag = Donskikh.Core.RunMarker.PathIn(AppState.Directory);
        Assert.True(File.Exists(flag), "отметка запуска");
        var closed = 0;
        window.Closed += (_, _) => closed++;
        // Выключение спросили и отменили — плеер работает как прежде (анализ, обновления, обычное закрытие сохраняет).
        window.HandleSessionMessage(MainWindow.QueryEndSessionMessage, false, IntPtr.Zero);
        window.HandleSessionMessage(MainWindow.EndSessionMessage, false, IntPtr.Zero);
        Assert.False(window.IsClosing, "после отменённого выключения плеер не «закрывается»");
        Assert.Equal(0, closed);
        window.HandleSessionMessage(MainWindow.QueryEndSessionMessage, false, IntPtr.Zero);
        window.HandleSessionMessage(MainWindow.EndSessionMessage, true, IntPtr.Zero);
        Assert.True(window.IsClosing);
        Assert.False(File.Exists(flag), "после выключения Windows отметка снята");
        Assert.Equal(1, closed);
        window.EndForSession("ещё раз");
        window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, closed);
        Assert.Equal("выключение или перезагрузка", MainWindow.SessionEndReason(IntPtr.Zero));
        Assert.Equal("выход из учётной записи", MainWindow.SessionEndReason(unchecked((IntPtr)(long)0x80000000)));
        Assert.StartsWith("программа установки", MainWindow.SessionEndReason((IntPtr)1));
        Assert.False(Donskikh.Core.RunMarker.Begin(AppState.Directory), "следующий запуск — обычный");
        Donskikh.Core.RunMarker.End(AppState.Directory);
    }

    [AvaloniaFact]
    public async Task QueueFollowsReorderInPlayingPlaylistUntilEditedByHand()
    {
        var window = await OpenDemoAsync(10);
        // Настоящие файлы: демо-треки не звучат, и плеер проматывал бы их до конца.
        var drop = Directory.CreateDirectory(Path.Combine(_dir, "Порядок")).FullName;
        var files = Enumerable.Range(1, 5).Select(i => Path.Combine(drop, $"{i}.wav")).ToList();
        foreach (var f in files) WriteWav(f, 30);
        var ids = new List<long>();
        foreach (var f in files) ids.AddRange(await window.ImportDroppedAsync([f]));
        var pid = await window.Library!.Run(r => r.CreatePlaylist("Порядок"));
        await window.Library.Run(r => r.AppendToPlaylist(pid, ids));
        await window.ReloadAsync();
        window.PlaylistTree.SelectedItem = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == pid);
        await WaitUntil(() => window.VisibleRows.Count == 5, "плейлист открыт");
        window.PlayFromList(window.VisibleRows[1].Track);
        var player = window.Player!;
        Assert.NotNull(window.FollowLink);
        await WaitUntil(() => window.CurrentTrack?.Id == ids[1], "играет второй");

        // Последний — в начало плейлиста: очередь идёт за ним, играющий остаётся.
        await window.MoveEntriesAsync(pid, [window.VisibleRows[4].EntryId!.Value], toStart: true);
        List<long> expected = [ids[4], ids[0], ids[1], ids[2], ids[3]];
        await WaitUntil(() => player.QueueTracks.Select(t => t.Id).SequenceEqual(expected), "очередь пошла за плейлистом",
            detail: () => string.Join(",", player.QueueTracks.Select(t => t.Id)));
        Assert.Equal(ids[1], window.CurrentTrack!.Id);

        // Вторая перестановка подряд — тоже.
        await window.MoveEntriesAsync(pid, [window.VisibleRows[0].EntryId!.Value], toStart: false);
        expected = [ids[0], ids[1], ids[2], ids[3], ids[4]];
        await WaitUntil(() => player.QueueTracks.Select(t => t.Id).SequenceEqual(expected), "вторая перестановка");

        // Очередь правили вручную — дальше она за плейлистом не идёт.
        window.AddTracksToQueue([window.AllTracks[7].Id], null);
        var manual = player.QueueTracks.Select(t => t.Id).ToList();
        await window.MoveEntriesAsync(pid, [window.VisibleRows[4].EntryId!.Value], toStart: true);
        await WaitUntil(() => window.VisibleRows[0].Track.Id == ids[4], "плейлист переставлен");
        Assert.Equal(manual, player.QueueTracks.Select(t => t.Id));
        window.Close();
    }

    [AvaloniaFact]
    public async Task QueueStartedFromSortedOrSearchedListDoesNotFollow()
    {
        var window = await OpenDemoAsync(10);
        var ids = window.AllTracks.Take(4).Select(t => t.Id).ToList();
        var pid = await window.Library!.Run(r => r.CreatePlaylist("Сортировка"));
        await window.Library.Run(r => r.AppendToPlaylist(pid, ids));
        await window.ReloadAsync();
        window.PlaylistTree.SelectedItem = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == pid);
        await WaitUntil(() => window.VisibleRows.Count == 4, "плейлист открыт");
        window.SortBox.SelectedIndex = 5;                         // по исполнителю — не свой порядок
        Dispatcher.UIThread.RunJobs();
        window.PlayFromList(window.VisibleRows[0].Track);
        Assert.Null(window.FollowLink);
        window.Close();
    }

    [AvaloniaFact]
    public async Task EscapeInSearchClearsItAndReturnsToList()
    {
        var window = await OpenDemoAsync(50);
        window.SearchBox.Text = window.VisibleRows[0].Track.Title;
        await WaitUntil(() => window.VisibleRows.Count is > 0 and < 50, "поиск сработал");
        Assert.False(window.HandleSearchEscape(window.TrackGrid));   // Esc не в поле поиска — не наш
        Assert.True(window.HandleSearchEscape(window.SearchBox));
        Assert.Equal("", window.SearchBox.Text);
        await WaitUntil(() => window.VisibleRows.Count == 50, "поиск снят");
        Assert.True(window.HandleSearchEscape(window.SearchBox));    // пустое поле — просто фокус в список
        window.Close();
    }

    [AvaloniaFact]
    public async Task StarClickSetsRatingAndSameStarClearsIt()
    {
        Assert.Equal(3, MainWindow.RatingAfterStarClick(0, 3));
        Assert.Equal(5, MainWindow.RatingAfterStarClick(3, 5));
        Assert.Equal(0, MainWindow.RatingAfterStarClick(4, 4));
        var window = await OpenDemoAsync(5);
        var id = window.VisibleRows[0].Track.Id;
        await window.RateFromStarAsync(window.VisibleRows[0].Track, 4);
        await WaitUntil(() => window.AllTracks.First(t => t.Id == id).Rating == 4, "оценка 4");
        await window.RateFromStarAsync(window.AllTracks.First(t => t.Id == id), 4);
        await WaitUntil(() => window.AllTracks.First(t => t.Id == id).Rating == 0, "та же звезда сняла оценку");
        window.Close();
    }

    [AvaloniaFact]
    public void CueColorPaletteShowsCirclesAndPicksColor()
    {
        string? picked = null;
        var selected = CueColorPalette.Colors[2];
        var row = CueColorPalette.Create(selected, hex => picked = hex);
        var circles = row.Children.OfType<Button>().ToList();
        Assert.Equal(CueColorPalette.Colors.Count, circles.Count);
        Assert.All(circles, c => Assert.Equal(22, c.Width));
        Assert.Equal(2.5, circles[2].BorderThickness.Left);              // выбранный — в обводке
        Assert.Equal(0, circles[0].BorderThickness.Left);
        circles[4].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(CueColorPalette.Colors[4], picked);
    }

    [AvaloniaFact]
    public async Task MuteAndMaxVolumeButtonsBesideSlider()
    {
        var window = await OpenDemoAsync(5);
        window.VolumeSlider.Value = 0.6;
        window.MuteButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, window.VolumeSlider.Value);
        Assert.Equal(L.T("Вернуть звук"), ToolTip.GetTip(window.MuteButton));
        Assert.Same(Application.Current!.FindResource("IconMute"), window.MuteIcon.Data);
        window.MuteButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0.6, window.VolumeSlider.Value, 3);           // повтор — прежняя громкость
        Assert.Equal(L.T("Без звука"), ToolTip.GetTip(window.MuteButton));
        window.MaxVolumeButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, window.VolumeSlider.Value);
        window.Width = 900;                                         // узкое окно — без «Макс.»
        await WaitUntil(() => !window.MaxVolumeButton.IsVisible, "«Макс.» спрятана в узком окне");
        Assert.True(window.MuteButton.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task NeuralBeatGridSettingIsSavedWithMacKey()
    {
        var window = await OpenDemoAsync(3);
        var player = window.Player!;
        Assert.True(player.NeuralBeatGrid);                                       // по умолчанию — включено, как на Mac
        try
        {
            player.NeuralBeatGrid = false;
            Assert.False(Donskikh.Audio.Analysis.AudioAnalyzer.UseBeatThis);
            await WaitUntil(() => window.Library!.Run(r => r.Setting("library.neuralBeatGrid")).Result == "0", "выбор сохранён");
        }
        finally { player.NeuralBeatGrid = true; }
        Assert.True(Donskikh.Audio.Analysis.AudioAnalyzer.UseBeatThis);
        window.Close();
    }
}

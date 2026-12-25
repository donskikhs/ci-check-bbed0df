using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>0.19.11: лишняя работа окна при анализе (e8d84a), файлы на нужное место (голосовое 25.12).</summary>
public sealed class TesterFeedback01911Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-01911-").FullName;

    public TesterFeedback01911Tests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UiTest");
    }

    public void Dispose()
    {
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

    private static void Render()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenAsync(int count = 5)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, count));
        window.Show();
        await Until(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == count, "таблица");
        Render();
        return window;
    }

    private static async Task<long> OpenPlaylistAsync(MainWindow window, IReadOnlyList<long> ids)
    {
        long id = 0;
        await window.ChangeAsync(r => { id = r.CreatePlaylist("Свадьба"); r.AppendToPlaylist(id, ids.ToList()); });
        window.PlaylistTree.SelectedItem = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == id);
        await Until(() => window.VisibleRows.Count == ids.Count && window.VisibleRows.All(r => r.EntryId != null), "плейлист открыт");
        Render();
        return id;
    }

    private static Task<IReadOnlyList<long>> Own(MainWindow window, long playlist) => window.Library!.Run(r => r.PlaylistOwnTrackIds(playlist));

    private string MakeFile(string name)
    {
        var path = Path.Combine(_dir, name);
        TesterFeedback0191Tests.WriteTone(path, 300, 5);
        return path;
    }

    private static void Drag(Window window, Point at, string path, bool drop = true)
    {
        var item = new DataTransferItem();
        item.Set(DataFormat.Text, path);
        var data = new DataTransfer();
        data.Add(item);
        window.DragDrop(at, RawDragEventType.DragEnter, data, DragDropEffects.Copy);
        window.DragDrop(at, RawDragEventType.DragOver, data, DragDropEffects.Copy);
        if (drop) window.DragDrop(at, RawDragEventType.Drop, data, DragDropEffects.Copy);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Точка в верхней или нижней части строки таблицы.</summary>
    private static Point InRow(MainWindow window, int index, double part)
    {
        var target = window.VisibleRows[index];
        var row = window.GetVisualDescendants().OfType<DataGridRow>().First(r => ReferenceEquals(r.DataContext, target));
        return row.TranslatePoint(new Point(60, row.Bounds.Height * part), window)!.Value;
    }

    // ── Обновление строк ──────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task AnalysedTracksAreShownWithoutRebuildingTheTable()
    {
        var window = await OpenAsync();
        var rows = window.VisibleRows.ToList();
        var id = rows[1].Track.Id;
        var builds = window.ViewBuilds;
        await window.Library!.Run(r => r.SetRating([id], 5));
        await window.RefreshTracksAsync([id]);
        Assert.Equal(builds, window.ViewBuilds);
        Assert.Same(rows[1], window.VisibleRows[1]); // строка та же, данные новые
        Assert.Equal(5, window.VisibleRows[1].Track.Rating);
        Assert.Equal(5, window.AllTracksForPanel.First(t => t.Id == id).Rating);
        window.Close();
    }

    // ── Анализ ────────────────────────────────────────────────────────────────

    private async Task<MainWindow> OpenWithFilesAsync(int count)
    {
        var window = await OpenAsync(1);
        var files = Enumerable.Range(1, count).Select(i => MakeFile($"{i:00}.wav")).ToList();
        await window.Library!.Run(r => new LibraryImporter(r.Database).ImportFiles(files));
        await window.ReloadAsync();
        return window;
    }

    /// <summary>Каждый трек уходит окну один раз; раньше каждая весть повторяла всю пачку с начала.</summary>
    [AvaloniaFact]
    public async Task EveryAnalysedTrackIsReportedOnce()
    {
        var window = await OpenWithFilesAsync(13);
        var sent = new ConcurrentQueue<long>();
        var service = new AnalysisService(window.Library!);
        service.TracksAnalyzed += ids => { foreach (var id in ids) sent.Enqueue(id); };
        service.AnalyzePending();
        await Until(() => service.Completion.IsCompleted, "анализ закончен");
        Assert.Equal(13, sent.Count);
        Assert.Equal(13, sent.Distinct().Count());
        window.Close();
    }

    /// <summary>То, что скоро заиграет, анализируется первым, и ни один трек — дважды.</summary>
    [AvaloniaFact]
    public async Task SoonPlayingTracksGoFirst()
    {
        var window = await OpenWithFilesAsync(8);
        var tracks = window.AllTracksForPanel.Where(t => t.AnalyzedAt == null && File.Exists(t.FilePath)).OrderByDescending(t => t.Id).ToList();
        Assert.Equal(8, tracks.Count);
        var last = tracks[^1]; // обычным порядком — самый последний
        var order = new ConcurrentQueue<long>();
        var service = new AnalysisService(window.Library!)
        {
            Upcoming = () => [last],
            Analyzer = (t, _) => { order.Enqueue(t.Id); throw new InvalidOperationException("проба"); },
        };
        service.AnalyzePending();
        await Until(() => service.Completion.IsCompleted, "анализ закончен");
        Assert.Contains(last.Id, order.Take(AnalysisService.Concurrency));
        Assert.Equal(order.Count, order.Distinct().Count());
        Assert.All(tracks, t => Assert.Contains(t.Id, order));
        window.Close();
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(40, "")]
    [InlineData(300, "5 мин")]
    [InlineData(39_300, "11 ч")]
    public void TimeLeftIsReadable(int? seconds, string expected)
    {
        var text = MainWindow.LeftText(seconds is { } s ? TimeSpan.FromSeconds(s) : null);
        if (expected == "") Assert.Equal("", text); else Assert.EndsWith(expected, text);
    }

    // ── Файл на нужное место ──────────────────────────────────────────────────

    [AvaloniaTheory]
    [InlineData(1, 0.2, 1)] // верхняя половина второй строки — перед ней
    [InlineData(1, 0.8, 2)] // нижняя — после
    [InlineData(4, 0.8, 5)] // под последней — в конец
    public async Task FileLandsWhereItWasDropped(int row, double part, int expected)
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var playlist = await OpenPlaylistAsync(window, ids);
        var path = MakeFile("новый.wav");
        Drag(window, InRow(window, row, part), path, drop: false);
        Assert.True(window.IsDropLineShown);
        Drag(window, InRow(window, row, part), path);
        await Until(() => window.VisibleRows.Count == 6, "трек в плейлисте");
        Assert.False(window.IsDropLineShown);
        var own = await Own(window, playlist);
        Assert.DoesNotContain(own[expected], ids);
        Assert.Equal(ids, own.Where((_, i) => i != expected));
        window.Close();
    }

    /// <summary>Список отсортирован — у места нет смысла: линии нет, трек встаёт в конец.</summary>
    [AvaloniaFact]
    public async Task SortedPlaylistTakesFileToTheEnd()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var playlist = await OpenPlaylistAsync(window, ids);
        window.FindControl<ComboBox>("SortBox")!.SelectedIndex = 1;
        Render();
        Drag(window, InRow(window, 1, 0.2), MakeFile("новый.wav"), drop: false);
        Assert.False(window.IsDropLineShown);
        Drag(window, InRow(window, 1, 0.2), Path.Combine(_dir, "новый.wav"));
        await Until(() => window.VisibleRows.Count == 6, "трек в плейлисте");
        Assert.Equal(ids, (await Own(window, playlist)).Take(5));
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MediumPlayerRespectsThePlace(bool queue)
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var playlist = await OpenPlaylistAsync(window, ids);
        window.ShowCompact(CompactMode.Medium);
        var compact = window.CompactWindow!;
        compact.Height = 1000;
        var panel = compact.Panel!;
        if (queue) window.Player!.PlayList(window.AllTracksForPanel.Where(t => ids.Contains(t.Id)).ToList(), 0);
        panel.Select(queue ? PanelSource.Queue : panel.Options.First(o => o.PlaylistId == playlist));
        await Until(() => !panel.IsLoading && panel.VisibleRows.Count == 5, "строки");
        Render();
        var item = panel.List.ContainerFromIndex(2)!;
        Drag(compact, item.TranslatePoint(new Point(40, item.Bounds.Height * 0.2), compact)!.Value, MakeFile("новый.wav"));
        await Until(() => (queue ? window.Player!.QueueTracks.Count : panel.VisibleRows.Count) == 6, "трек добавлен");
        var now = queue ? window.Player!.QueueTracks.Select(t => t.Id).ToList() : (await Own(window, playlist)).ToList();
        Assert.DoesNotContain(now[2], ids);
        Assert.Null(panel.TakeFilePlace()); // место не остаётся для следующего раза
        window.Close();
    }

    // ── Клавиши ───────────────────────────────────────────────────────────────

    private static void Press(Window window, PhysicalKey key, int times = 1)
    {
        for (var i = 0; i < times; i++) window.KeyPressQwerty(key, RawInputModifiers.None); // держат — нажатия без отпускания
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Bind(MainWindow window, HotkeyAction action, string key) =>
        window.SaveHotkeys(window.Hotkeys.Assign(new KeyCombo(key, HotkeyModifiers.None), action).Settings);

    [AvaloniaFact]
    public async Task SingleKeyQueuesTheSelectedTrack()
    {
        var window = await OpenWithFilesAsync(4); // настоящие файлы: на пропавшем плеер сам ушёл бы дальше
        var tracks = window.VisibleRows.Select(r => r.Track).OrderBy(t => !File.Exists(t.FilePath)).ToList();
        Bind(window, HotkeyAction.PlaySelectedNext, "N");
        Bind(window, HotkeyAction.QueueSelected, "Q");
        window.Player!.PlayList(tracks.Take(2).ToList(), 0);
        var grid = window.FindControl<DataGrid>("TrackGrid")!;
        grid.SelectedItem = window.VisibleRows.First(r => r.Track.Id == tracks[2].Id);
        grid.Focus();
        Press(window, PhysicalKey.N, times: 5); // держали — трек один
        Assert.Equal([tracks[0].Id, tracks[2].Id, tracks[1].Id], window.Player.QueueTracks.Select(t => t.Id));
        grid.SelectedItem = window.VisibleRows.First(r => r.Track.Id == tracks[3].Id);
        Press(window, PhysicalKey.Q);
        Press(window, PhysicalKey.Q); // нажали дважды — дважды
        Assert.Equal([tracks[3].Id, tracks[3].Id], window.Player.QueueTracks.Select(t => t.Id).Skip(3));

        // В поиске буква — это буква.
        window.FindControl<TextBox>("SearchBox")!.Focus();
        Press(window, PhysicalKey.Q);
        Assert.Equal(5, window.Player.QueueTracks.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SingleKeyWorksInMediumPlayer()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var playlist = await OpenPlaylistAsync(window, ids);
        Bind(window, HotkeyAction.QueueSelected, "Q");
        window.Player!.PlayList(window.VisibleRows.Select(r => r.Track).Take(1).ToList(), 0);
        window.ShowCompact(CompactMode.Medium);
        var panel = window.CompactWindow!.Panel!;
        panel.Select(panel.Options.First(o => o.PlaylistId == playlist));
        await Until(() => !panel.IsLoading && panel.VisibleRows.Count == 5, "строки");
        Render();
        panel.List.SelectedIndex = 2;
        panel.List.Focus();
        Press(window.CompactWindow, PhysicalKey.Q);
        Assert.Equal([ids[0], ids[2]], window.Player.QueueTracks.Select(t => t.Id));
        window.Close();
    }

    // ── Колонки и имена ───────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task KeyColumnCanBeNarrowedByHandAndStaysNarrow()
    {
        var window = await OpenAsync();
        window.Width = 1600;
        Render();
        var grid = window.FindControl<DataGrid>("TrackGrid")!;
        var column = grid.Columns.First(c => Equals(c.Tag, "key"));
        var floor = column.MinWidth;
        var header = window.GetVisualDescendants().OfType<Avalonia.Controls.DataGridColumnHeader>().First(h => Equals(h.Content, column.Header));
        var edge = header.TranslatePoint(new Point(header.Bounds.Width - 2, header.Bounds.Height / 2), window)!.Value;
        window.MouseMove(edge);
        window.MouseDown(edge, MouseButton.Left);
        window.MouseMove(edge - new Point(30, 0), RawInputModifiers.LeftMouseButton);
        window.MouseMove(edge - new Point(300, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(edge - new Point(300, 0), MouseButton.Left);
        Render();
        Assert.True(column.ActualWidth < floor, $"ширина {column.ActualWidth}, заголовку нужно {floor}");
        Assert.InRange(column.ActualWidth, 44, 60);

        // Просто нажали на границу другой колонки — её наименьшая ширина прежняя.
        var format = grid.Columns.First(c => Equals(c.Tag, "format"));
        var before = format.MinWidth;
        header = window.GetVisualDescendants().OfType<Avalonia.Controls.DataGridColumnHeader>().First(h => Equals(h.Content, format.Header));
        edge = header.TranslatePoint(new Point(header.Bounds.Width - 2, header.Bounds.Height / 2), window)!.Value;
        window.MouseDown(edge, MouseButton.Left);
        window.MouseUp(edge, MouseButton.Left);
        Assert.Equal(before, format.MinWidth);

        window.ApplySavedColumns("key:1:50:1");
        Assert.Equal(50, column.MinWidth);
        window.Close();
        window = await OpenAsync();
        column = window.FindControl<DataGrid>("TrackGrid")!.Columns.First(c => Equals(c.Tag, "key"));
        window.ApplySavedColumns("key:1:50"); // ширина из старой версии — не уже заголовка
        Assert.Equal(floor, column.MinWidth);
        window.Close();
    }

    // ── Загрузки ──────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task DownloadsShowFreshFilesAndImportOnlyWhatIsUsed()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "Downloads")).FullName;
        foreach (var name in new[] { "первый.wav", "второй.wav", "третий.wav" }) TesterFeedback0191Tests.WriteTone(Path.Combine(folder, name), 300, 5);
        FreshDownloads.FolderForTest = folder;
        try
        {
            var window = await OpenAsync();
            var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
            var playlist = await OpenPlaylistAsync(window, ids);
            var node = ((IEnumerable<SidebarNode>)window.FindControl<ListBox>("AllFoldersList")!.ItemsSource!).Single(n => n.Source is TrackSource.Downloads);
            window.FindControl<ListBox>("AllFoldersList")!.SelectedItem = node;
            await Until(() => window.Downloads?.Files.Count == 3, "три файла");
            Assert.Equal(5, window.AllTracksForPanel.Count); // посмотрели — в медиатеке ничего нового

            var page = window.Downloads!;
            page.List.SelectedItem = page.Files.First(f => f.Name == "второй.wav");
            var menu = new ContextMenu();
            page.BuildMenu(menu);
            Assert.True(menu.Items.Count >= 5);
            await window.DownloadedToPlaylistAsync(page.Selected(), playlist);
            Assert.Equal(6, window.AllTracksForPanel.Count);
            var own = await Own(window, playlist);
            Assert.Equal("второй.wav", window.AllTracksForPanel.First(t => t.Id == own[^1]).FileName);
            Assert.IsType<TrackSource.Downloads>(node.Source);

            // Назначенная клавиша работает и здесь.
            Bind(window, HotkeyAction.QueueSelected, "Q");
            page = window.Downloads!;
            page.List.SelectedItem = page.Files.First(f => f.Name == "третий.wav");
            page.List.Focus();
            Press(window, PhysicalKey.Q);
            await Until(() => window.Player!.QueueTracks.Any(t => t.FileName == "третий.wav"), "в очереди");
            Assert.Equal(7, window.AllTracksForPanel.Count);
            Assert.DoesNotContain(window.AllTracksForPanel, t => t.FileName == "первый.wav");
            window.Close();
        }
        finally { FreshDownloads.FolderForTest = null; }
    }

    // ── Подпапки в плейлисте ──────────────────────────────────────────────────

    private static List<DataGridRowGroupHeader> Headers(MainWindow window) =>
        window.GetVisualDescendants().OfType<DataGridRowGroupHeader>().Where(h => h.IsVisible && h.Bounds.Height > 0)
            .OrderBy(h => h.TranslatePoint(default, window)!.Value.Y).ToList();

    private static string TitleOf(DataGridRowGroupHeader h) => ((Avalonia.Collections.DataGridCollectionViewGroup)h.DataContext!).Key!.ToString()!;

    private static void DropRow(MainWindow window, Point at, TrackRow row, long playlist)
    {
        var item = new DataTransferItem();
        item.Set(MainWindow.TracksFormat, new MainWindow.TrackDrag([row.Track.Id], playlist, [row.EntryId!.Value], [], new TrackSource.Playlist(playlist)));
        var data = new DataTransfer();
        data.Add(item);
        foreach (var type in new[] { RawDragEventType.DragEnter, RawDragEventType.DragOver, RawDragEventType.Drop })
            window.DragDrop(at, type, data, DragDropEffects.Move);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task SubfoldersAreSectionsOfThePlaylist()
    {
        var window = await OpenAsync(6);
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var playlist = await OpenPlaylistAsync(window, ids);
        Assert.Empty(Headers(window)); // подпапок нет — список обычный

        // Два трека — в новую подпапку.
        var moved = window.VisibleRows.Skip(1).Take(2).Select(r => r.EntryId!.Value).ToList();
        await window.MoveToNewSubfolderAsync(playlist, moved, "Медленные");
        Render();
        Assert.Equal([ids[0], ids[3], ids[4], ids[5], ids[1], ids[2]], window.VisibleRows.Select(r => r.Track.Id));
        Assert.Equal(ids.Where(i => i != ids[1] && i != ids[2]), await Own(window, playlist));
        var headers = Headers(window);
        Assert.Equal(2, headers.Count);
        Assert.StartsWith("Без подпапки", TitleOf(headers[0]));
        Assert.StartsWith("Медленные", TitleOf(headers[1]));
        var folder = window.PlaylistsForPanel.Single(p => p.Name == "Медленные");
        Assert.Equal(playlist, folder.ParentId);

        // Строку — на заголовок подпапки: в её конец; обратно — перед строкой самого плейлиста.
        DropRow(window, headers[1].TranslatePoint(new Point(80, headers[1].Bounds.Height / 2), window)!.Value, window.VisibleRows[0], playlist);
        await Until(() => window.VisibleRows[^1].Track.Id == ids[0], "перенесён в подпапку");
        Render();
        Assert.Equal([ids[1], ids[2], ids[0]], await Own(window, folder.Id));
        DropRow(window, InRow(window, 1, 0.5), window.VisibleRows[^1], playlist);
        await Until(() => window.VisibleRows[1].Track.Id == ids[0], "вернулся в плейлист");
        Render();
        Assert.Equal([ids[3], ids[0], ids[4], ids[5]], await Own(window, playlist));

        // Файл — между строками подпапки.
        Drag(window, InRow(window, 5, 0.2), MakeFile("новый.wav"));
        await Until(() => window.VisibleRows.Count == 7, "файл в подпапке");
        Render();
        Assert.Equal(3, (await Own(window, folder.Id)).Count);
        Assert.Equal(ids[2], (await Own(window, folder.Id))[2]);
        window.Close();
    }

    [AvaloniaFact]
    public async Task CollapsedSectionStaysCollapsedAndStillPlays()
    {
        var window = await OpenAsync(6);
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var playlist = await OpenPlaylistAsync(window, ids);
        await window.MoveToNewSubfolderAsync(playlist, window.VisibleRows.Take(2).Select(r => r.EntryId!.Value).ToList(), "Начало");
        Render();
        int ShownRows() => window.GetVisualDescendants().OfType<DataGridRow>().Count(r => r.IsVisible && r.DataContext is TrackRow);
        Assert.Equal(6, ShownRows());
        var arrow = Headers(window)[1].GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First();
        var at = arrow.TranslatePoint(new Point(arrow.Bounds.Width / 2, arrow.Bounds.Height / 2), window)!.Value;
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Render();
        Assert.Equal(4, ShownRows());
        await window.ReloadAsync(); // так перечитывает анализ и импорт
        Render();
        Assert.Equal(4, ShownRows());
        Assert.Equal(6, window.DisplayedRows().Count); // очередь — весь плейлист, со свёрнутым

        // Разделы выключили — обычный список.
        window.SetGrouping(MainWindow.PlaylistGrouping.None);
        Render();
        Assert.Empty(Headers(window));
        Assert.Equal(6, ShownRows());
        window.Close();
    }

    [AvaloniaFact]
    public async Task DiskFoldersGroupTheListAndBlockReordering()
    {
        var window = await OpenAsync(1);
        var files = new List<string>();
        foreach (var (folder, name) in new[] { ("Диск А", "1"), ("Диск Б", "2"), ("Диск А", "3") })
        {
            Directory.CreateDirectory(Path.Combine(_dir, folder));
            files.Add(MakeFile(Path.Combine(folder, name + ".wav")));
        }
        var ids = await window.Library!.Run(r => new LibraryImporter(r.Database).ImportFiles(files));
        await window.ReloadAsync();
        await OpenPlaylistAsync(window, ids);
        window.SetGrouping(MainWindow.PlaylistGrouping.DiskFolders);
        Render();
        Assert.Equal(["Диск А", "Диск Б"], Headers(window).Select(h => TitleOf(h).Split("  ·")[0]));
        Assert.Equal([ids[0], ids[2], ids[1]], window.DisplayedRows().Select(r => r.Track.Id));
        Assert.Equal(window.VisibleRows, window.DisplayedRows());
        Assert.False(window.ShowsOwnOrder);
        window.ShowOwnOrder(); // «Показать в порядке плейлиста»
        Render();
        Assert.True(window.ShowsOwnOrder);
        Assert.Equal(ids, window.DisplayedRows().Select(r => r.Track.Id));
        window.Close();
    }

    [AvaloniaFact]
    public async Task RowsOfSubfolderMoveInsideIt()
    {
        var window = await OpenAsync(6);
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var playlist = await OpenPlaylistAsync(window, ids);
        await window.MoveToNewSubfolderAsync(playlist, window.VisibleRows.Skip(3).Select(r => r.EntryId!.Value).ToList(), "Танцы");
        var folder = window.PlaylistsForPanel.Single(p => p.Name == "Танцы").Id;
        await window.MoveEntryAsync(window.VisibleRows[4], -1);
        Assert.Equal([ids[4], ids[3], ids[5]], await Own(window, folder));
        await window.MoveEntryAsync(window.VisibleRows[3], -1); // выше некуда: раздел кончился
        Assert.Equal([ids[4], ids[3], ids[5]], await Own(window, folder));
        await window.MoveEntryAsync(window.VisibleRows[4], 1);
        Assert.Equal([ids[4], ids[5], ids[3]], await Own(window, folder));
        Assert.Equal(ids.Take(3), await Own(window, playlist));
        window.Close();
    }

    [AvaloniaFact]
    public async Task CompactPanelMovesRowsBetweenSubfolders()
    {
        var window = await OpenAsync(5);
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var playlist = await OpenPlaylistAsync(window, ids);
        await window.MoveToNewSubfolderAsync(playlist, window.VisibleRows.Skip(3).Select(r => r.EntryId!.Value).ToList(), "Танцы");
        var folder = window.PlaylistsForPanel.Single(p => p.Name == "Танцы").Id;
        window.ShowCompact(CompactMode.Medium);
        Render();
        var panel = window.CompactWindow!.Panel!;
        panel.Select(panel.Options.First(o => o.PlaylistId == playlist));
        await Until(() => panel.VisibleRows.Count == 5, "список среднего плеера");
        MainWindow.TrackDrag Drag(int i) => new([panel.VisibleRows[i].Track.Id], playlist, [panel.VisibleRows[i].EntryId!.Value], [], panel.Current.Source!);
        await panel.MoveRowsAsync(Drag(0), 4); // между строками подпапки
        Assert.Equal([ids[3], ids[0], ids[4]], await Own(window, folder));
        await Until(() => panel.VisibleRows.Count == 5 && panel.VisibleRows[0].Track.Id == ids[1], "перечитан");
        await panel.MoveRowsAsync(Drag(4), 0); // из подпапки — в начало плейлиста
        Assert.Equal([ids[4], ids[1], ids[2]], await Own(window, playlist));
        window.Close();
    }
}

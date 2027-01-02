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
using Donskikh.Core.Player;

namespace Donskikh.App.Tests;

/// <summary>0.19.13: «Поставить после играющего», пометка играющего плейлиста, сортировка очереди, цвета строк (чат 27.12).</summary>
public sealed class TesterFeedback01913Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-01913-").FullName;

    public TesterFeedback01913Tests()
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


    private static long[] Queue(MainWindow w) => w.Player!.QueueTracks.Select(t => t.Id).ToArray();
    private static long[] Shown(MainWindow w) => w.VisibleRows.Select(r => r.Track.Id).ToArray();

    /// <summary>Плейлист из настоящих файлов (демо-треки не звучат) и ещё два трека вне его; играет строка <paramref name="at"/>.</summary>
    private async Task<(MainWindow Window, long Playlist, List<long> Ids)> PlayingAsync(int at = 1)
    {
        var window = await OpenAsync();
        var ids = new List<long>();
        foreach (var i in Enumerable.Range(1, 7))
        {
            var path = Path.Combine(_dir, $"{i}.wav");
            WriteWav(path, 30);
            ids.AddRange(await window.ImportDroppedAsync([path]));
        }
        var pid = await OpenPlaylistAsync(window, ids.Take(5).ToList());
        window.PlayFromList(window.VisibleRows[at]);
        await Until(() => window.CurrentTrack?.Id == ids[at], "играет");
        Assert.NotNull(window.FollowLink);
        return (window, pid, ids);
    }

    private static void WriteWav(string path, int seconds)
    {
        const int rate = 8000;
        using var w = new BinaryWriter(File.Create(path));
        var bytes = rate * seconds * 2;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
        for (var i = 0; i < rate * seconds; i++) w.Write((short)(Math.Sin(i * 0.1) * 3000));
    }

    private static void OpenAll(MainWindow w) =>
        w.LibraryList.SelectedItem = ((IEnumerable<SidebarNode>)w.LibraryList.ItemsSource!).First(n => n.Key == "all");

    private static Task<List<long>> Entries(MainWindow w, long pid) => w.Library!.Run(r => r.PlaylistOwnTrackIds(pid).ToList());

    private static async Task<CompactPlaylistPanel> MediumAsync(MainWindow window)
    {
        window.ShowCompact(CompactMode.Medium);
        Dispatcher.UIThread.RunJobs();
        var panel = window.CompactWindow!.Panel!;
        await Until(() => !panel.IsLoading, "панель");
        return panel;
    }

    private static MenuItem Item(ItemsControl menu, string start) =>
        menu.Items.OfType<MenuItem>().Single(i => (i.Header as string)?.StartsWith(start, StringComparison.Ordinal) == true);

    private static void Click(MenuItem item) => item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));

    /// <summary>Из любого раздела: трек встал в плейлист под играющий, звучит следующим, и очередь дальше идёт за плейлистом.</summary>
    [AvaloniaFact]
    public async Task PlacedTrackGoesToThePlaylistAndKeepsTheLink()
    {
        var (window, pid, ids) = await PlayingAsync();
        OpenAll(window);
        await Until(() => window.VisibleRows.Count > 5, "все треки");
        window.TrackGrid.SelectedItem = window.VisibleRows.First(r => r.Track.Id == ids[5]);
        var menu = new ContextMenu();
        window.BuildTrackMenu(menu);
        var item = Item(menu, "Поставить после играющего");
        Assert.True(item.IsEnabled);
        Assert.Contains("Свадьба", (string)item.Header!);
        Click(item);
        await Until(() => Queue(window).Length == 6, "очередь");
        Assert.Equal([ids[0], ids[1], ids[5], ids[2], ids[3], ids[4]], await Entries(window, pid));
        Assert.Equal(await Entries(window, pid), Queue(window));
        Assert.Equal(ids[1], window.CurrentTrack!.Id);
        Assert.NotNull(window.FollowLink);
        await window.AddToPlaylistAsync(pid, [ids[6]]); // правка после этого тоже попадает в очередь
        await Until(() => Queue(window).Length == 7, "очередь идёт дальше");
        window.Close();
    }

    /// <summary>Трек уже в плейлисте — переезжает, а не двоится; порядок нескольких — как выбрали; играющий пропускается.</summary>
    [AvaloniaFact]
    public async Task PlacedTracksMoveInsteadOfDoubling()
    {
        var (window, pid, ids) = await PlayingAsync();
        await window.PlaceAfterPlayingAsync([ids[4], ids[1], ids[6], ids[0]]);
        long[] expected = [ids[1], ids[4], ids[6], ids[0], ids[2], ids[3]];
        Assert.Equal(expected, await Entries(window, pid));
        Assert.Equal(expected, Queue(window));
        Assert.Equal(ids[4], window.Player!.UpNext(1).Single().Id);
        Assert.Equal("Этот трек уже играет.", await window.PlaceAfterPlayingAsync([ids[1]]));
        Assert.Equal(expected, await Entries(window, pid));
        window.Close();
    }

    /// <summary>Последний трек плейлиста: место — в самом конце.</summary>
    [AvaloniaFact]
    public async Task PlacedAfterTheLastTrack()
    {
        var (window, pid, ids) = await PlayingAsync(at: 4);
        await window.PlaceAfterPlayingAsync([ids[5]]);
        Assert.Equal(ids.Take(6), await Entries(window, pid));
        Assert.Equal(ids[5], window.Player!.UpNext(1).Single().Id);
        window.Close();
    }

    /// <summary>Очередь уже расходилась с плейлистом («Играть следующим») и играет трек не из него: место — после сыгранного соседа.</summary>
    [AvaloniaFact]
    public async Task PlacedWhenAForeignTrackPlays()
    {
        var (window, pid, ids) = await PlayingAsync();
        window.Player!.PlayNext([window.Player.QueueTracks[0] with { }]);
        window.Player.PlayNext((await window.Library!.Run(r => r.AllTracks())).Where(t => t.Id == ids[5]).ToList());
        window.Player.PlayQueueIndex(2);
        await Until(() => window.CurrentTrack?.Id == ids[5], "чужой играет");
        await window.PlaceAfterPlayingAsync([ids[6]]);
        Assert.Equal([ids[0], ids[1], ids[6], ids[2], ids[3], ids[4]], await Entries(window, pid));
        Assert.Equal(ids[6], window.Player.UpNext(1).Single().Id);
        window.Close();
    }

    /// <summary>Перемешивание: поставленный трек всё равно следующий, круг не начинается заново.</summary>
    [AvaloniaFact]
    public async Task PlacedTrackIsNextWithShuffle()
    {
        var (window, _, ids) = await PlayingAsync();
        window.Player!.Shuffle = true;
        await window.PlaceAfterPlayingAsync([ids[5]]);
        Assert.Equal(ids[5], window.Player.UpNext(1).Single().Id);
        Assert.Equal(6, Queue(window).Length);
        window.Close();
    }

    /// <summary>Играет не плейлист — пункт серый.</summary>
    [AvaloniaFact]
    public async Task ItemIsGreyWithoutAPlayingPlaylist()
    {
        var (window, _, ids) = await PlayingAsync();
        OpenAll(window);
        await Until(() => window.VisibleRows.Count > 5, "все треки");
        window.PlayFromList(window.VisibleRows.First(r => r.Track.Id == ids[0]));
        await Until(() => window.CurrentTrack?.Id == ids[0], "играет");
        window.TrackGrid.SelectedItem = window.VisibleRows.First(r => r.Track.Id == ids[5]);
        var menu = new ContextMenu();
        window.BuildTrackMenu(menu);
        Assert.False(Item(menu, "Поставить после играющего").IsEnabled);
        window.Close();
    }

    /// <summary>«Воспроизвести» в боковой панели: очередь связана с плейлистом, хотя прежняя связь осталась от другой очереди.</summary>
    [AvaloniaFact]
    public async Task PlaylistStartedFromTheSidebarLeadsTheQueue()
    {
        var (window, pid, ids) = await PlayingAsync();
        var menu = new ContextMenu();
        window.PlaylistTree.SelectedItem = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == pid);
        typeof(MainWindow).GetMethod("BuildPlaylistMenu", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, [typeof(ContextMenu)])!.Invoke(window, [menu]);
        Click(Item(menu, "Воспроизвести"));
        await Until(() => window.CurrentTrack?.Id == ids[0], "играет первый");
        Assert.Equal(pid, window.Player!.QueuePlaylistId);
        await window.AddToPlaylistAsync(pid, [ids[5]]);
        await Until(() => Queue(window).Length == 6, "очередь");
        window.Close();
    }

    /// <summary>Динамик — у играющего плейлиста на кнопке и в выборе списка; другая очередь снимает его.</summary>
    [AvaloniaFact]
    public async Task PlayingPlaylistIsMarkedInTheMediumPlayer()
    {
        var (window, pid, ids) = await PlayingAsync();
        long other = 0;
        await window.ChangeAsync(r => { other = r.CreatePlaylist("Другой"); r.AppendToPlaylist(other, [ids[6]]); });
        var panel = await MediumAsync(window);
        Render();
        Assert.Equal(pid, panel.MarkedPlaylist);
        long[] Marked() => panel.QuickButtons.Where(b => b.Content is DockPanel { Children: [PathIcon { IsVisible: true }, ..] }).Select(b => (long)b.Tag!).ToArray();
        Assert.Equal([pid], Marked());
        Assert.Single(panel.Picker.Items.OfType<ComboBoxItem>(), i => i.Content is CompactPlaylistPanel.PickerFace { Plays: true });
        panel.Select(panel.Options.First(o => o.PlaylistId == other));
        await Until(() => !panel.IsLoading && panel.VisibleRows.Count == 1, "другой открыт");
        Assert.Equal([pid], Marked()); // открыт другой, а играет прежний
        panel.Play(panel.VisibleRows[0]);
        await Until(() => window.CurrentTrack?.Id == ids[6], "играет другой");
        await Until(() => panel.MarkedPlaylist == other, "пометка перешла");
        Assert.Equal([other], Marked());
        // Закрытое поле выбора, список ни разу не раскрывали: показано то же, что в самом списке.
        Assert.Equal(new CompactPlaylistPanel.PickerFace("Другой", true), panel.Picker.SelectionBoxItem);
        panel.Select(panel.Options.First(o => o.PlaylistId == pid));
        await Until(() => !panel.IsLoading && panel.VisibleRows.Count == 5, "прежний открыт");
        Assert.Equal(new CompactPlaylistPanel.PickerFace("Свадьба", false), panel.Picker.SelectionBoxItem);
        window.PlayFromList(window.VisibleRows[0]);
        await Until(() => panel.MarkedPlaylist == pid, "пометка вернулась");
        Assert.Equal(new CompactPlaylistPanel.PickerFace("Свадьба", true), panel.Picker.SelectionBoxItem);
        window.Close();
    }

    /// <summary>Добавили трек в играющий плейлист — «Сейчас играет» у него остаётся.</summary>
    [AvaloniaFact]
    public async Task PanelStillSaysPlayingAfterAnEdit()
    {
        var (window, pid, ids) = await PlayingAsync();
        var panel = await MediumAsync(window);
        panel.Select(panel.Options.First(o => o.PlaylistId == pid));
        await Until(() => !panel.IsLoading && panel.VisibleRows.Count == 5, "открыт");
        await window.PlaceAfterPlayingAsync([ids[5]]);
        await Until(() => !panel.IsLoading && panel.VisibleRows.Count == 6, "добавлен");
        Assert.Equal("Сейчас играет", panel.NowPlayingText);
        window.Close();
    }

    /// <summary>Меню очереди в среднем плеере: сортировка следующих, играющий на месте; при перемешивании — серая.</summary>
    [AvaloniaFact]
    public async Task QueueIsSortedFromTheMediumPlayer()
    {
        var (window, _, ids) = await PlayingAsync();
        var panel = await MediumAsync(window);
        Assert.True(panel.Current.IsQueue);
        panel.List.SelectAll();
        var menu = panel.List.ContextMenu!;
        panel.BuildRowMenu(menu);
        var sort = Item(menu, "Сортировка");
        Assert.True(sort.IsEnabled);
        window.Player!.MoveInQueue([4], 2); // 1 2 5 3 4
        await Until(() => Queue(window)[2] == ids[4], "переставлено");
        Click(Item(sort, "По названию"));
        await Until(() => Queue(window)[2] == ids[2], "отсортировано");
        Assert.Equal(ids.Take(5), Queue(window));
        Assert.Equal(ids[1], window.CurrentTrack!.Id);
        window.Player.Shuffle = true;
        panel.BuildRowMenu(menu);
        Assert.False(Item(menu, "Сортировка").IsEnabled);
        window.Close();
    }

    /// <summary>Выделенная строка не залита цветом схемы: играющая отличается от неё в любом оформлении.</summary>
    [AvaloniaFact]
    public async Task SelectedRowIsNeutral()
    {
        var (window, _, _) = await PlayingAsync();
        var panel = await MediumAsync(window);
        panel.List.SelectedIndex = 2;
        Render();
        var presenter = panel.List.ContainerFromIndex(2)!.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
        Assert.Equal(CompactPlaylistPanel.SelectedBackground, presenter.Background);
        window.Close();
    }

    /// <summary>Поставили посреди сведения: место — после вступающего трека, иначе поставленный остался бы позади и не прозвучал.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlacedDuringATransitionIsStillHeard(bool queueOnly)
    {
        var (window, pid, ids) = await PlayingAsync();
        var player = window.Player!;
        player.Volume = 0;
        MainWindowTests.SkipWithoutSound(window, player);
        player.Automix = player.Automix with { IsEnabled = true, Mode = Donskikh.Core.Mixing.AutomixMode.Crossfade, CrossfadeSeconds = 6 };
        player.Seek(0.7);
        await Until(() => player.TransitionProgress is > 0.05, "переход идёт: " + player.SoundState);
        if (queueOnly) player.PlayNext((await window.Library!.Run(r => r.AllTracks())).Where(t => t.Id == ids[5]).ToList());
        else await window.PlaceAfterPlayingAsync([ids[5]]);
        Assert.NotNull(player.TransitionProgress);
        Assert.Equal([ids[0], ids[1], ids[2], ids[5], ids[3], ids[4]], Queue(window));
        if (!queueOnly) Assert.Equal(Queue(window), await Entries(window, pid));
        await Until(() => window.CurrentTrack?.Id == ids[2] && !player.HasPreparedMix, "сведение доиграло");
        Assert.Equal(ids[5], player.UpNext(1).Single().Id);
        Assert.Equal(queueOnly, window.FollowLink == null || player.QueueIsEditedByHand);
        window.Close();
    }

    /// <summary>Перезапуск посреди сета, в плейлисте есть повтор: очередь по-прежнему его, и не идёт за точной копией.</summary>
    [AvaloniaFact]
    public async Task RestartKeepsThePlaylistOfTheQueue()
    {
        var (window, pid, ids) = await PlayingAsync();
        long copy = 0;
        await window.ChangeAsync(r => r.AppendToPlaylist(pid, [ids[0]])); // повтор в конце
        window.PlayFromList(window.VisibleRows[1]);
        await Until(() => window.CurrentTrack?.Id == ids[1] && window.FollowLink != null, "играет с повтором");
        var queue = Queue(window);
        await window.ChangeAsync(r => { copy = r.CreatePlaylist("Копия"); r.AppendToPlaylist(copy, queue.ToList()); });
        window.Close();
        Dispatcher.UIThread.RunJobs();

        window = new MainWindow(new StartupOptions(null, false, null, null));
        window.Show();
        await Until(() => window.CurrentTrack?.Id == ids[1] && window.VisibleRows.Count > 5, "восстановлено");
        Assert.Equal(pid, window.Player!.QueuePlaylistId);
        window.PlaylistTree.SelectedItem = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == copy);
        await Until(() => window.VisibleRows.Count == queue.Length, "копия открыта");
        Assert.NotEqual(new TrackSource.Playlist(copy), window.FollowLink?.Source);
        await window.PlaceAfterPlayingAsync([ids[5]]);
        Assert.Equal(new TrackSource.Playlist(pid), window.FollowLink?.Source);
        Assert.Equal(ids[5], window.Player.UpNext(1).Single().Id);
        Assert.Contains(ids[5], await Entries(window, pid));
        Assert.DoesNotContain(ids[5], await Entries(window, copy));
        await window.AddToPlaylistAsync(pid, [ids[6]]);
        await Until(() => Queue(window).Contains(ids[6]), "очередь идёт за своим плейлистом");
        window.Close();
    }

    /// <summary>В меню был один плейлист, а пока файлы добавлялись, включили другой: никуда не пишется, и об этом сказано.</summary>
    [AvaloniaFact]
    public async Task AnotherPlaylistStartedMeanwhile()
    {
        var (window, pid, ids) = await PlayingAsync();
        var before = Queue(window);
        Assert.Equal("Включили другой список — треки не поставлены.", await window.PlaceAfterPlayingAsync([ids[5]], pid + 1000));
        Assert.Equal(before, Queue(window));
        Assert.Equal(ids.Take(5), await Entries(window, pid));
        window.Close();
    }

    /// <summary>Чат 27.12: Ctrl+→ в среднем плеере; в поиске это сочетание двигает курсор, и трек не трогает.</summary>
    [AvaloniaFact]
    public async Task ControlArrowsChangeTheTrackInTheMediumPlayer()
    {
        var (window, _, ids) = await PlayingAsync();
        var panel = await MediumAsync(window);
        var compact = window.CompactWindow!;
        panel.List.SelectedIndex = 0;
        panel.List.ContainerFromIndex(0)?.Focus();
        compact.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Control);
        await Until(() => window.CurrentTrack?.Id == ids[2], "следующий");
        compact.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Control);
        await Until(() => window.CurrentTrack?.Id == ids[1], "предыдущий");
        panel.FocusSearch();
        Render();
        compact.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ids[1], window.CurrentTrack!.Id);
        window.Close();
    }
}

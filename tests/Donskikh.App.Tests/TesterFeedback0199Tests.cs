using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Donskikh.App.Tests;

/// <summary>Отчёты по 0.19.8: 6fa090 («Отбор», средний плеер), dd38bc (дубли в списке).</summary>
public sealed class TesterFeedback0199Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-0199-").FullName;

    public TesterFeedback0199Tests()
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
        Dispatcher.UIThread.RunJobs();
        return window.CompactWindow!;
    }

    private static MenuItem Item(ItemsControl menu, string header) => menu.Items.OfType<MenuItem>().Single(i => (string?)i.Header == header);

    [AvaloniaFact]
    public async Task MediumPlayerComesBackWhereItWasLeft()
    {
        var window = await OpenAsync();
        var compact = OpenMedium(window);
        compact.Width = 450;
        compact.Height = 700;
        compact.Position = new PixelPoint(37, 21);
        Dispatcher.UIThread.RunJobs();
        compact.Close(); // место ещё не записано по таймеру — закрытие его не теряет
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([37, 21, 450, 700], window.CompactPrefs.MediumPlace!);
        var again = OpenMedium(window);
        Assert.Equal((new PixelPoint(37, 21), 450.0, 700.0), (again.Position, again.Width, again.Height));
        // И после перезапуска: настройка читается обратно.
        Assert.Equal(window.CompactPrefs.MediumPlace, CompactPrefs.Parse(window.CompactPrefs.ToJson()).MediumPlace);
        window.Close();
    }

    [Fact]
    public void PlaceOnMissingScreenIsNotUsed()
    {
        (PixelRect, double)[] one = [(new PixelRect(0, 0, 1920, 1040), 1)];
        Assert.Equal(new PixelPoint(100, 50), CompactPlayerWindow.UsablePlace([100, 50, 380, 800], 380, one)!.Value.At);
        Assert.Null(CompactPlayerWindow.UsablePlace([2500, 50, 380, 800], 380, one)); // второй монитор отключён
        Assert.NotNull(CompactPlayerWindow.UsablePlace([2500, 50, 380, 800], 380, [.. one, (new PixelRect(1920, 0, 1920, 1040), 1)]));
        Assert.Null(CompactPlayerWindow.UsablePlace([100, -300, 380, 800], 380, one));
        Assert.Null(CompactPlayerWindow.UsablePlace([double.NaN, 0], 380, one));
        Assert.Null(CompactPlayerWindow.UsablePlace([1], 380, one));
        Assert.Null(CompactPlayerWindow.UsablePlace(null, 380, one));
    }

    [AvaloniaFact]
    public async Task SelectionRowsHaveVisibleListenButton()
    {
        var window = await OpenAsync();
        window.SetSelectionView(true);
        await Until(() => window.SelectionList!.GetVisualDescendants().OfType<Button>().Any(b => b.Classes.Contains("rowListen")), "кнопка в «Отборе»");
        var button = window.SelectionList!.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("rowListen"));
        Assert.Equal(1, button.Opacity);
        Assert.False(window.HandlePreviewEscape(button)); // прослушки нет — Esc свободен
        window.Close();
    }

    [AvaloniaFact]
    public async Task ArtistInCompactListCanBeHidden()
    {
        var window = await OpenAsync();
        var compact = OpenMedium(window);
        var panel = compact.Panel!;
        panel.Select(panel.Options.First(o => !o.IsQueue));
        await Until(() => panel.VisibleRows.Count == 5 && Artists().Count > 0, "строки панели");
        Assert.All(Artists(), a => Assert.True(a.IsVisible));
        panel.ShowArtist(false);
        Dispatcher.UIThread.RunJobs();
        Assert.All(Artists(), a => Assert.False(a.IsVisible));
        panel.ShowArtist(true);
        Dispatcher.UIThread.RunJobs();
        Assert.All(Artists(), a => Assert.True(a.IsVisible));
        window.Close();

        List<TextBlock> Artists() => panel.List.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("rowArtist")).ToList();
    }

    [AvaloniaFact]
    public async Task PlaylistButtonHasItsOwnMenuAndCanBeMoved()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        long first = 0, second = 0;
        await window.ChangeAsync(r =>
        {
            first = r.CreatePlaylist("Первый");
            second = r.CreatePlaylist("Второй");
            r.AppendToPlaylist(first, [ids[0], ids[1], ids[0], ids[2]]);
        });
        var panel = OpenMedium(window).Panel!;
        await Until(() => panel.QuickButtons.Count == 2, "кнопки плейлистов");
        var button = panel.QuickButtons.First(b => (long?)b.Tag == first);
        Assert.NotNull(button.ContextMenu); // иначе открывается меню окна
        var menu = new ContextMenu();
        panel.BuildPlaylistItems(menu, first);
        Assert.False(Item(menu, "Переместить выше").IsEnabled);
        Assert.Contains(menu.Items.OfType<MenuItem>(), i => (string?)i.Header == "Очистить плейлист…");
        await window.MovePlaylistFromPanelAsync(first, second);
        await Until(() => panel.QuickButtons.Select(b => (long)b.Tag!).SequenceEqual([second, first]), "новый порядок кнопок");

        // Трек стоит дважды: второй играет со своего места, дальше — то, что под ним.
        panel.Select(panel.Options.First(o => o.PlaylistId == first));
        await Until(() => panel.VisibleRows.Count == 4, "строки плейлиста");
        panel.Play(panel.VisibleRows[2]);
        Assert.Equal([ids[1], ids[0], ids[2]], window.Player!.QueueTracks.Select(t => t.Id));
        window.Close();
    }

    /// <summary>Плейлист A B A C, запуск с B: очередь B A C — и она по-прежнему идёт за перестановками в плейлисте.</summary>
    [AvaloniaFact]
    public async Task QueueFollowsPlaylistWithRepeats()
    {
        var window = await OpenAsync();
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        long id = 0;
        await window.ChangeAsync(r => { id = r.CreatePlaylist("Повторы"); r.AppendToPlaylist(id, [ids[0], ids[1], ids[0], ids[2]]); });
        window.PlaylistTree.SelectedItem = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == id);
        await Until(() => window.VisibleRows.Count == 4, "плейлист открыт");
        window.PlayFromList(window.VisibleRows[1]);
        Assert.Equal([ids[1], ids[0], ids[2]], window.Player!.QueueTracks.Select(t => t.Id));
        Assert.NotNull(window.FollowLink);
        window.Close();
    }

    [AvaloniaFact]
    public async Task PanelListsNestedPlaylistsUnderTheirParent()
    {
        var window = await OpenAsync();
        await window.ChangeAsync(r =>
        {
            var a = r.CreatePlaylist("А");
            var b = r.CreatePlaylist("Б");
            var a1 = r.CreatePlaylist("А1", a);
            var a2 = r.CreatePlaylist("А2", a);
            r.ReorderPlaylists([b, a]);
            r.ReorderPlaylists([a2, a1]);
        });
        Assert.Equal(["Б", "А", "А2", "А1"], window.PlaylistsForPanel.Select(p => p.Name));
        window.Close();
    }
}

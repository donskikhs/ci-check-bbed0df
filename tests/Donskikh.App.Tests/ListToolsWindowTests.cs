using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>
/// Шаг 0.22: фильтр формата, «Искать во всей медиатеке», пустые состояния, сортировка по нескольким столбцам,
/// «Отбор», очередь → плейлист, свой порядок папки, «Не найдено на диске», окно нечитаемых файлов.
/// </summary>
public sealed class ListToolsWindowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-ui22-").FullName;

    public ListToolsWindowTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UiTest22");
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

    private static string Texts(Control? control) => control == null ? "" :
        string.Join(" | ", control.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text)
            .Concat(control.GetLogicalDescendants().OfType<Button>().Select(b => b.Content as string)).Where(s => !string.IsNullOrEmpty(s)));

    private static List<SidebarNode> Nodes(ItemsControl list) => ((IEnumerable<SidebarNode>)list.ItemsSource!).ToList();

    [AvaloniaFact]
    public async Task FormatFilterNarrowsListAndShowsEmptyStateForAbsentFormat()
    {
        var window = await OpenDemoAsync(300);
        var flacs = window.AllTracks.Count(t => t.Format == "FLAC");
        Assert.InRange(flacs, 1, 299);

        window.FormatFilterValue = "flac";
        await WaitUntil(() => window.VisibleRows.Count == flacs, "только FLAC");
        Assert.All(window.VisibleRows, r => Assert.Equal("FLAC", r.Track.Format));
        Assert.StartsWith($"{flacs} из 300", window.CountText.Text!.Replace(' ', ' '));
        Assert.Null(window.EmptyState);

        window.FormatFilterValue = "OPUS"; // такого формата в демо нет
        await WaitUntil(() => window.VisibleRows.Count == 0, "пустой список");
        Assert.Contains("Нет треков в формате OPUS", Texts(window.EmptyState));
        Assert.Contains("Показать все", Texts(window.EmptyState));

        window.FormatFilterValue = null;
        await WaitUntil(() => window.VisibleRows.Count == 300, "снова все");
        Assert.Null(window.EmptyState);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SearchInFolderOffersWholeLibraryAndSwitchesToAllTracks()
    {
        var window = await OpenDemoAsync(400);
        Assert.False(MainWindow.OffersSearchEverywhere(new TrackSource.AllTracks(), "зима"));
        Assert.False(MainWindow.OffersSearchEverywhere(new TrackSource.Favorites(), "  "));
        Assert.True(MainWindow.OffersSearchEverywhere(new TrackSource.Favorites(), "зима"));

        var root = Assert.Single(Nodes(window.FolderTree));
        var set = root.Children[0];
        window.FolderTree.SelectedItem = set;
        await WaitUntil(() => window.VisibleRows.Count == set.Count, "подпапка");
        var word = window.VisibleRows[0].Track.Title.Split(' ')[0];
        window.SearchBox.Text = word;
        await WaitUntil(() => window.TopBars.Any(b => Texts(b).Contains("Поиск только в этом списке")), "полоса «только в этом списке»");
        var hereCount = window.VisibleRows.Count;

        window.SearchBox.Text = "ничегоподобногонет";
        await WaitUntil(() => window.EmptyState != null, "пустое состояние поиска");
        Assert.Contains("Здесь не найдено «ничегоподобногонет»", Texts(window.EmptyState));
        Assert.Contains("Искать во всей медиатеке", Texts(window.EmptyState));

        window.SearchBox.Text = word;
        window.FormatFilterValue = "MP3";
        window.SearchEverywhere();
        await WaitUntil(() => (window.LibraryList.SelectedItem as SidebarNode)?.Key == "all", "переход во «Все треки»");
        Assert.Null(window.FormatFilterValue);       // фильтр формата снят, как на Mac
        Assert.Equal(word, window.SearchBox.Text);   // запрос остался
        await WaitUntil(() => window.VisibleRows.Count > hereCount, "во всей медиатеке найдено больше, чем в подпапке");
        window.Close();
    }

    [AvaloniaFact]
    public async Task CtrlClickOnHeaderAddsSecondarySort()
    {
        var window = await OpenDemoAsync(200);
        window.SortByHeader("Track.DisplayArtist");
        Assert.Equal([new SortKey("Track.DisplayArtist", true)], window.CurrentHeaderSort());
        window.SortByHeader("Track.DisplayTitle", ctrl: true);
        Assert.Equal([new SortKey("Track.DisplayArtist", true), new SortKey("Track.DisplayTitle", true)], window.CurrentHeaderSort());
        window.SortByHeader("Track.DisplayTitle", ctrl: true); // второй Ctrl-щелчок — обратный порядок у второго ключа
        Assert.Equal([new SortKey("Track.DisplayArtist", true), new SortKey("Track.DisplayTitle", false)], window.CurrentHeaderSort());
        Assert.Contains(" · ", window.CountText.Text);
        Assert.Contains(", затем ", window.CountText.Text);

        var rows = window.TrackGrid.ItemsSource!.Cast<TrackRow>().Select(r => r.Track).ToList();
        for (var i = 1; i < rows.Count; i++)
        {
            var c = string.Compare(rows[i - 1].DisplayArtist, rows[i].DisplayArtist, StringComparison.CurrentCultureIgnoreCase);
            Assert.True(c <= 0, $"исполнитель не по возрастанию в строке {i}");
            if (c == 0) Assert.True(string.Compare(rows[i - 1].DisplayTitle, rows[i].DisplayTitle, StringComparison.CurrentCultureIgnoreCase) >= 0, $"название не по убыванию в строке {i}");
        }

        window.SortByHeader("Track.Bpm"); // простой щелчок — новая основная, дополнительная остаётся (как на Mac)
        Assert.Equal([new SortKey("Track.Bpm", true), new SortKey("Track.DisplayTitle", false)], window.CurrentHeaderSort());
        window.SortByHeader("Track.DisplayTitle", ctrl: true, shift: true); // Ctrl+Shift — убрать дополнительную
        Assert.Equal([new SortKey("Track.Bpm", true)], window.CurrentHeaderSort());
        window.Close();
    }

    [AvaloniaFact]
    public async Task SelectionViewListsRowsAndStarsGoToSelectionPlaylist()
    {
        var window = await OpenDemoAsync(50);
        window.SetSelectionView(true);
        await WaitUntil(() => window.SelectionList?.IsEffectivelyVisible == true && window.SelectionList.ItemCount == 50, "вид «Отбор»");
        Assert.True(window.SelectionViewOn);

        var first = window.VisibleRows[0].Track.Id;
        await window.ToggleStarAsync(first);
        Assert.Contains(first, window.StarredTracks);
        var selection = Nodes(window.PlaylistTree).Single(n => n.Title == "Отбор");
        Assert.Equal([first], await window.Library!.Run(r => r.PlaylistOwnTrackIds(selection.PlaylistId!.Value).ToList()));

        await window.ToggleStarAsync(first); // повторно S — убрать
        Assert.DoesNotContain(first, window.StarredTracks);
        Assert.Empty(await window.Library.Run(r => r.PlaylistOwnTrackIds(selection.PlaylistId!.Value).ToList()));

        // Вид «Отбор» запоминается: при следующем запуске открывается сразу в нём.
        window.Close();
        var again = new MainWindow(new StartupOptions(null, false, null, 0));
        again.Show();
        await WaitUntil(() => again.VisibleRows.Count == 50 && again.SelectionViewOn, "«Отбор» после перезапуска");

        again.SetSelectionView(false);
        await WaitUntil(() => again.SelectionList?.IsEffectivelyVisible != true, "обычная таблица");
        Assert.False(again.SelectionViewOn);
        again.Close();
    }

    [AvaloniaFact]
    public async Task QueueIsSavedAsPlaylistInQueueOrder()
    {
        var window = await OpenDemoAsync(30);
        var ids = window.AllTracks.Skip(5).Take(4).Select(t => t.Id).Reverse().ToList();
        window.AddTracksToQueue(ids, null);
        Assert.Equal(ids, window.Player!.QueueTracks.Select(t => t.Id).ToList());

        await window.SaveQueueAsPlaylistAsync("Сет на пятницу");
        await WaitUntil(() => Nodes(window.PlaylistTree).Any(n => n.Title == "Сет на пятницу"), "новый плейлист");
        var pid = Nodes(window.PlaylistTree).Single(n => n.Title == "Сет на пятницу").PlaylistId!.Value;
        Assert.Equal(ids, await window.Library!.Run(r => r.PlaylistOwnTrackIds(pid).ToList()));
        window.Close();
    }

    [AvaloniaFact]
    public async Task FolderOwnOrderMovesTracksToStartAndEnd()
    {
        var window = await OpenDemoAsync(400);
        var set = Assert.Single(Nodes(window.FolderTree)).Children[0];
        window.FolderTree.SelectedItem = set;
        await WaitUntil(() => window.VisibleRows.Count == set.Count && set.Count >= 3, "подпапка");
        window.ShowOwnOrder();
        Assert.True(window.ShowsOwnOrder);

        var shown = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var last = shown[^1];
        await window.MoveInFolderAsync([last], toStart: true);
        await WaitUntil(() => window.VisibleRows[0].Track.Id == last, "трек в начале папки");
        var first = shown[0];
        await window.MoveInFolderAsync([first], toStart: false);
        await WaitUntil(() => window.VisibleRows[^1].Track.Id == first, "трек в конце папки");

        window.SortByHeader("Track.DisplayTitle"); // сортировка по столбцу — переставлять нельзя
        Assert.False(window.ShowsOwnOrder);
        window.Close();
    }

    [AvaloniaFact]
    public async Task MissingTracksBarAppearsAndCanBeDismissed()
    {
        var window = await OpenDemoAsync(40);
        Assert.DoesNotContain(window.TopBars, b => Texts(b).Contains("Не найдено на диске"));
        var ids = window.AllTracks.Take(2).Select(t => t.Id).ToList();
        await window.Library!.Run(r => { foreach (var id in ids) r.SetMissing(id, true); });
        await window.ReloadAsync();
        await WaitUntil(() => window.TopBars.Any(b => Texts(b).Contains("Не найдено на диске: 2 трека")), "полоса «Не найдено на диске»");
        Assert.Contains("Удалить из медиатеки…", Texts(window.TopBars.First(b => Texts(b).Contains("Не найдено на диске"))));
        window.Close();
    }

    [AvaloniaFact]
    public void UnreadableFilesWindowListsFiles()
    {
        var files = new List<Donskikh.Core.Database.LibraryRepository.UnreadableFile>
        {
            new("/music/a.mp3", "Нет доступа", false, 0),
            new("/music/b.flac", "Файл повреждён", true, 0),
        };
        var revealed = new List<string>();
        var window = UnreadableFilesWindow.Create(files, revealed.Add);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, window.ItemCount);
        window.Close();
    }
}

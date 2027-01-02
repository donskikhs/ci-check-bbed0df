using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>Списки, поиск, меню и панель как на Mac (0.19.19).</summary>
public sealed class MacListsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-maclists-").FullName;

    public MacListsTests()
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
            if (watch.ElapsedMilliseconds > 20_000) throw new TimeoutException($"Не дождались: {what}");
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }
        Settle();
    }

    private static void Settle()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenAsync(int demo, double width = 1320)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, demo)) { Width = width, Height = 820 };
        window.Show();
        await Until(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == demo, "медиатека");
        return window;
    }

    /// <summary>Треки с заданными названием, исполнителем и тональностью — вместо демонстрационных.</summary>
    private static async Task FillAsync(MainWindow window, params (string Title, string? Artist, string? Key)[] tracks)
    {
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        await window.Library!.Run(r =>
        {
            for (var i = 0; i < tracks.Length; i++)
            {
                using var cmd = r.Database.Connection.CreateCommand();
                cmd.CommandText = "UPDATE tracks SET title = $t, artist = $a, camelot_key = $k WHERE id = $id";
                cmd.Parameters.AddWithValue("$t", tracks[i].Title);
                cmd.Parameters.AddWithValue("$a", (object?)tracks[i].Artist ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$k", (object?)tracks[i].Key ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$id", ids[i]);
                cmd.ExecuteNonQuery();
            }
        });
        await window.ReloadAsync();
    }

    /// <summary>Тональность — по кругу Camelot, номера в названиях — по значению, пустые — в конце в обе стороны.</summary>
    [AvaloniaFact]
    public async Task HeaderSortLikeOnMac()
    {
        var window = await OpenAsync(5);
        await FillAsync(window, ("Трек 10", "Б", "10A"), ("Трек 2", null, "2A"), ("Éclair", "А", "1B"), ("трек 1", "В", null), ("Zebra", "Г", "1A"));
        List<string> Shown(Func<Track, string?> f) => window.DisplayedRows().Select(r => f(r.Track) ?? "").ToList();

        window.SortByHeader("Track.CamelotKey");
        Assert.Equal(["1A", "1B", "2A", "10A", ""], Shown(t => t.CamelotKey));
        window.SortByHeader("Track.CamelotKey");
        Assert.Equal(["10A", "2A", "1B", "1A", ""], Shown(t => t.CamelotKey));

        window.SortByHeader("Track.DisplayTitle");
        Assert.Equal(["трек 1", "Трек 2", "Трек 10", "Éclair", "Zebra"], Shown(t => t.DisplayTitle));
        window.SortByHeader("Track.DisplayArtist");
        Assert.Equal("", Shown(t => t.Artist)[^1]);
        window.Close();
    }

    /// <summary>«eclair» находит «Éclair», «beyonce» — «Beyoncé»; «й», записанная двумя знаками, — то же «й».</summary>
    [AvaloniaFact]
    public async Task SearchIgnoresAccents()
    {
        var window = await OpenAsync(4);
        await FillAsync(window, ("Halo", "Beyoncé", null), ("Май", "Группа", null), ("Маи", "Группа", null), ("Ёлка", "Группа", null));
        async Task Finds(string text, params string[] titles)
        {
            window.SearchBox.Text = text;
            await Until(() => window.VisibleRows.Select(r => r.Track.Title).ToHashSet().SetEquals(titles), $"поиск «{text}»");
        }
        await Finds("beyonce", "Halo");
        await Finds("елка", "Ёлка");
        await Finds("Ма\u0438\u0306", "Май", "Маи"); // «й» двумя знаками (имена файлов с Mac); как на Mac, «й» = «и»
        window.Close();
    }

    private static MenuItem Item(ItemsControl menu, string header) => menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, header));
    private static void Click(MenuItem item) => item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));

    private static void BuildMenu(MainWindow window, string method, ContextMenu menu) =>
        typeof(MainWindow).GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, [typeof(ContextMenu)])!.Invoke(window, [menu]);

    private static SidebarNode Node(TreeView tree, long id)
    {
        static IEnumerable<SidebarNode> All(IEnumerable<SidebarNode> nodes) => nodes.SelectMany(n => All(n.Children).Prepend(n));
        return All((IEnumerable<SidebarNode>)tree.ItemsSource!).First(n => n.PlaylistId == id || n.IsRootFolder && n.FolderId == id);
    }

    private static async Task<long> PlaylistAsync(MainWindow window, string name, IEnumerable<long> tracks, long? parent = null)
    {
        long id = 0;
        await window.ChangePlaylistsAsync(r => { id = r.CreatePlaylist(name, parent); r.AppendToPlaylist(id, tracks.ToList()); });
        return id;
    }

    private static async Task OpenPlaylistAsync(MainWindow window, long id, int count)
    {
        window.PlaylistTree.SelectedItem = Node(window.PlaylistTree, id);
        await Until(() => Equals(window.Source, new TrackSource.Playlist(id)) && window.VisibleRows.Count == count, "плейлист открыт");
    }

    /// <summary>Выделено несколько — играют только они, в порядке списка; удаления — в порядке Mac.</summary>
    [AvaloniaFact]
    public async Task SelectedTracksBecomeTheQueue()
    {
        var window = await OpenAsync(8);
        var rows = window.DisplayedRows();
        window.TrackGrid.SelectedItem = rows[5];
        window.TrackGrid.SelectedItems.Add(rows[2]); // выделяли снизу вверх
        var menu = new ContextMenu();
        window.BuildTrackMenu(menu);
        Click(Item(menu, "Воспроизвести выбранное"));
        Assert.Equal([rows[2].Track.Id, rows[5].Track.Id], window.Player!.QueueTracks.Select(t => t.Id));
        var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header as string).ToList();
        Assert.Equal(["Удалить из медиатеки…", "Переместить в Корзину…"], headers[^2..]);
        Assert.Contains("Добавить в избранное", headers);

        window.TrackGrid.SelectedItem = rows[1];
        window.BuildTrackMenu(menu);
        Click(Item(menu, "Воспроизвести"));
        Assert.Equal(8, window.Player.QueueTracks.Count); // один трек — дальше идёт список
        window.Close();
    }

    /// <summary>В меню — путь плейлиста; вложить в себя, в своё вложенное и туда, где он уже лежит, не предлагается.</summary>
    [AvaloniaFact]
    public async Task PlaylistMenusShowPaths()
    {
        var window = await OpenAsync(4);
        var wedding = await PlaylistAsync(window, "Свадьба", []);
        var dances = await PlaylistAsync(window, "Танцы", [], wedding);
        var slow = await PlaylistAsync(window, "Медленные", [], dances);
        await PlaylistAsync(window, "Корпоратив", []);
        window.TrackGrid.SelectedItem = window.VisibleRows[0];
        var menu = new ContextMenu();
        window.BuildTrackMenu(menu);
        Assert.Equal(["Корпоратив", "Новый плейлист…", "Свадьба", "Свадьба › Танцы", "Свадьба › Танцы › Медленные"],
            Item(menu, "Добавить в плейлист").Items.OfType<MenuItem>().Select(i => (string)i.Header!).Order(StringComparer.Ordinal));

        window.PlaylistTree.SelectedItem = Node(window.PlaylistTree, dances);
        Settle();
        BuildMenu(window, "BuildPlaylistMenu", menu);
        Assert.Equal(["Верхний уровень", "Корпоратив"], Item(menu, "Вложить в").Items.OfType<MenuItem>().Select(i => (string)i.Header!));
        Click(Item(Item(menu, "Вложить в"), "Корпоратив"));
        await Until(() => window.PlaylistTargets().Any(t => t.Path == "Корпоратив › Танцы › Медленные"), "вложен");
        Assert.Equal([dances, slow], window.PlaylistSubtree(dances).Order());
        window.Close();
    }

    /// <summary>Несколько плейлистов: открыт нажатый последним, выбор переживает перечитывание, двигаются вместе.</summary>
    [AvaloniaFact]
    public async Task SeveralPlaylistsArePicked()
    {
        var window = await OpenAsync(6);
        var ids = window.VisibleRows.Select(r => r.Track.Id).ToList();
        var a = await PlaylistAsync(window, "А", ids.Take(1));
        var b = await PlaylistAsync(window, "Б", ids.Take(2));
        var c = await PlaylistAsync(window, "В", ids.Take(3));
        await OpenPlaylistAsync(window, a, 1);
        window.PlaylistTree.SelectedItems.Add(Node(window.PlaylistTree, b));
        await Until(() => window.VisibleRows.Count == 2, "открыт добавленный");
        Assert.Equal([a, b], window.PickedPlaylists().Select(p => p.Id).Order());

        await window.ReloadAsync();
        Assert.Equal(new TrackSource.Playlist(b), window.Source);
        Assert.Equal([a, b], window.PickedPlaylists().Select(p => p.Id).Order());

        var menu = new ContextMenu();
        BuildMenu(window, "BuildPlaylistMenu", menu);
        Assert.Contains("Удалить выбранные плейлисты (2)…", menu.Items.OfType<MenuItem>().Select(i => i.Header));
        var before = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).Select(n => n.PlaylistId!.Value).ToList();
        var down = before.IndexOf(c) > before.IndexOf(a);
        Click(Item(menu, down ? "Переместить ниже" : "Переместить выше"));
        await Until(() => !((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).Select(n => n.PlaylistId!.Value).SequenceEqual(before), "переставлены");
        Assert.Equal(down ? c : a, ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First().PlaylistId);

        window.PlaylistTree.SelectedItem = Node(window.PlaylistTree, c); // обычный щелчок — снова один
        await Until(() => window.VisibleRows.Count == 3, "открыт один");
        Assert.Single(window.PickedPlaylists());
        window.Close();
    }

    /// <summary>«Альбомы» — вид открытого списка: пункт панели остаётся, альбом открывается из него, вид помнится.</summary>
    [AvaloniaFact]
    public async Task AlbumsOfTheOpenList()
    {
        var window = await OpenAsync(12);
        await window.ChangeAsync(r => r.Database.Execute("UPDATE tracks SET album = 'Сборник', album_artist = 'Разные' WHERE id IN (SELECT id FROM tracks ORDER BY id LIMIT 3)"));
        await Until(() => window.AllTracks.Count(t => t.Album == "Сборник") == 3, "альбом");
        var album = Core.Library.LibraryOverview.AlbumGroups(window.AllTracks).First(a => a.TrackCount > 1);
        var tracks = window.AllTracks.Where(t => Core.Library.LibraryOverview.AlbumKey(t) == album.Key).Select(t => t.Id).ToList();
        var id = await PlaylistAsync(window, "Один альбом", tracks.Take(1));
        await OpenPlaylistAsync(window, id, 1);
        window.ShowAlbumsView();
        Assert.True(window.AlbumsShown && window.AltView.IsVisible && !window.TrackGrid.IsVisible);
        Assert.Equal(album.Key, Assert.Single(window.ShownAlbums).Key);
        Assert.Equal(1, window.ShownAlbums[0].TrackCount); // только то, что в плейлисте
        Assert.Equal(id, ((SidebarNode)window.PlaylistTree.SelectedItem!).PlaylistId);

        await window.OpenAlbumAsync(window.ShownAlbums[0]);
        Assert.True(window.TrackGrid.IsVisible);
        Assert.Single(window.VisibleRows);
        await window.ReloadAsync(); // анализ и проверка папок не выкидывают из альбома
        Assert.IsType<TrackSource.Album>(window.Source);
        window.TrackGrid.SelectedItem = window.VisibleRows[0];
        Assert.True(window.DeleteSelection(window.TrackGrid)); // из плейлиста, а не из медиатеки
        await Until(() => window.VisibleRows.Count == 0, "трек убран из плейлиста");
        Assert.Empty(window.OwnedWindows);
        Assert.Equal(12, window.AllTracks.Count);
        window.ShowListView();
        await Until(() => Equals(window.Source, new TrackSource.Playlist(id)), "назад к плейлисту");

        window.ShowAlbumsView();
        window.LibraryList.SelectedItem = ((IEnumerable<SidebarNode>)window.LibraryList.ItemsSource!).First(n => n.Key == "all");
        await Until(() => window.ShownAlbums.Count > 1, "альбомы всей медиатеки");
        window.Close();

        var again = new MainWindow(new StartupOptions(null, false, null, null)) { Width = 1320, Height = 820 };
        again.Show();
        await Until(() => again.ReloadCount > 0 && again.ShownAlbums.Count > 1, "вид запомнен");
        Assert.True(again.ViewAlbumsButton.IsChecked);
        again.Close();
    }

    /// <summary>Под играющий в отсортированном списке — следующим; папка встаёт в плейлист на указанное место.</summary>
    [AvaloniaFact]
    public async Task DropUnderPlayingAndFolderPlace()
    {
        var window = await OpenAsync(8);
        await PlayAsync(window);
        window.SortByHeader("Track.DisplayTitle");
        var rows = window.DisplayedRows();
        var at = rows.FindIndex(r => r.Track.Id == window.CurrentTrack!.Id);
        var far = rows[at >= 4 ? 0 : 7];
        var drag = new MainWindow.TrackDrag([far.Track.Id], null, [], [], window.Source);
        Assert.Equal([far.Track.Id], window.UnderPlayingInList(drag, at + 1).Select(t => t.Id));
        Assert.Empty(window.UnderPlayingInList(drag, at));
        // Строка сразу над играющим, брошенная под него, — перенос, а не «своё место».
        var above = new MainWindow.TrackDrag([rows[at - 1].Track.Id], null, [], [], window.Source);
        Assert.False(window.IsDropOnOwnPlace(above, rows.ElementAtOrDefault(at + 1)));
        Assert.Equal([rows[at - 1].Track.Id], window.UnderPlayingInList(above, at + 1).Select(t => t.Id));

        var ids = window.AllTracks.Select(t => t.Id).ToList();
        var id = await PlaylistAsync(window, "П", ids.Take(2));
        await OpenPlaylistAsync(window, id, 2);
        var folder = ((IEnumerable<SidebarNode>)window.FolderTree.ItemsSource!).First();
        await window.AddFolderToPlaylistAsync(new MainWindow.FolderDrag(folder.FolderId!.Value, null), id, window.VisibleRows[1].EntryId);
        await Until(() => window.VisibleRows.Count > 2, "папка в плейлисте");
        Assert.Equal(ids[0], window.VisibleRows[0].Track.Id);
        Assert.Equal(ids[1], window.VisibleRows[^1].Track.Id);
        window.Close();
    }

    private async Task PlayAsync(MainWindow window)
    {
        var path = Path.Combine(_dir, "tone.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        var id = (await window.Library!.Run(r => new Core.Library.LibraryImporter(r.Database).ImportFiles([path]))).First();
        await window.ReloadAsync();
        window.PlayFromList(window.VisibleRows.First(r => r.Track.Id == id));
        await Until(() => window.CurrentTrack?.Id == id, "трек играет");
    }
}

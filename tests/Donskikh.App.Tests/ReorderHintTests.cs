using Avalonia.Collections;
using Avalonia.Headless.XUnit;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>Перенос строки в отсортированном списке объясняет причину, а не молчит (Mac 1.1.18, ReorderHint118Tests).</summary>
public sealed class ReorderHintTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-reorder-").FullName;

    public ReorderHintTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "Reorder");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static MainWindow.TrackDrag Drag(MainWindow w, TrackSource source, params int[] rows)
    {
        var all = w.DisplayedRows();
        return new(rows.Select(i => all[i].Track.Id).ToList(), null, rows.Where(i => all[i].EntryId != null).Select(i => all[i].EntryId!.Value).ToList(), [], source);
    }

    [AvaloniaFact]
    public async Task SortedPlaylistExplainsAndRestores()
    {
        var window = new MainWindow(new StartupOptions(null, false, null, 6));
        window.Show();
        Task Until(Func<bool> done, string what) => TesterFeedback0191Tests.WaitUntil(done, what);
        await Until(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == 6, "строки");

        // «Все треки»: своего порядка нет — объяснять нечего.
        Assert.Null(window.ReorderBlockFor(Drag(window, window.Source, 0)));

        var ids = window.AllTracks.OrderByDescending(t => t.DisplayTitle).Take(4).Select(t => t.Id).ToList();
        var pid = await window.Library!.Run(r => r.CreatePlaylist("П"));
        await window.Library.Run(r => r.AppendToPlaylist(pid, ids));
        await window.ReloadAsync();
        window.PlaylistTree.SelectedItem = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == pid);
        await Until(() => window.VisibleRows.Count == 4, "плейлист");
        var source = window.Source;
        Assert.Null(window.ReorderBlockFor(Drag(window, source, 0)));

        // Щелчок по заголовку колонки: раньше перенос молча менял скрытый порядок плейлиста.
        ((DataGridCollectionView)window.TrackGrid.ItemsSource!).SortDescriptions.Add(DataGridSortDescription.FromPath("Track.Id"));
        var drag = Drag(window, source, 1);
        Assert.Equal(MainWindow.ReorderBlock.Sorted, window.ReorderBlockFor(drag));
        Assert.Null(window.ReorderBlockFor(drag with { From = new TrackSource.AllTracks() })); // чужой список — не перестановка
        Assert.Null(window.ReorderBlockFor(drag with { QueueIndexes = [2] }));

        // На своё место — без окна.
        var rows = window.DisplayedRows();
        Assert.True(window.IsDropOnOwnPlace(drag, rows[1]));
        Assert.True(window.IsDropOnOwnPlace(drag, rows[2]));
        Assert.False(window.IsDropOnOwnPlace(drag, rows[3]));
        Assert.False(window.IsDropOnOwnPlace(drag, null));
        Assert.False(window.IsDropOnOwnPlace(Drag(window, source, 0, 2), rows[2]));

        window.ReorderAnswerForTest = _ => 0;
        await window.ExplainReorderBlockAsync(MainWindow.ReorderBlock.Sorted);
        Assert.False(window.ShowsOwnOrder);
        window.ReorderAnswerForTest = _ => 1;
        await window.ExplainReorderBlockAsync(MainWindow.ReorderBlock.Sorted);
        Assert.True(window.ShowsOwnOrder);
        Assert.Equal(ids, window.DisplayedRows().Select(r => r.Track.Id));
        Assert.Null(window.ReorderBlockFor(Drag(window, source, 1)));
        window.Close();
    }
}

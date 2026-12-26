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

/// <summary>0.19.12: очередь идёт за плейлистом (отчёт 1d7b35), перенос нескольких треков, поиск, анализ, пустые подпапки (чат 26.12).</summary>
public sealed class TesterFeedback01912Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-01912-").FullName;

    public TesterFeedback01912Tests()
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

    /// <summary>Сет собирают на ходу: добавил, переставил, убрал — следующим всегда играет то, что ниже в плейлисте.</summary>
    [AvaloniaFact]
    public async Task QueueFollowsEveryEditOfThePlayingPlaylist()
    {
        var (window, pid, ids) = await PlayingAsync();
        var third = window.VisibleRows[3].EntryId;
        await window.AddToPlaylistAsync(pid, [ids[5]], third);                       // в середину
        await Until(() => Shown(window).Length == 6, "добавлен");
        Assert.Equal([ids[0], ids[1], ids[2], ids[5], ids[3], ids[4]], Queue(window));
        await window.AddToPlaylistAsync(pid, [ids[6]]);                              // в конец
        await Until(() => Shown(window).Length == 7, "добавлен второй");
        Assert.Equal(Shown(window), Queue(window));
        await window.MoveEntriesAsync(pid, [window.VisibleRows[6].EntryId!.Value], toStart: true);
        await Until(() => Shown(window)[0] == ids[6], "переставлен");
        Assert.Equal(Shown(window), Queue(window));
        await window.RemovePlaylistEntriesFromPanelAsync([window.VisibleRows[3].EntryId!.Value]); // следующий
        await Until(() => Shown(window).Length == 6, "убран");
        Assert.Equal(Shown(window), Queue(window));
        Assert.Equal(ids[1], window.CurrentTrack!.Id);
        Assert.NotNull(window.FollowLink);
        window.Close();
    }

    /// <summary>Трек бросили на имя играющего плейлиста, а открыт другой раздел.</summary>
    [AvaloniaFact]
    public async Task QueueFollowsThePlaylistThatIsNotOpen()
    {
        var (window, pid, ids) = await PlayingAsync();
        window.LibraryList.SelectedItem = ((IEnumerable<SidebarNode>)window.LibraryList.ItemsSource!).First(n => n.Key == "all");
        await Until(() => window.VisibleRows.Count > 5, "все треки");
        await window.AddToPlaylistAsync(pid, [ids[5]]);
        await Until(() => Queue(window).Length == 6, "очередь");
        Assert.Equal(ids[5], Queue(window)[^1]);
        window.Close();
    }

    /// <summary>Играющий трек убрали из плейлиста: он доигрывает, дальше — тот, что стоял под ним.</summary>
    [AvaloniaFact]
    public async Task RemovedPlayingTrackKeepsItsPlace()
    {
        var (window, _, ids) = await PlayingAsync();
        await window.RemovePlaylistEntriesFromPanelAsync([window.VisibleRows[1].EntryId!.Value]);
        await Until(() => Shown(window).Length == 4, "убран");
        Assert.Equal(ids[1], window.CurrentTrack!.Id);
        Assert.Equal(ids[2], window.Player!.UpNext(1).Single().Id);
        window.Close();
    }

    /// <summary>Плейлист удалили или очистили — музыка не обрывается: очередь остаётся прежней.</summary>
    [AvaloniaFact]
    public async Task EmptiedPlaylistLeavesTheQueue()
    {
        var (window, _, ids) = await PlayingAsync();
        await window.RemovePlaylistEntriesFromPanelAsync(window.VisibleRows.Select(r => r.EntryId!.Value).ToList());
        await Until(() => window.VisibleRows.Count == 0, "пусто");
        Assert.Equal(ids.Take(5), Queue(window));
        window.Close();
    }

    /// <summary>Уже сыгранный трек поставили ниже ещё раз — он прозвучит снова.</summary>
    [AvaloniaFact]
    public async Task RepeatPlacedBelowPlaysAgain()
    {
        var (window, pid, ids) = await PlayingAsync(at: 2);
        await window.AddToPlaylistAsync(pid, [ids[0]], window.VisibleRows[4].EntryId);
        await Until(() => Shown(window).Length == 6, "повтор добавлен");
        Assert.Equal([ids[3], ids[0], ids[4]], window.Player!.UpNext(5).Select(t => t.Id));
        window.Close();
    }

    /// <summary>Без автосведения следующий файл открыт заранее: после правки плейлиста открывается новый следующий.</summary>
    [AvaloniaFact]
    public async Task OpenedNextFileFollowsThePlaylist()
    {
        var (window, pid, ids) = await PlayingAsync();
        var player = window.Player!;
        player.Automix = player.Automix with { IsEnabled = false };
        await Until(() => player.OpenedNextId == ids[2], "открыт следующий");
        await window.RemovePlaylistEntriesFromPanelAsync([window.VisibleRows[2].EntryId!.Value]);
        await Until(() => Shown(window).Length == 4, "убран");
        Assert.Equal(ids[3], player.OpenedNextId);
        await window.AddToPlaylistAsync(pid, [ids[5]], window.VisibleRows[2].EntryId); // сразу под играющий
        await Until(() => Shown(window).Length == 5, "добавлен");
        Assert.Equal(ids[5], player.OpenedNextId);
        window.Close();
    }

    /// <summary>Трек добавили выше играющего посреди сведения: сведение доигрывает, дальше — по списку.</summary>
    [AvaloniaFact]
    public async Task PlaylistEditKeepsTheRunningTransition()
    {
        var (window, pid, ids) = await PlayingAsync();
        var player = window.Player!;
        player.Volume = 0;
        MainWindowTests.SkipWithoutSound(window, player);
        player.Automix = player.Automix with { IsEnabled = true, Mode = Donskikh.Core.Mixing.AutomixMode.Crossfade, CrossfadeSeconds = 6 };
        player.Seek(0.7);
        await Until(() => player.TransitionProgress is > 0.05, "переход идёт: " + player.SoundState);
        await window.AddToPlaylistAsync(pid, [ids[5]], window.VisibleRows[0].EntryId);
        await Until(() => Shown(window).Length == 6, "добавлен");
        Assert.NotNull(player.TransitionProgress);
        await Until(() => window.CurrentTrack?.Id == ids[2] && !player.HasPreparedMix, "сведение доиграло");
        Assert.Equal(ids[3], player.UpNext(1).Single().Id);
        window.Close();
    }

    /// <summary>Открыты «Все треки», трек бросают на имя плейлиста: таблица не строится заново (десятки МБ мусора на трек).</summary>
    [AvaloniaFact]
    public async Task PlaylistEditDoesNotRebuildAnotherList()
    {
        var window = await OpenAsync();
        long id = 0;
        await window.ChangeAsync(r => id = r.CreatePlaylist("Свадьба"));
        Render();
        var (shown, builds) = (window.TrackGrid.ItemsSource, window.ViewBuilds);
        await window.AddToPlaylistAsync(id, [window.AllTracks[1].Id]);
        Assert.Equal(1, ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == id).Count);
        Assert.Equal(builds, window.ViewBuilds);
        Assert.Same(shown, window.TrackGrid.ItemsSource);
        window.Close();
    }

    /// <summary>Правка плейлиста не перечитывает все треки: на слабом ноутбуке это рвало звук (отчёт 1d7b35).</summary>
    [AvaloniaFact]
    public async Task PlaylistEditDoesNotRereadTheLibrary()
    {
        var (window, pid, ids) = await PlayingAsync();
        var (reloads, all) = (window.ReloadCount, window.AllTracks);
        await window.AddToPlaylistAsync(pid, [ids[5]]);
        await Until(() => Shown(window).Length == 6, "добавлен");
        await window.ImportDroppedAsync([Path.Combine(_dir, "7.wav")]); // уже в медиатеке
        Assert.Equal(reloads, window.ReloadCount);
        Assert.Same(all, window.AllTracks);
        window.Close();
    }

    private static Point At(MainWindow window, TrackRow row)
    {
        var shown = window.TrackGrid.GetVisualDescendants().OfType<DataGridRow>().First(r => ReferenceEquals(r.DataContext, row));
        return shown.TranslatePoint(new Point(200, shown.Bounds.Height / 2), window)!.Value;
    }

    [AvaloniaFact]
    public async Task AllSelectedRowsAreDragged()
    {
        var window = await OpenAsync();
        await OpenPlaylistAsync(window, Shown(window));
        var rows = window.VisibleRows.ToList();
        MainWindow.TrackDrag? drag = null;
        window.DragForTest = d => drag = d;
        window.TrackGrid.SelectedItems.Clear(); // первая строка выделена сразу
        foreach (var i in new[] { 3, 1, 2 }) window.TrackGrid.SelectedItems.Add(rows[i]);
        Render();
        var p = At(window, rows[2]);
        window.MouseMove(p);
        window.MouseDown(p, MouseButton.Left);
        window.MouseMove(p + new Point(0, 30), RawInputModifiers.LeftMouseButton);
        window.MouseUp(p + new Point(0, 30), MouseButton.Left);
        Assert.Equal(rows.Skip(1).Take(3).Select(r => r.EntryId!.Value), drag!.EntryIds); // в порядке списка

        // Простой щелчок по одной из выделенных по-прежнему оставляет одну, и тащится она.
        drag = null;
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Render();
        Assert.Single(window.TrackGrid.SelectedItems);
        p = At(window, rows[4]);
        window.MouseDown(p, MouseButton.Left);
        window.MouseMove(p + new Point(0, -30), RawInputModifiers.LeftMouseButton);
        window.MouseUp(p, MouseButton.Left);
        Assert.Equal([rows[4].EntryId!.Value], drag!.EntryIds);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SearchIsClearedInAnotherSectionButKeptForSearchEverywhere()
    {
        var window = await OpenAsync();
        var hidden = window.VisibleRows[2].Track; // у первых двух демо-треков название одно
        var title = hidden.Title;
        var id = await OpenPlaylistAsync(window, Shown(window).Where(t => t != hidden.Id).ToList());
        window.SearchBox.Text = title;
        await Until(() => window.VisibleRows.Count == 0, "здесь такого нет");
        window.SearchEverywhere();
        await Until(() => window.VisibleRows.Count == 1, "нашлось во всей медиатеке");
        Assert.Equal(title, window.SearchBox.Text);
        window.PlaylistTree.SelectedItem = ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).First(n => n.PlaylistId == id);
        await Until(() => window.VisibleRows.Count == 4, "плейлист целиком");
        Assert.True(string.IsNullOrEmpty(window.SearchBox.Text));
        window.Close();
    }

    [AvaloniaFact]
    public async Task EmptySubfolderIsShownAndSectionsAreReordered()
    {
        var window = await OpenAsync();
        var id = await OpenPlaylistAsync(window, Shown(window).Take(3).ToList());
        long a = 0, b = 0;
        await window.ChangePlaylistsAsync(r => { a = r.CreatePlaylist("Банкет", id); b = r.CreatePlaylist("Танцы", id); });
        Render();
        string[] Headers() => window.TrackGrid.GetVisualDescendants().OfType<DataGridRowGroupHeader>().Where(h => h.IsVisible)
            .OrderBy(h => h.TranslatePoint(default, window)!.Value.Y)
            .Select(h => ((Avalonia.Collections.DataGridCollectionViewGroup)h.DataContext!).Key.ToString()!.Split("  ·  ")[0]).ToArray();
        await Until(() => { Render(); return Headers().Length == 3; }, "разделы: " + string.Join(",", Headers()));
        Assert.Equal(["Без подпапки", "Банкет", "Танцы"], Headers());
        await window.MovePlaylistToAsync(b, a);
        await Until(() => { Render(); return Headers().SequenceEqual(["Без подпапки", "Танцы", "Банкет"]); }, "новый порядок");
        await window.AddToPlaylistAsync(a, [window.AllTracks[4].Id]);
        await Until(() => { Render(); return window.VisibleRows.Count == 4 && Headers().Length == 3; }, "трек в подпапке");
        window.SearchBox.Text = window.AllTracks[4].Title;
        await Until(() => { Render(); return window.VisibleRows.Count == 1 && Headers().Length == 1; }, "при поиске пустых нет");
        window.Close();
    }

    private static string[] SectionsOnScreen(MainWindow window) => window.TrackGrid.GetVisualDescendants().OfType<DataGridRowGroupHeader>().Where(h => h.IsVisible)
        .OrderBy(h => h.TranslatePoint(default, window)!.Value.Y)
        .Select(h => ((Avalonia.Collections.DataGridCollectionViewGroup)h.DataContext!).Key.ToString()!.Split("  ·  ")[0]).ToArray();

    /// <summary>Пустой раздел — на своём месте, а первый трек в нём виден сразу, даже если до этого щёлкали по таблице.</summary>
    [AvaloniaFact]
    public async Task EmptySectionKeepsItsPlaceAndShowsTheFirstTrack()
    {
        var window = await OpenAsync();
        var id = await OpenPlaylistAsync(window, Shown(window).Take(2).ToList());
        long a = 0, b = 0;
        await window.ChangePlaylistsAsync(r => { a = r.CreatePlaylist("Банкет", id); b = r.CreatePlaylist("Танцы", id); r.AppendToPlaylist(b, [window.AllTracks[3].Id]); });
        await Until(() => { Render(); return SectionsOnScreen(window).SequenceEqual(["Без подпапки", "Банкет", "Танцы"]); }, "пустой раздел между двумя");
        window.NoteCollapsedGroups(); // щелчок по таблице
        await window.AddToPlaylistAsync(a, [window.AllTracks[4].Id]);
        await Until(() => window.VisibleRows.Count == 4, "трек в разделе");
        Render();
        Assert.Contains(window.TrackGrid.GetVisualDescendants().OfType<DataGridRow>(), r => r.IsVisible && ((TrackRow)r.DataContext!).PlaylistId == a);
        window.Close();
    }

    /// <summary>Новый плейлист с подпапками и без единого трека: разделы видны, бросать есть куда.</summary>
    [AvaloniaFact]
    public async Task SectionsAreShownInAPlaylistWithoutTracks()
    {
        var window = await OpenAsync();
        var id = await OpenPlaylistAsync(window, []);
        await window.ChangePlaylistsAsync(r => { r.CreatePlaylist("Банкет", id); r.CreatePlaylist("Танцы", id); });
        await Until(() => { Render(); return SectionsOnScreen(window).SequenceEqual(["Банкет", "Танцы"]); }, "разделы: " + string.Join(",", SectionsOnScreen(window)));
        window.Close();
    }

    [AvaloniaFact]
    public async Task AnalysisSwitchStopsTheRunningAnalysis()
    {
        var (window, _, ids) = await PlayingAsync(); // демо-треки без файлов анализ пропускает
        var started = new TaskCompletionSource();
        var analysis = window.Analysis!;
        analysis.Cancel();
        await analysis.Completion;
        analysis.Analyzer = (_, ct) => { started.TrySetResult(); ct.WaitHandle.WaitOne(20000); ct.ThrowIfCancellationRequested(); throw new InvalidOperationException(); };
        await window.Library!.Run(r => r.ResetAnalysis(ids));
        analysis.AnalyzePending();
        await Until(() => started.Task.IsCompleted, "анализ идёт");
        window.SetAutoAnalyze(false);
        await Until(() => !analysis.IsRunning, "остановлен");
        Assert.False(window.AutoAnalyze);
        Assert.Equal("0", await window.Library.Run(r => r.Setting(MainWindow.AutoAnalyzeSettingKey)));
        window.SetAutoAnalyze(true);
        await Until(() => analysis.IsRunning, "пошёл снова");
        analysis.Cancel();
        window.Close();
    }

    /// <summary>Чёрно-оранжевое оформление применяется целиком: чёрный фон и оранжевый цвет.</summary>
    [AvaloniaFact]
    public void BlackOrangeSchemeIsOffered()
    {
        var scheme = Assert.Single(ThemeSettings.Schemes, s => s.Id == "blackOrange");
        Assert.Equal(4, scheme.Accents.Select(a => a.Rgb).Distinct().Count());
        Assert.Equal(ThemeSettings.Schemes.Length, ThemeSettings.Schemes.Select(s => s.Id).Distinct().Count());
    }
}

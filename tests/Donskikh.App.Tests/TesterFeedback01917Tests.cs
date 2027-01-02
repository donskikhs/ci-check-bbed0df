using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>Просьбы тестеров 27–29.12: средний плеер, «Отбор», подпапки, играющий плейлист, нечитаемые файлы, выходы.</summary>
public sealed class TesterFeedback01917Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-01917-").FullName;

    public TesterFeedback01917Tests()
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
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenAsync(int demo)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, demo));
        window.Show();
        await Until(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == demo, "медиатека");
        return window;
    }

    private string Tone(string name)
    {
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        return path;
    }

    private static Point Center(Visual target, Window window) =>
        target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window) ?? throw new InvalidOperationException("не на экране");

    /// <summary>Видео 28.12 и чат 29.12: «не переходить к следующему» и настройки — в среднем плеере; всё помещается в самом узком окне.</summary>
    [AvaloniaFact]
    public async Task MediumPlayerHasStopAfterAndSettings()
    {
        var window = await OpenAsync(5);
        window.ShowCompact(CompactMode.Medium);
        var compact = window.CompactWindow!;
        compact.Width = compact.MinWidth;
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        compact.StopAfterButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(window.Player!.StopAfterTrack);
        compact.Refresh();
        Assert.True(compact.StopAfterButton.IsChecked);
        window.Player.StopAfterTrack = false; // из главного окна или настроек
        Dispatcher.UIThread.RunJobs();
        Assert.False(compact.StopAfterButton.IsChecked);

        Assert.Contains(compact.GetVisualDescendants().OfType<Button>(), b => Equals(ToolTip.GetTip(b), L.T("Настройки…")) && b.IsEffectivelyVisible);
        foreach (var b in compact.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("transport") || b.Classes.Contains("compactIcon")))
        {
            if (!b.IsEffectivelyVisible) continue;
            var left = b.TranslatePoint(default, compact)!.Value.X;
            Assert.True(left >= 0 && left + b.Bounds.Width <= compact.ClientSize.Width, $"{ToolTip.GetTip(b)}: {left}…{left + b.Bounds.Width} из {compact.ClientSize.Width}");
        }
        window.Close();
    }

    /// <summary>Чат 29.12: двойной щелчок в «Отборе» выпускал трек в зал.</summary>
    [AvaloniaFact]
    public async Task DoubleClickInSelectionListensInsteadOfPlaying()
    {
        var window = await OpenAsync(0);
        await window.Library!.Run(r => new Core.Library.LibraryImporter(r.Database).ImportFiles([Tone("a.mp3"), Tone("b.mp3")]));
        await window.ReloadAsync();
        await Until(() => window.VisibleRows.Count == 2, "два трека");
        window.SetSelectionView(true);
        await Until(() => window.SelectionList!.ContainerFromIndex(1) != null, "строки «Отбора»");
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        var title = window.SelectionList!.ContainerFromIndex(1)!.GetVisualDescendants().OfType<TextBlock>().First(t => t.Bounds.Width > 20);
        var at = Center(title, window);
        for (var i = 0; i < 2; i++) { window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left); }
        var track = ((TrackRow)window.SelectionList.SelectedItem!).Track;
        Assert.Null(window.Player!.CurrentTrack);
        Assert.Equal(track.Id, window.Player.PreviewTrackId);
        window.Close();
    }

    /// <summary>Отчёт 2a8158: у заголовка подпапки — свои пункты, а не меню трека.</summary>
    [AvaloniaFact]
    public async Task SubfolderHeaderHasItsOwnMenu()
    {
        var window = await OpenAsync(8);
        var ids = window.VisibleRows.Take(4).Select(r => r.Track.Id).ToList();
        var playlist = await window.Library!.Run(r => { var p = r.CreatePlaylist("Свадьба", null); r.AppendToPlaylist(p, ids); return p; });
        await window.ReloadAsync();
        var tree = window.FindControl<TreeView>("PlaylistTree")!;
        tree.SelectedItem = ((IEnumerable<SidebarNode>)tree.ItemsSource!).Single();
        await Until(() => window.VisibleRows.Count == 4, "плейлист открыт");
        await window.MoveToNewSubfolderAsync(playlist, window.VisibleRows.Take(2).Select(r => r.EntryId!.Value).ToList(), "Медленные");
        await Until(() => window.VisibleRows.Any(r => r.PlaylistId != playlist), "подпапка");
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();

        var grid = window.FindControl<DataGrid>("TrackGrid")!;
        List<string> MenuAt(Visual target)
        {
            var point = Center(target, window);
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            var headers = grid.ContextMenu!.Items.OfType<MenuItem>().Select(i => i.Header as string ?? "").ToList();
            grid.ContextMenu.Close();
            Dispatcher.UIThread.RunJobs();
            return headers;
        }
        var header = grid.GetVisualDescendants().OfType<DataGridRowGroupHeader>()
            .First(h => h.IsVisible && h.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("Медленные") == true));
        var items = MenuAt(header);
        Assert.Contains(L.T("Переименовать…"), items);
        Assert.Contains(L.T("Удалить подпапку с треками…"), items);
        Assert.DoesNotContain(L.T("Изменить теги…"), items);
        // Следующее меню — по строке: снова меню трека.
        grid.SelectedItem = window.VisibleRows[^1];
        Assert.Contains(L.T("Изменить теги…"), MenuAt(grid.GetVisualDescendants().OfType<DataGridRow>().First(r => ReferenceEquals(r.DataContext, window.VisibleRows[^1]))));

        // Убрать подпапку: треки остаются в плейлисте.
        var folder = window.VisibleRows.First(r => r.PlaylistId != playlist).PlaylistId!.Value;
        await window.DissolveSubfolderAsync(playlist, folder);
        await Until(() => window.VisibleRows.Count == 4 && window.VisibleRows.All(r => r.PlaylistId is null || r.PlaylistId == playlist), "все четыре в плейлисте");
        Assert.DoesNotContain(await window.Library.Run(r => r.Playlists()), p => p.Id == folder);
        window.Close();
    }

    /// <summary>Чат 28.12: играющий плейлист помечен и в боковой панели, и остаётся помеченным после перечитывания.</summary>
    [AvaloniaFact]
    public async Task PlayingPlaylistIsMarkedInTheSidebar()
    {
        var window = await OpenAsync(0);
        await window.Library!.Run(r =>
        {
            var ids = new Core.Library.LibraryImporter(r.Database).ImportFiles([Tone("a.mp3"), Tone("b.mp3")]);
            r.AppendToPlaylist(r.CreatePlaylist("Свадьба", null), ids);
            r.AppendToPlaylist(r.CreatePlaylist("Банкет", null), ids);
        });
        await window.ReloadAsync();
        var tree = window.FindControl<TreeView>("PlaylistTree")!;
        SidebarNode Node(string title) => ((IEnumerable<SidebarNode>)tree.ItemsSource!).Single(n => n.Title == title);
        Assert.False(Node("Свадьба").IsPlaying);
        tree.SelectedItem = Node("Свадьба");
        await Until(() => window.VisibleRows.Count == 2 && window.VisibleRows[0].EntryId != null, "плейлист");
        window.PlayFromList(window.VisibleRows[0]);
        Assert.True(Node("Свадьба").IsPlaying);
        Assert.Equal("IconVolume", Node("Свадьба").ShownIcon);
        Assert.False(Node("Банкет").IsPlaying);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        // Открытый плейлист — на цветной подложке: название и значок на ней другого цвета.
        var accent = (Avalonia.Media.ISolidColorBrush)Application.Current!.FindResource("Accent")!;
        var line = tree.GetVisualDescendants().OfType<DockPanel>().Single(d => d.DataContext == Node("Свадьба") && d.Classes.Contains("node"));
        Assert.True(line.Classes.Contains("picked"));
        Assert.NotEqual(accent.Color, ((Avalonia.Media.ISolidColorBrush)line.Children.OfType<PathIcon>().Single().Foreground!).Color);
        Assert.NotEqual(accent.Color, ((Avalonia.Media.ISolidColorBrush)line.Children.OfType<TextBlock>().Single(t => t.Text == "Свадьба").Foreground!).Color);
        await window.ReloadAsync();
        Assert.True(Node("Свадьба").IsPlaying);
        window.Close();
    }

    /// <summary>Видео 27.12: файлы с длиной 0:00 выглядели обычными треками.</summary>
    [AvaloniaFact]
    public async Task UnreadableFileIsMarkedInTheList()
    {
        var window = await OpenAsync(0);
        var broken = Path.Combine(_dir, "битый.mp3");
        File.WriteAllBytes(broken, new byte[20_000]);
        var id = (await window.Library!.Run(r => new Core.Library.LibraryImporter(r.Database).ImportFiles([broken, Tone("a.mp3")]))).First();
        await window.Library.Run(r => r.MarkAnalysisFailed(id, "вместо звука нули"));
        await window.ReloadAsync();
        await Until(() => window.VisibleRows.Count == 2, "строки");
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        var row = window.VisibleRows.Single(r => r.Track.FilePath == broken);
        Assert.True(row.Track.IsUnreadable);
        Assert.Equal(L.T("ошибка"), row.Track.DurationText);
        var shown = window.FindControl<DataGrid>("TrackGrid")!.GetVisualDescendants().OfType<DataGridRow>().Where(r => r.IsVisible && r.DataContext is TrackRow).ToList();
        Assert.Contains("вместо звука нули", ToolTip.GetTip(shown.Single(r => ReferenceEquals(r.DataContext, row))) as string);
        Assert.Null(ToolTip.GetTip(shown.Single(r => !ReferenceEquals(r.DataContext, row))));
        window.Close();
    }

    /// <summary>Чат 28.12: HDMI «не использовать никогда» — убран из списков и после перезапуска; выбранный не прячется.</summary>
    [AvaloniaFact]
    public async Task HiddenOutputIsGoneFromTheLists()
    {
        static void Scan(MainWindow w) => w.Player!.Service.ScanDevices = () =>
            [new("HDMI", false, 2), new("Пульт", false, 4), new("Динамики", true, 2)];
        var window = await OpenAsync(1);
        Scan(window);
        await Until(() => window.Player!.DeviceNames().Contains("HDMI"), "устройства");
        window.Player!.SetOutputHidden("HDMI", true);
        Assert.Equal(["Пульт", "Динамики"], window.Player.DeviceNames());
        window.Player.PreviewDevice = "HDMI";
        Assert.Contains("HDMI", window.Player.DeviceNames());
        window.Player.PreviewDevice = null;
        await window.Library!.Run(_ => 0); // запись настройки дошла до базы
        window.Close();

        var again = new MainWindow(new StartupOptions(null, false, null, 0));
        again.Show();
        await Until(() => again.Library != null && again.ReloadCount > 0 && again.Player != null, "второй запуск");
        Scan(again);
        await Until(() => again.Player!.Devices().Any(d => d.Name == "HDMI") && again.Player.DeviceNames().Count == 2, "HDMI убран");
        again.Player!.SetOutputHidden("HDMI", false);
        Assert.Contains("HDMI", again.Player.DeviceNames());
        again.Close();
    }
}

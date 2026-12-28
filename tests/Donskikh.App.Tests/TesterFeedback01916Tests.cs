using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Database;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>0.19.16: «Выстроить» для плейлиста и ответ, почему ничего не изменилось; кнопка «Фейд» (чат 28.12.2026).</summary>
public sealed class TesterFeedback01916Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-01916-").FullName;

    public TesterFeedback01916Tests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UiTest");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task Until(Func<bool> condition, string what, int seconds = 20)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(seconds), what);
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static readonly double[] Mixed = [128, 90, 127, 92, 126, 91];

    /// <summary>Плейлист из шести настоящих файлов с темпами вперемешку.</summary>
    private async Task<(MainWindow Window, long Playlist, List<long> Ids)> OpenAsync(bool analysed = true)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, 3));
        window.Show();
        await Until(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == 3, "таблица");
        var ids = new List<long>();
        for (var i = 0; i < Mixed.Length; i++)
        {
            var path = Path.Combine(_dir, $"{i}.wav");
            WriteWav(path, 30);
            ids.AddRange(await window.ImportDroppedAsync([path]));
        }
        long pid = 0;
        await window.ChangeAsync(r =>
        {
            if (analysed) for (var i = 0; i < ids.Count; i++) r.SaveAnalysis(ids[i], new AnalysisValues(Mixed[i], "Am", 0, 0, 30, -9, 0.9, Mixed[i], null));
            pid = r.CreatePlaylist("Свадьба");
            r.AppendToPlaylist(pid, ids);
        });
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

    private static async Task<CompactPlaylistPanel> MediumAsync(MainWindow window, long pid)
    {
        window.ShowCompact(CompactMode.Medium);
        Dispatcher.UIThread.RunJobs();
        var panel = window.CompactWindow!.Panel!;
        await Until(() => !panel.IsLoading, "панель");
        panel.Select(panel.Options.First(o => o.PlaylistId == pid));
        await Until(() => !panel.IsLoading && panel.VisibleRows.Count == Mixed.Length, "плейлист в панели");
        return panel;
    }

    private static Task<List<long>> Order(MainWindow w, long pid) => w.Library!.Run(r => r.PlaylistOwnTrackIds(pid).ToList());
    private static List<long> Shown(CompactPlaylistPanel panel) => panel.VisibleRows.Select(r => r.Track.Id).ToList();
    private static List<long> Queue(MainWindow w) => w.Player!.QueueTracks.Select(t => t.Id).ToList();

    private static MenuItem Item(ItemsControl menu, string header) => menu.Items.OfType<MenuItem>().Single(i => i.Header as string == header);
    private static bool Has(ItemsControl menu, string header) => menu.Items.OfType<MenuItem>().Any(i => i.Header as string == header);
    private static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    /// <summary>Случай тестера: плейлист не играет, средний плеер, «Выстроить» — порядок меняется на глазах, и его можно вернуть.</summary>
    [AvaloniaFact]
    public async Task PlaylistIsArrangedInTheMediumPlayerAndCanBeRestored()
    {
        var (window, pid, ids) = await OpenAsync();
        var panel = await MediumAsync(window, pid);
        var menu = new ContextMenu();
        panel.BuildPlaylistItems(menu, pid);
        Assert.False(Has(menu, "Вернуть прежний порядок"));
        Click(Item(menu, "Выстроить плейлист для сведения"));
        await Until(() => !Shown(panel).SequenceEqual(ids), "порядок в панели изменился");
        await Until(() => panel.SummaryText.Contains("выстроен для сведения"), "итог словами в среднем плеере");
        var arranged = await Order(window, pid);
        Assert.Equal(arranged, Shown(panel));
        Assert.Equal(ids.Order(), arranged.Order());
        // Близкие темпы — рядом: группа перескакивает один раз, а не на каждом треке.
        var tempo = arranged.Select(id => Mixed[ids.IndexOf(id)]).ToList();
        Assert.Equal(1, tempo.Zip(tempo.Skip(1)).Count(p => Math.Abs(p.First - p.Second) > 20));

        Assert.Contains("уже подходит", await window.ArrangePlaylistAsync(pid));
        panel.BuildPlaylistItems(menu, pid);
        Click(Item(menu, "Вернуть прежний порядок"));
        await Until(() => Shown(panel).SequenceEqual(ids), "прежний порядок");
        Assert.Equal(ids, await Order(window, pid));
        window.CompactWindow!.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task PlayingPlaylistKeepsWhatWasPlayedAndTheQueueFollows()
    {
        var (window, pid, ids) = await OpenAsync();
        var panel = await MediumAsync(window, pid);
        panel.Play(panel.VisibleRows[1]);
        await Until(() => window.CurrentTrack?.Id == ids[1], "играет второй");
        Assert.Contains("выстроен для сведения", await window.ArrangePlaylistAsync(pid));
        var arranged = await Order(window, pid);
        Assert.Equal(ids.Take(2), arranged.Take(2));
        Assert.NotEqual(ids, arranged);
        await Until(() => Queue(window).SequenceEqual(arranged), "очередь пошла за плейлистом");
        Assert.Equal(ids[1], window.CurrentTrack!.Id);
        window.Player!.Stop();
        window.CompactWindow!.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task SettingsOfferTheOpenPlaylistAndAnswerInWords()
    {
        var (window, pid, ids) = await OpenAsync(analysed: false);
        await MediumAsync(window, pid);
        var settings = window.CreateAutomixPanel();
        var host = new Window { Content = settings };
        host.Show();
        Dispatcher.UIThread.RunJobs();
        Button Named(string text) => settings.GetLogicalDescendants().OfType<Button>().Single(b => b.Content as string == text);
        bool Says(string text) => settings.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.IsVisible && t.Text?.Contains(text) == true);

        // Очередь пуста: раньше кнопка была серой или молчала.
        Named("Выстроить очередь для сведения").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => Says("выстраивать нечего"), "почему очередь не выстроена");
        var button = Named("Выстроить «Свадьба»");
        Assert.True(button.IsVisible);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => Says("Сначала проанализируйте"), "без анализа выстраивать не по чему");
        Assert.Equal(ids, await Order(window, pid));
        host.Close();
        window.CompactWindow!.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task ArrangingTheQueueAnswersWhyNothingChanged()
    {
        var (window, _, ids) = await OpenAsync();
        var player = window.Player!;
        player.PlayList(ids.Select(id => window.AllTracks.First(t => t.Id == id)).ToList(), 0);
        await Until(() => window.CurrentTrack?.Id == ids[0], "играет");
        player.Shuffle = true;
        Assert.Equal(ArrangeOutcome.Shuffled, (await player.ArrangeQueueForMixAsync()).Outcome);
        player.Shuffle = false;
        Assert.Equal(ArrangeOutcome.Arranged, (await player.ArrangeQueueForMixAsync()).Outcome);
        Assert.Equal(ids[0], Queue(window)[0]);
        Assert.Equal(ArrangeOutcome.AlreadyBest, (await player.ArrangeQueueForMixAsync()).Outcome);
        player.Stop();
        window.Close();
    }

    /// <summary>Состав или порядок изменили во время расчёта — чужая правка не затирается.</summary>
    [AvaloniaFact]
    public async Task OrderIsNotWrittenOverAnotherEdit()
    {
        var (window, pid, ids) = await OpenAsync();
        var entries = (await window.RowsForPanelAsync(new TrackSource.Playlist(pid))).Select(r => r.EntryId!.Value).ToList();
        var reversed = entries.AsEnumerable().Reverse().ToList();
        Assert.False(await window.Library!.Run(r => r.SetPlaylistOrder(pid, reversed, reversed)));
        Assert.False(await window.Library!.Run(r => r.SetPlaylistOrder(pid, reversed.Take(4).ToList())));
        Assert.Equal(ids, await Order(window, pid));
        Assert.True(await window.Library!.Run(r => r.SetPlaylistOrder(pid, reversed, entries)));
        Assert.Equal(ids.AsEnumerable().Reverse(), await Order(window, pid));
        window.Close();
    }

    [AvaloniaFact]
    public async Task FadeSettingsAreKeptAndButtonIsQuietWithoutMusic()
    {
        var (window, _, _) = await OpenAsync();
        var player = window.Player!;
        player.FadeSeconds = 10;
        player.FadeSeconds = 7; // такой длины нет
        player.FadeKind = FadeKind.Echo;
        Assert.Equal(10, player.FadeSeconds);
        Assert.Equal("10", await window.Library!.Run(r => r.Setting("win.fadeSeconds")));
        Assert.Equal("Echo", await window.Library!.Run(r => r.Setting("win.fadeKind")));
        window.FadeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(player.IsFading);
        Assert.False(window.FadeButton.IsChecked);
        var menu = new ContextMenu();
        window.BuildFadeMenu(menu);
        Assert.Equal(["10 с", "Эхом"], menu.Items.OfType<MenuItem>().Where(i => i.IsChecked).Select(i => (string)i.Header!));
        window.Close();
    }

    /// <summary>Со звуком: фейд доходит до тишины и останавливает на том же треке; повторное нажатие возвращает звук; следующий включается громко.</summary>
    [AvaloniaFact]
    public async Task StopAfterTrackFadeStopsOnTheSameTrackAndCanBeCancelled()
    {
        var (window, _, ids) = await OpenAsync();
        var player = window.Player!;
        player.Volume = 0.05f;
        player.FadeSeconds = 2;
        player.PlayList(ids.Select(id => window.AllTracks.First(t => t.Id == id)).ToList(), 0);
        await Until(() => window.CurrentTrack?.Id == ids[0], "трек включён");
        MainWindowTests.SkipWithoutSound(window, player);
        await Until(() => player.Position.TotalSeconds > 0.3, "звучит");

        player.ToggleFade();
        Assert.True(player.IsFading);
        Assert.True(window.FadeButton.IsChecked);
        player.ToggleFade();
        Assert.False(player.IsFading);
        Assert.False(window.FadeButton.IsChecked);
        Assert.True(player.IsPlaying);

        player.ToggleFade();
        player.TogglePlayPause();
        player.TogglePlayPause(); // пауза и снова «играть» — фейд забыт
        await Until(() => player.IsPlaying && !player.IsFading, "после паузы играет как обычно");

        player.ToggleFade();
        player.Next();
        await Until(() => window.CurrentTrack?.Id == ids[1] && player.IsPlaying, "следующий");
        Assert.False(player.IsFading);

        var watch = Stopwatch.StartNew();
        player.ToggleFade();
        await Until(() => !player.IsPlaying, "фейд остановил", 10);
        Assert.InRange(watch.Elapsed.TotalSeconds, 1.5, 6);
        Assert.Equal(1, player.QueueIndex);
        Assert.False(player.IsFading);
        window.Close();
    }
}

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using static Donskikh.App.Tests.TesterFeedback0191Tests;

namespace Donskikh.App.Tests;

/// <summary>«Переместить в Корзину…» в окне: меню, подтверждение, играющий файл. Корзина — подмена (временная папка).</summary>
public sealed class TrashWindowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-trashwin-").FullName;
    private readonly FakeTrash _trash;

    public TrashWindowTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "Trash");
        _trash = new FakeTrash(Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeTrash(string bin) : ITrash
    {
        public readonly List<string> Moved = [];
        public readonly HashSet<string> Busy = [];
        /// <summary>Открыт ли файл плеером в минуту переноса (на Windows такой файл не ушёл бы).</summary>
        public Func<string, bool>? IsHeld;
        public Action? Moving;
        public (TrashReason Reason, string? Detail)? Check(string path) => null;

        public TrashMove Move(string path, FileIdentity expected, Func<TrashObstacle?> last)
        {
            var name = Path.GetFileName(path);
            if (last() is { } kept) return new TrashMove(false, Reason: kept.Reason, Detail: kept.Detail);
            if (FileIdentity.Read(path) != expected) return new TrashMove(false, Reason: TrashReason.Changed);
            if (Busy.Contains(name) || IsHeld?.Invoke(path) == true) return new TrashMove(false, Reason: TrashReason.Busy);
            Moving?.Invoke();
            File.Move(path, Path.Combine(bin, name));
            Moved.Add(name);
            return new TrashMove(true, Path.Combine(bin, name));
        }
    }

    private async Task<MainWindow> OpenAsync(int count)
    {
        var music = Directory.CreateDirectory(Path.Combine(_dir, "Музыка")).FullName;
        for (var i = 1; i <= count; i++) WriteTone(Path.Combine(music, $"{i}.wav"), 200 * i, 10);
        var window = new MainWindow(new StartupOptions(music, false, null)) { Trash = _trash };
        window.Show();
        await WaitUntil(() => window.Library != null && window.VisibleRows.Count == count, "треки");
        window.Player!.Volume = 0;
        return window;
    }

    private static IReadOnlyList<Track> Tracks(MainWindow window, params string[] names) =>
        names.Select(n => window.VisibleRows.Single(r => Path.GetFileName(r.Track.FilePath) == n).Track).ToList();

    private static async Task<MessageWindow> DialogAsync(MainWindow window)
    {
        await WaitUntil(() => window.OwnedWindows.OfType<MessageWindow>().Any(), "окно");
        return window.OwnedWindows.OfType<MessageWindow>().Single();
    }

    private static Button ButtonOf(Window dialog, string text) => dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == L.T(text));
    private static string TextOf(Window dialog) => dialog.GetVisualDescendants().OfType<TextBlock>().First().Text!;
    private static void Press(Window dialog, string text) => ButtonOf(dialog, text).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task EnterInTheConfirmationCancels()
    {
        var window = await OpenAsync(2);
        var work = window.MoveToTrashAsync(Tracks(window, "1.wav", "2.wav"));
        var dialog = await DialogAsync(window);
        Assert.Contains("1.wav\n2.wav", TextOf(dialog));
        Assert.True(ButtonOf(dialog, "Отмена").IsDefault && ButtonOf(dialog, "Отмена").IsCancel);
        Assert.False(ButtonOf(dialog, "Переместить в Корзину").IsDefault);
        dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await work;
        Assert.Empty(_trash.Moved);
        Assert.Equal(2, window.VisibleRows.Count);
        window.Close();
    }

    /// <summary>Играющий файл и открытый заранее следующий: плеер отпускает оба и переходит к треку, который остаётся.</summary>
    [AvaloniaFact]
    public async Task PlayingTrackIsReleasedAndMusicGoesOn()
    {
        var window = await OpenAsync(4);
        var player = window.Player!;
        window.PlayFromList(Tracks(window, "1.wav")[0]);
        await WaitUntil(() => player.IsPlaying, "игра");
        MainWindowTests.SkipWithoutSound(window, player);
        _trash.IsHeld = path => Dispatcher.UIThread.Invoke(() => player.IsLoaded && player.CurrentTrack?.FilePath == path);
        var work = window.MoveToTrashAsync(Tracks(window, "1.wav", "2.wav"));
        Press(await DialogAsync(window), "Переместить в Корзину");
        await work;
        Assert.Equal(["2.wav", "1.wav"], _trash.Moved); // играющий — последним
        await WaitUntil(() => player.IsPlaying && Path.GetFileName(player.CurrentTrack!.FilePath) == "3.wav", "играет третий");
        Assert.Equal(["3.wav", "4.wav"], player.QueueTracks.Select(t => Path.GetFileName(t.FilePath)));
        Assert.Equal(2, window.VisibleRows.Count);
        Assert.Empty(window.OwnedWindows);
        window.Close();
    }

    /// <summary>Плеер закрывают посреди переноса: запись ушедшего файла удаляется, остальные файлы остаются, окно закрывается само.</summary>
    [AvaloniaFact]
    public async Task ClosingWhileMovingFinishesTheCurrentFileFirst()
    {
        var window = await OpenAsync(3);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        _trash.Moving = () => { _trash.Moving = null; Dispatcher.UIThread.Invoke(window.Close); };
        var work = window.MoveToTrashAsync(Tracks(window, "1.wav", "2.wav", "3.wav"));
        Press(await DialogAsync(window), "Переместить в Корзину");
        await work;
        await WaitUntil(() => closed, "окно закрылось");
        Assert.Equal(["1.wav"], _trash.Moved);
        using var db = new Donskikh.Core.Database.LibraryDatabase(Donskikh.Core.Database.LibraryDatabase.DefaultPath());
        Assert.Equal(["2.wav", "3.wav"], new Donskikh.Core.Database.LibraryRepository(db).AllTracks().Select(t => Path.GetFileName(t.FilePath)).Order());
    }

    /// <summary>
    /// Выключение Windows (W10 №3): окно просит закончить и ждёт, не отпуская свой поток. Играющий файл отпускается в нём
    /// же — перенос не должен ждать окно, а окно — перенос.
    /// </summary>
    [AvaloniaFact]
    public async Task StopIsFinishedWhileTheWindowWaits()
    {
        var window = await OpenAsync(3);
        IReadOnlyList<string>? left = null;
        _trash.Moving = () =>
        {
            _trash.Moving = null;
            using var stopped = new ManualResetEventSlim();
            Dispatcher.UIThread.Post(() =>
            {
                window.StopTrashSoon();
                stopped.Set();
                left = CriticalWork.WaitAll(TimeSpan.FromSeconds(60));
            });
            stopped.Wait();
        };
        var work = window.MoveToTrashAsync(Tracks(window, "1.wav", "2.wav", "3.wav"));
        Press(await DialogAsync(window), "Переместить в Корзину");
        await WaitUntil(() => window.OwnedWindows.OfType<MessageWindow>().Any(d => d.Title == L.T("Не все файлы перемещены в Корзину")), "итог");
        Assert.NotNull(left);
        Assert.DoesNotContain("перенос в Корзину", left);
        Press(window.OwnedWindows.OfType<MessageWindow>().Single(), "Закрыть");
        await work;
        Assert.Equal(["1.wav"], _trash.Moved);
        Assert.Equal(2, window.VisibleRows.Count);
        window.Close();
    }

    /// <summary>Прошлый запуск оборвался между файлом и базой: запись остаётся с метками и отмечена «нет файла» (её удаляет только человек).</summary>
    [AvaloniaFact]
    public async Task InterruptedMoveIsFinishedWhenTheLibraryOpens()
    {
        var window = await OpenAsync(2);
        var track = Tracks(window, "1.wav")[0];
        await window.Library!.Run(r => r.BeginTrash(TrackTrash.Plan([track], [TrashRow.Of(track)]).Items.Single()));
        File.Delete(track.FilePath);
        window.Close();
        window = new MainWindow(new StartupOptions(null, false, null)) { Trash = _trash };
        window.Show();
        await WaitUntil(() => window.Library != null && window.VisibleRows.Count > 0, "медиатека");
        Assert.Equal(["1.wav"], window.VisibleRows.Where(r => r.Track.IsMissing).Select(r => Path.GetFileName(r.Track.FilePath)));
        Assert.Equal(2, window.VisibleRows.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task RefusedPlayingFileGoesOnFromTheSamePlace()
    {
        var window = await OpenAsync(2);
        var player = window.Player!;
        window.PlayFromList(Tracks(window, "1.wav")[0]);
        await WaitUntil(() => player.IsPlaying, "игра");
        MainWindowTests.SkipWithoutSound(window, player);
        player.Seek(0.4);
        await WaitUntil(() => player.Position.TotalSeconds > 3.5, "перемотка");
        _trash.Busy.Add("1.wav");
        var work = window.MoveToTrashAsync(Tracks(window, "1.wav"));
        Press(await DialogAsync(window), "Переместить в Корзину");
        await WaitUntil(() => window.OwnedWindows.OfType<MessageWindow>().Any(d => d.Title == L.T("Файлы не перемещены в Корзину")), "итог");
        var report = window.OwnedWindows.OfType<MessageWindow>().Single();
        Assert.Contains("файл открыт в другой программе", TextOf(report));
        Assert.True(player.IsPlaying);
        Assert.True(player.Position.TotalSeconds > 3.5, $"{player.Position}");
        Press(report, "Закрыть");
        await work;
        Assert.Equal(2, window.VisibleRows.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task LastTrackLeavesAnEmptyPlayer()
    {
        var window = await OpenAsync(1);
        var player = window.Player!;
        window.PlayFromList(Tracks(window, "1.wav")[0]);
        await WaitUntil(() => player.IsPlaying, "игра");
        var work = window.MoveToTrashAsync(Tracks(window, "1.wav"));
        Press(await DialogAsync(window), "Переместить в Корзину");
        await work;
        Assert.Null(player.CurrentTrack);
        Assert.False(player.IsPlaying || player.IsLoaded);
        Assert.Empty(player.QueueTracks);
        player.TogglePlayPause();
        window.Close();
    }

    /// <summary>Решение автора: никаких сочетаний — только пункты меню.</summary>
    [AvaloniaFact]
    public async Task OnlyMenusOfferTheTrash()
    {
        var window = await OpenAsync(2);
        var command = window.MenuCommands["trash"];
        Assert.Null(command.Gesture);
        Assert.Null(command.Extra);
        var edit = window.MenuBar!.Items.OfType<MenuItem>().Single(i => i.Header as string == "_" + L.T("Правка"));
        Assert.Contains(edit.Items.OfType<MenuItem>(), i => i.Header as string == L.T("Переместить в Корзину…"));

        var grid = window.FindControl<DataGrid>("TrackGrid")!;
        grid.SelectedItem = window.VisibleRows[0];
        grid.Focus();
        Dispatcher.UIThread.RunJobs();
        foreach (var modifiers in new[] { RawInputModifiers.Control, RawInputModifiers.Shift, RawInputModifiers.Control | RawInputModifiers.Shift })
        {
            window.KeyPress(Key.Delete, modifiers, PhysicalKey.Delete, null);
            window.KeyPress(Key.Back, modifiers, PhysicalKey.Backspace, null);
            Dispatcher.UIThread.RunJobs();
        }
        await Task.Delay(200);
        Assert.Empty(window.OwnedWindows);
        Assert.Empty(_trash.Moved);
        window.KeyPress(Key.Delete, RawInputModifiers.Alt, PhysicalKey.Delete, null); // ⌥⌫ на Mac: из медиатеки, с вопросом
        var removal = await DialogAsync(window);
        Assert.NotEqual(L.T("Переместить в Корзину"), removal.Title);
        Press(removal, "Отмена");
        await Task.Delay(50);
        Assert.Equal(2, window.VisibleRows.Count);
        command.Run();
        var dialog = await DialogAsync(window);
        Assert.Equal(L.T("Переместить в Корзину"), dialog.Title);
        Press(dialog, "Отмена");
        window.Close();
    }
}

using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.DJ;

namespace Donskikh.App.Tests;

/// <summary>«Файл → Синхронизировать → Traktor»: выбор источника, запоминание, повтор, недописанный файл.</summary>
public sealed class TraktorSyncWindowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-traktor-ui-").FullName;
    private readonly Func<string?> _documents = MainWindow.TraktorDocuments;

    public TraktorSyncWindowTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "TraktorTest");
        MainWindow.TraktorDocuments = () => Path.Combine(_dir, "Документы");
    }

    public void Dispose()
    {
        MainWindow.TraktorDocuments = _documents;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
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

    /// <summary>Нажать в открытом окне кнопку с этой подписью; возвращает текст окна.</summary>
    private static async Task<string> AnswerAsync<T>(Window owner, string button) where T : Window
    {
        await WaitUntil(() => owner.OwnedWindows.OfType<T>().Any(), $"окно {typeof(T).Name}");
        var dialog = owner.OwnedWindows.OfType<T>().Single();
        var text = string.Join("\n", dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        dialog.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => !owner.OwnedWindows.OfType<T>().Any(), "окно закрыто");
        return text;
    }

    private static string Nml(string name, IEnumerable<string> files)
    {
        static string Key(string path) => "Macintosh HD" + string.Concat(path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => "/:" + System.Security.SecurityElement.Escape(p.Replace(":", "//"))));
        return $"""<NML VERSION="20"><COLLECTION ENTRIES="0"></COLLECTION><PLAYLISTS><NODE TYPE="FOLDER" NAME="$ROOT"><SUBNODES><NODE TYPE="PLAYLIST" NAME="{name}"><PLAYLIST UUID="u">""" +
               string.Concat(files.Select(f => $"<ENTRY><PRIMARYKEY TYPE=\"TRACK\" KEY=\"{Key(f)}\"/></ENTRY>")) + "</PLAYLIST></NODE></SUBNODES></NODE></PLAYLISTS></NML>";
    }

    [AvaloniaFact]
    public async Task FoundLibraryIsSyncedRememberedAndRepeated()
    {
        var window = new MainWindow(new StartupOptions(null, false, null, 5));
        window.Show();
        await WaitUntil(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == 5, "5 строк");
        var tracks = window.VisibleRows.Select(r => r.Track).Take(2).ToList();
        var ni = Path.Combine(_dir, "Документы", "Native Instruments");
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(ni, "Traktor 4.1.0")).FullName, "collection.nml");
        File.WriteAllText(file, Nml("Сет", [tracks[1].FilePath, tracks[0].FilePath]));
        Task<string?> Saved() => window.Library!.Run(r => r.Setting(MainWindow.KeyTraktorSource));
        List<string> Mirror() => ((IEnumerable<SidebarNode>)window.PlaylistTree.ItemsSource!).Where(n => n.DJSource == DJLibrarySync.Source.Traktor)
            .SelectMany(n => n.Children).Select(n => n.Title).ToList();

        // Отмена ничего не делает.
        var cancelled = window.SyncTraktorAsync();
        Assert.Contains(file, await AnswerAsync<TraktorSourceWindow>(window, "Отмена"));
        await cancelled;
        Assert.Null(await Saved());

        // Найденная в «Документах» предлагается сама.
        var sync = window.SyncTraktorAsync();
        await AnswerAsync<TraktorSourceWindow>(window, "Синхронизировать");
        Assert.Contains("найдено в медиатеке: 2", await AnswerAsync<MessageWindow>(window, "OK"));
        await sync;
        Assert.Equal(["Сет"], Mirror());
        Assert.Equal(ni, await Saved());

        // «Синхронизировать снова» — без вопроса; переименованный в Traktor переименовывается.
        File.WriteAllText(file, Nml("Пятница", [tracks[0].FilePath]));
        sync = window.SyncTraktorAsync(again: true);
        await AnswerAsync<MessageWindow>(window, "OK");
        await sync;
        Assert.Equal(["Пятница"], Mirror());

        // Недописанный файл: понятная ошибка, зеркало и выбор папки целы.
        File.WriteAllText(file, Nml("Пятница", [])[..^40]);
        sync = window.SyncTraktorAsync(again: true);
        Assert.Contains("Закройте Traktor", await AnswerAsync<MessageWindow>(window, "OK"));
        await sync;
        Assert.Equal(["Пятница"], Mirror());
        Assert.Equal(ni, await Saved());

        // Чужой файл прежний выбор не заменяет.
        var alien = Path.Combine(_dir, "чужой.nml");
        File.WriteAllText(alien, "<x/>");
        sync = window.SyncTraktorFromAsync(alien);
        Assert.Contains("нет библиотеки Traktor", await AnswerAsync<MessageWindow>(window, "OK"));
        await sync;
        Assert.Equal(ni, await Saved());
        window.Close();
    }

    /// <summary>W10 №13: сбой последней записи (владелец зеркала) — в медиатеке ничего не изменилось, повтор заводит один набор.</summary>
    [AvaloniaFact]
    public async Task FailedSyncLeavesLibraryUntouched()
    {
        var window = new MainWindow(new StartupOptions(null, false, null, 5));
        window.Show();
        await WaitUntil(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == 5, "5 строк");
        var file = Path.Combine(_dir, "collection.nml");
        File.WriteAllText(file, Nml("Сет", [window.VisibleRows[0].Track.FilePath]));
        Task<List<string>> Names() => window.Library!.Run(r => r.Playlists().Select(p => p.Name).ToList());
        var before = await Names();
        await window.Library!.Run(r => r.Database.Execute("CREATE TRIGGER fail BEFORE INSERT ON settings WHEN NEW.key = 'win.djsync.traktor.owned' BEGIN SELECT RAISE(ABORT, 'сбой записи'); END"));
        var sync = window.SyncTraktorFromAsync(file);
        Assert.Contains("сбой записи", await AnswerAsync<MessageWindow>(window, "OK"));
        await sync;
        Assert.Equal(before, await Names());

        await window.Library!.Run(r => r.Database.Execute("DROP TRIGGER fail"));
        sync = window.SyncTraktorFromAsync(file);
        await AnswerAsync<MessageWindow>(window, "OK");
        await sync;
        Assert.Equal([.. before, "Traktor", "Сет"], await Names());
        window.Close();
    }

    /// <summary>Окно закрыли, пока синхронизация ждала медиатеку: она отменяется и ничего не записывает.</summary>
    [AvaloniaFact]
    public async Task ClosingWindowCancelsSync()
    {
        var window = new MainWindow(new StartupOptions(null, false, null, 5));
        window.Show();
        await WaitUntil(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == 5, "5 строк");
        var path = window.Library!.Path;
        var file = Path.Combine(_dir, "collection.nml");
        File.WriteAllText(file, Nml("Сет", [window.VisibleRows[0].Track.FilePath]));
        using var held = new ManualResetEventSlim();
        // Медиатека занята, пока окно не начнёт закрываться.
        var busy = window.Library.Run(_ => { held.Set(); SpinWait.SpinUntil(() => window.IsShuttingDown); });
        held.Wait();
        var sync = window.SyncTraktorFromAsync(file);
        window.Close();
        await busy;
        await sync.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken); // без отмены — навсегда в очереди закрытой медиатеки
        using var db = new Donskikh.Core.Database.LibraryDatabase(path);
        Assert.DoesNotContain(new Donskikh.Core.Database.LibraryRepository(db).Playlists(), p => p.Name is "Traktor" or "Сет");
    }

    /// <summary>Ничего не найдено — предлагается выбрать папку или файл, кнопки «Синхронизировать» нет.</summary>
    [AvaloniaFact]
    public void WindowWithoutLibraryOffersOnlyChoosing()
    {
        var window = new TraktorSourceWindow(null);
        window.Show();
        Assert.Equal([TraktorSourceWindow.Choice.Cancel, TraktorSourceWindow.Choice.File, TraktorSourceWindow.Choice.Folder],
            window.GetVisualDescendants().OfType<Button>().Select(b => (TraktorSourceWindow.Choice)b.Tag!));
        window.Close();
    }
}

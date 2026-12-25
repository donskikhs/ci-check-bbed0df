using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Database;
using static Donskikh.App.Tests.TesterFeedback0191Tests;

namespace Donskikh.App.Tests;

/// <summary>Выход дожидается важной работы и честно пишет, чего не дождался (W10 №6).</summary>
public sealed class ExitBarrierTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-exit-").FullName;
    private readonly (TimeSpan, TimeSpan) _patience = (MainWindow.ExitPatience, MainWindow.SessionPatience);

    public ExitBarrierTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "Exit");
    }

    public void Dispose()
    {
        (MainWindow.ExitPatience, MainWindow.SessionPatience) = _patience;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task<MainWindow> OpenAsync()
    {
        var window = new MainWindow(new StartupOptions(null, false, null));
        window.Show();
        await WaitUntil(() => window.Library != null && window.Player != null, "медиатека");
        return window;
    }

    /// <summary>Работа посреди закрытия просит поток окна (как перенос в Корзину) и базу — оба ей отвечают, выход ждёт её.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)] // выключение Windows: путь мимо вопроса и крестика
    public async Task ClosingWaitsForCriticalWorkThatNeedsTheWindowAndTheLibrary(bool session)
    {
        var window = await OpenAsync();
        var library = window.Library!;
        var token = CriticalWork.Begin("проверка");
        var closing = new TaskCompletionSource();
        var work = Task.Run(async () =>
        {
            using (token)
            {
                await closing.Task;
                await Dispatcher.UIThread.InvokeAsync(() => { });
                await library.Run(r => r.SetSetting("exit.test", "записано"));
            }
        }, TestContext.Current.CancellationToken);
        closing.SetResult();
        if (session) window.EndForSession("проверка"); else window.Close();
        Assert.True(work.IsCompletedSuccessfully);
        Assert.Empty(window.Unfinished!);
        using var db = new LibraryDatabase(LibraryDatabase.DefaultPath());
        Assert.Equal("записано", new LibraryRepository(db).Setting("exit.test"));
    }

    [AvaloniaFact]
    public async Task ExpiredPatienceIsReportedAndNotCalledClosed()
    {
        var log = Path.Combine(_dir, "exit.log");
        var window = await OpenAsync();
        MainWindow.ExitPatience = TimeSpan.FromMilliseconds(200);
        (var previous, AppLog.FilePath) = (AppLog.FilePath, log);
        using (CriticalWork.Begin("медленный перенос"))
        {
            window.Close();
            Assert.Equal(["медленный перенос"], window.Unfinished);
        }
        AppLog.FilePath = previous;
        var text = File.ReadAllText(log);
        Assert.Contains("не закончено — медленный перенос", text);
        Assert.DoesNotContain("Выход: звук и медиатека закрыты", text);
    }

    [Fact]
    public void WaitAllReturnsAsSoonAsTheWorkEnds()
    {
        var first = CriticalWork.Begin("а");
        Assert.Contains("а", CriticalWork.WaitAll(TimeSpan.Zero));
        _ = Task.Run(first.Dispose, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("а", CriticalWork.WaitAll(TimeSpan.FromSeconds(30)));
    }

    /// <summary>Работа с уже закрытой медиатекой отменяется, а не ждёт вечно (W10 №13).</summary>
    [Fact]
    public async Task ClosedLibraryCancelsNewWork()
    {
        var library = new LibraryService(Path.Combine(_dir, "closed.sqlite"));
        library.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => library.Run(r => r.Setting("x")).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }
}

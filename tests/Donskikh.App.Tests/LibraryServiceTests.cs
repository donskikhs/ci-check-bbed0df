namespace Donskikh.App.Tests;

/// <summary>
/// Аудит 08.12: при закрытии (выключение Windows) запись очереди стояла за долгой работой с базой, а синхронное
/// ожидание закрытия её обгоняло — база закрывалась, очередь терялась.
/// </summary>
public sealed class LibraryServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-libsvc-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task PendingWritesFinishBeforeClose()
    {
        var path = Path.Combine(_dir, "library.sqlite");
        var service = new LibraryService(path);
        using var started = new ManualResetEventSlim();
        var busy = service.Run(_ => { started.Set(); Thread.Sleep(400); }); // долгая работа держит базу
        started.Wait(TestContext.Current.CancellationToken);
        var write = service.Run(r => r.SetSetting("test.queue", "сохранено"));  // запись очереди ждёт своей очереди
        Assert.True(service.Close(5000), "медиатека закрылась после всех записей");
        await busy;
        await write;
        using var reopened = new LibraryService(path);
        Assert.Equal("сохранено", await reopened.Run(r => r.Setting("test.queue")));
    }
}

/// <summary>Аудит 08.12: запись журнала Windows о сбое — без имени компьютера и пользователя, пути скрываются в отчёте.</summary>
public sealed class CrashInfoTests
{
    [Fact]
    public void CrashRecordHidesComputerUserAndPaths()
    {
        var record = "Event[0]:\n  Computer: SERGEY-PC\n  User: N/A\n  Description:\nFaulting application path: E:\\Private Folder\\Secret Album\\app.exe\nReport Id: 1";
        var compact = CrashInfo.Compact(record);
        Assert.DoesNotContain("SERGEY-PC", compact);
        Assert.DoesNotContain("User:", compact);
        Assert.DoesNotContain("Secret", Donskikh.Core.DiagnosticReport.Redact(compact, "/home/x", "x"));
    }
}

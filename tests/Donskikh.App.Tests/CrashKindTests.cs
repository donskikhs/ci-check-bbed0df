namespace Donskikh.App.Tests;

/// <summary>W6 (14.12): записи журнала событий Windows — обезличенные, в виде вывода wevtutil /f:text.</summary>
public sealed class CrashKindTests
{
    private const string Exe = "DONSKIKH Media Player";

    private static string Wer(string eventName, string app) => $"""
        Event[0]
          Log Name: Application
          Source: Windows Error Reporting
          Event ID: 1001
          Description:
        Fault bucket , type 0
        Event Name: {eventName}
        Response: Not available
        Problem signature:
        P1: {app}
        P2: 0.19.1.0
        """;

    [Fact]
    public void LeakWarningOfTestRunnerIsNotPlayerCrash()
    {
        Assert.Null(CrashInfo.Kind(Wer("RADAR_PRE_LEAK_64", "Donskikh.App.Tests.exe"), Exe));
        Assert.Null(CrashInfo.Kind(Wer("APPCRASH", "Donskikh.App.Tests.exe"), Exe)); // сбой чужого процесса
        Assert.Null(CrashInfo.Kind(Wer("RADAR_PRE_LEAK_64", "DONSKIKH Media Player.exe"), Exe)); // предупреждение, не сбой
    }

    [Fact]
    public void PlayerCrashAndHangAreRecognised()
    {
        Assert.Equal("сбой", CrashInfo.Kind(Wer("APPCRASH", "DONSKIKH Media Player.exe"), Exe));
        Assert.Equal("сбой", CrashInfo.Kind(Wer("CLR20r3", "DONSKIKH Media Player.exe"), Exe));
        Assert.Equal("зависание", CrashInfo.Kind(Wer("AppHangB1", "DONSKIKH Media Player.exe"), Exe));
        const string appError = """
            Event[1]
              Source: Application Error
              Description:
            Faulting application name: DONSKIKH Media Player.exe, version: 0.19.1.0, time stamp: 0x0
            Faulting module name: coreclr.dll
            """;
        Assert.Equal("сбой", CrashInfo.Kind(appError, Exe));
        const string runtime = """
            Event[2]
              Source: .NET Runtime
              Description:
            Application: DONSKIKH Media Player.exe
            CoreCLR Version: 10.0.0
            Description: The process was terminated due to an unhandled exception.
            """;
        Assert.Equal("сбой", CrashInfo.Kind(runtime, Exe));
    }

    [Fact]
    public void RecordThatOnlyMentionsNameIsIgnored()
    {
        const string other = """
            Event[3]
              Source: Application Error
              Description:
            Faulting application name: explorer.exe, version: 10.0
            Faulting module path: C:\Program Files\DONSKIKH Media Player\onnxruntime.dll
            """;
        Assert.Null(CrashInfo.Kind(other, Exe));
    }
}

/// <summary>W6 (14.12): при зависании окна в журнал — паузы сборки мусора, процессор и очередь пула, без личных данных.</summary>
public sealed class WatchdogSnapshotTests
{
    [Fact]
    public void SnapshotDescribesGcCpuAndPool()
    {
        var a = UiWatchdog.Snapshot.Take();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        var b = UiWatchdog.Snapshot.Take();
        var text = UiWatchdog.Snapshot.Describe(a, b);
        Assert.Contains("паузы сборки мусора", text);
        Assert.Contains("полных сборок 1", text);
        Assert.Contains($"ядра из {Environment.ProcessorCount}", text);
        Assert.Contains("очередь пула", text);
    }
}

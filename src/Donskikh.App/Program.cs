using System.Runtime.InteropServices;
using Avalonia;
using Donskikh.Core;

namespace Donskikh.App;

internal static class Program
{
    // До AppMain нельзя трогать Avalonia и код, которому нужен SynchronizationContext.
    [STAThread]
    public static int Main(string[] args)
    {
        var code = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        // Окно закрыто, очередь, звук и медиатека сохранены и закрыты (ExitGuard). Обычный выход ещё выгружает библиотеки
        // звуковой карты, MIDI и нейросети и может в них застрять — тогда процесс висел в фоне (отчёт 5241f0: PID 18756).
        // Выход окна не дождался (медленный диск, оболочка Windows): процесс без окна ещё немного подождёт — обрывать перенос или
        // запись в файл нельзя.
        if (CriticalWork.WaitAll(Patience) is { Count: > 0 } left) AppLog.Error($"Процесс завершается, не закончено — {string.Join(", ", left)}");
        Terminate(code);
        return code;
    }

    /// <summary>Сколько процесс без окна ждёт важную работу.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Завершить процесс сразу, без выгрузки библиотек (Windows); вызывать, когда всё сохранено и закрыто.</summary>
    internal static void Terminate(int code)
    {
        if (OperatingSystem.IsWindows()) TerminateProcess(GetCurrentProcess(), (uint)code);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);

    // Нужен и визуальному редактору, и тестам без экрана.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();
}

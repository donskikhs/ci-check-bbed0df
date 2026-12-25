using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Главное окно закрыто — процесс обязан завершиться (отчёт тестера 15.12: звук играл до «Снять задачу»). Остальные окна
/// закрываются явно; если процесс жив и через <see cref="Limit"/>, в журнал пишется, что его держит, и он завершается.
/// К этому времени очередь сохранена, звук и медиатека закрыты.
/// </summary>
internal static class ExitGuard
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public static void Finish(MainWindow window)
    {
        // В тестах без экрана и в окне ключа у второго запуска — не трогать.
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop || !ReferenceEquals(desktop.MainWindow, window)) return;
        var left = desktop.Windows.Where(w => !ReferenceEquals(w, window)).Select(w => w.GetType().Name).ToList();
        if (left.Count > 0) AppLog.Info($"Выход: закрываю оставшиеся окна — {string.Join(", ", left)}");
        Dispatcher.UIThread.Post(() =>
        {
            try { desktop.Shutdown(); }
            catch (InvalidOperationException) { } // уже завершается
        });
        new Thread(() =>
        {
            Thread.Sleep(Limit);
            if (CriticalWork.Names.Count > 0) CriticalWork.WaitAll(Program.Patience); // важную работу не обрываем
            AppLog.Error($"Выход: процесс жив через {Limit.TotalSeconds:0} с после закрытия окна (потоков {System.Diagnostics.Process.GetCurrentProcess().Threads.Count}) — завершаю принудительно");
            Program.Terminate(0);
            Environment.Exit(0);
        }) { IsBackground = true, Name = "DONSKIKH exit guard" }.Start();
    }
}

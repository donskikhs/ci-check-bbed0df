using System.Runtime.InteropServices;
using Avalonia.Threading;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Конец работы (W10 №6): окно закрыто — это ещё не «всё записано». Перенос в Корзину, метки в файлах и очередь базы
/// дописываются до конца; не успели за отведённое время — в журнале сказано, что именно, а не «закрыто».
/// </summary>
public partial class MainWindow
{
    /// <summary>Сколько ждать важную работу: при обычном выходе окна уже нет, при выключении Windows терпение системы меньше.</summary>
    internal static TimeSpan ExitPatience = TimeSpan.FromSeconds(30), SessionPatience = TimeSpan.FromSeconds(18);

    /// <summary>Чем кончился выход (для проверок): пусто — всё записано.</summary>
    internal IReadOnlyList<string>? Unfinished { get; private set; }

    private void FinishWork(Func<Task>? cueTags)
    {
        var until = DateTime.UtcNow + (_sessionEnding ? SessionPatience : ExitPatience);
        var left = new List<string>();
        var tags = cueTags == null ? Task.CompletedTask : Task.Run(cueTags);
        // Анализ и проверка качества отменены: последний результат ждём недолго — он посчитается заново.
        var background = Task.WhenAll(_analysis?.Completion ?? Task.CompletedTask, _quality?.Completion ?? Task.CompletedTask);
        Pump(() => background.IsCompleted, Earlier(until, TimeSpan.FromSeconds(3)));
        if (!Pump(() => tags.IsCompleted && CriticalWork.Names.Count == 0, until)) left.AddRange(CriticalWork.Names);
        if (!tags.IsCompleted && left.Count == 0) left.Add("метки в файлы");
        if (_library is { } library && !library.Close((int)Math.Max(1000, (until - DateTime.UtcNow).TotalMilliseconds)))
        {
            left.Add("запись в медиатеку");
            // Окна уже нет, но процесс ещё подождёт (Program.Patience) — очередь базы дописывается в стороне.
            var late = CriticalWork.Begin("запись в медиатеку");
            new Thread(() => { using (late) library.Close((int)Program.Patience.TotalMilliseconds); }) { IsBackground = true, Name = "DONSKIKH library close" }.Start();
        }
        Unfinished = left;
        if (left.Count == 0) AppLog.Info("Выход: звук и медиатека закрыты");
        else AppLog.Error($"Выход: истёк срок ожидания, не закончено — {string.Join(", ", left)}");
        if (left.Count == 0) UnblockSessionEnd(); // иначе Windows пусть ещё подождёт процесс
    }

    private static DateTime Earlier(DateTime until, TimeSpan limit) => until < DateTime.UtcNow + limit ? until : DateTime.UtcNow + limit;

    /// <summary>
    /// Ждать в потоке окна, выполняя его очередь: перенос в Корзину просит окно отпустить файл, и простое ожидание здесь
    /// остановило бы их обоих.
    /// </summary>
    private static bool Pump(Func<bool> done, DateTime until)
    {
        while (!done())
        {
            if (DateTime.UtcNow > until) return false;
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        return true;
    }

    private bool _sessionBlocked;

    /// <summary>Windows выключается посреди важной работы: она показывает причину и ждёт, а не снимает плеер через 5 с.</summary>
    private void BlockSessionEnd()
    {
        if (!OperatingSystem.IsWindows() || _sessionBlocked || CriticalWork.Names.Count == 0 && _player?.HasPendingTagWrites != true || TryGetPlatformHandle()?.Handle is not { } hwnd) return;
        _sessionBlocked = ShutdownBlockReasonCreate(hwnd, L.T("Заканчиваю перенос файлов и запись медиатеки"));
    }

    private void UnblockSessionEnd()
    {
        if (!OperatingSystem.IsWindows() || !_sessionBlocked) return;
        _sessionBlocked = false;
        if (TryGetPlatformHandle()?.Handle is { } hwnd) ShutdownBlockReasonDestroy(hwnd);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool ShutdownBlockReasonCreate(IntPtr hwnd, string reason);
    [DllImport("user32.dll")] private static extern bool ShutdownBlockReasonDestroy(IntPtr hwnd);
}

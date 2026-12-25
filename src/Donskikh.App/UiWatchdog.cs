using System.Diagnostics;
using Avalonia.Threading;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Сторож окна (как <c>MainThreadWatchdog</c> на Mac 1.1.5–1.1.7): фоновый поток раз в полсекунды проверяет,
/// отвечает ли поток окна. Не отвечает дольше 5 с — запись в журнал (и в отчёт о проблеме), по выходу из
/// зависания — его длительность. Сон компьютера зависанием не считается: если сам сторож «проспал»
/// больше 3 с, отсчёт начинается заново.
/// </summary>
public sealed class UiWatchdog : IDisposable
{
    public static readonly TimeSpan Threshold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(500), SleepGap = TimeSpan.FromSeconds(3);
    private readonly Thread _thread;
    private readonly CancellationTokenSource _cts = new();
    private long _lastPong = Stopwatch.GetTimestamp();

    public UiWatchdog()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "DONSKIKH watchdog", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>
    /// Что было с процессом, пока окно молчало: паузы сборщика мусора, загрузка процессора, очередь пула потоков.
    /// По этому видно, ждало ли окно процессор (машина занята), сборку мусора или было занято само (W6, 14.12).
    /// </summary>
    internal readonly record struct Snapshot(TimeSpan GcPause, int Gen2, TimeSpan Cpu, long PoolQueue, int PoolThreads, long At)
    {
        public static Snapshot Take()
        {
            TimeSpan cpu;
            try { using var p = Process.GetCurrentProcess(); cpu = p.TotalProcessorTime; } catch (Exception) { cpu = TimeSpan.Zero; }
            return new(GC.GetTotalPauseDuration(), GC.CollectionCount(2), cpu, ThreadPool.PendingWorkItemCount, ThreadPool.ThreadCount, Stopwatch.GetTimestamp());
        }

        /// <summary>Разница двух снимков одной строкой для журнала.</summary>
        public static string Describe(Snapshot from, Snapshot to)
        {
            var wall = Stopwatch.GetElapsedTime(from.At, to.At);
            var cores = wall.TotalMilliseconds > 0 ? (to.Cpu - from.Cpu).TotalMilliseconds / wall.TotalMilliseconds : 0;
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "за {0:0.0} с: паузы сборки мусора {1:0} мс, полных сборок {2}, процессор плеера {3:0.00} ядра из {4}, очередь пула {5}, потоков пула {6}",
                wall.TotalSeconds, (to.GcPause - from.GcPause).TotalMilliseconds, to.Gen2 - from.Gen2, cores, Environment.ProcessorCount,
                to.PoolQueue, to.PoolThreads);
        }
    }

    private void Run()
    {
        var reported = false;
        var before = Snapshot.Take();
        Snapshot? atWarn = null;
        var lastTick = Stopwatch.GetTimestamp();
        var nextNote = TimeSpan.MaxValue;
        while (!_cts.IsCancellationRequested)
        {
            Dispatcher.UIThread.Post(() => Interlocked.Exchange(ref _lastPong, Stopwatch.GetTimestamp()), DispatcherPriority.Send);
            if (_cts.Token.WaitHandle.WaitOne(Tick)) break;
            var now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(lastTick, now) > SleepGap)
            {
                // Компьютер спал (или процесс был заморожен) — это не зависание окна.
                Interlocked.Exchange(ref _lastPong, now);
                reported = false;
            }
            lastTick = now;
            NoteLowMemory();
            var silent = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastPong), now);
            if (silent > Threshold && !reported)
            {
                reported = true;
                var snap = Snapshot.Take();
                atWarn = snap;
                AppLog.Warn($"Окно не отвечает больше {Threshold.TotalSeconds:0} с — {Snapshot.Describe(before, snap)}{Memory()}{Where()}");
                nextNote = Threshold * 3;
            }
            else if (reported && silent > nextNote)
            {
                // Долгое зависание — ещё запись: окно всё на том же шаге или ушло дальше (отчёт c2255b: висело до перезагрузки).
                AppLog.Warn($"Окно всё ещё не отвечает — {silent.TotalSeconds:0} с{Where()}");
                nextNote = nextNote * 4;
            }
            else if (silent < Tick + Tick && reported)
            {
                reported = false;
                AppLog.Warn(atWarn is { } w ? $"Окно снова отвечает — {Snapshot.Describe(w, Snapshot.Take())}" : "Окно снова отвечает");
            }
            if (!reported && silent < Tick + Tick) before = Snapshot.Take(); // начало тишины — последний ответ окна
        }
    }

    private static string Memory() => MemoryState.Read() is { } m ? $"; память: {m.Describe()}" : "";

    private long _lastLowMemoryNote = long.MinValue / 2, _nextMemoryCheck;

    /// <summary>Свободной памяти почти нет — запись в журнал не чаще раза в 10 минут: по ней видно причину обрывов звука.</summary>
    private void NoteLowMemory()
    {
        var now = Environment.TickCount64;
        if (now < _nextMemoryCheck) return;
        _nextMemoryCheck = now + 30_000;
        if (now - _lastLowMemoryNote < 600_000 || MemoryState.Read() is not { } m || m.Available > 400L << 20) return;
        _lastLowMemoryNote = now;
        AppLog.Warn($"На компьютере почти нет свободной памяти: {m.Describe()}");
    }

    private static string Where() => UiSteps.Describe() is { Length: > 0 } steps ? $"; окно занято: {steps}" : "; окно не в отмеченном шаге";

    public void Dispose()
    {
        _cts.Cancel();
        _thread.Join(1000);
    }
}

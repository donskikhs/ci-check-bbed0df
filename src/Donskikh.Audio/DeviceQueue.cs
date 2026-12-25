namespace Donskikh.Audio;

/// <summary>
/// Очередь работ со звуковой картой: открыть, сменить, закрыть — по одной, в порядке команд и не в потоке окна. Карта бывает
/// отвечает секундами (W10 №11, отчёт 5241f0): окно ставит работу в очередь и идёт дальше.
/// </summary>
internal sealed class DeviceQueue
{
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private volatile bool _closed;

    /// <summary>Есть незаконченные работы.</summary>
    public bool IsBusy { get { lock (_gate) return !_tail.IsCompleted; } }

    /// <summary>Выполнить после всех прежних. Очередь закрыли раньше — <see cref="OperationCanceledException"/>.</summary>
    public Task<T> Run<T>(Func<T> work) => Add(() => _closed ? throw new OperationCanceledException() : work());

    /// <summary>Выход: ждущие работы уже не выполняются, новые не принимаются — кроме <see cref="RunAlways"/>.</summary>
    public void Close() => _closed = true;

    /// <summary>Закрыть карту: выполняется и после <see cref="Close"/>.</summary>
    public Task RunAlways(Action work) => Add(() => { work(); return true; });

    private Task<T> Add<T>(Func<T> work)
    {
        lock (_gate)
        {
            // Замок держится только на постановку: сама работа идёт в потоке пула.
            var task = _tail.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default);
            _tail = task;
            return task;
        }
    }
}

namespace Donskikh.Core;

/// <summary>
/// Вызов в драйвер (звук, MIDI), который может не вернуться: дольше <see cref="Limit"/> — строка в журнал сразу, не дожидаясь
/// конца, и ещё одна, если всё же вернулся. Без этого в журнале не было видно, что проверка карты застряла (отчёт e3e198).
/// </summary>
public sealed class SlowCall : IDisposable
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private readonly string _name;
    private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
    private readonly Timer _timer;
    private int _noted;

    private SlowCall(string name, TimeSpan limit)
    {
        _name = name;
        _timer = new Timer(_ => { Interlocked.Exchange(ref _noted, 1); AppLog.Warn($"{_name}: ответа нет больше {limit.TotalSeconds:0.#} с"); },
            null, limit, Timeout.InfiniteTimeSpan);
    }

    public static SlowCall Watch(string name, TimeSpan? limit = null) => new(name, limit ?? Limit);

    public void Dispose()
    {
        _timer.Dispose();
        if (Volatile.Read(ref _noted) == 1)
            AppLog.Info($"{_name}: ответ через {System.Diagnostics.Stopwatch.GetElapsedTime(_started).TotalSeconds:0.#} с");
    }
}

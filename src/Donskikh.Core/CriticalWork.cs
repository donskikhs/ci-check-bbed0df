namespace Donskikh.Core;

/// <summary>
/// Работа, которую нельзя оборвать завершением процесса: перенос в Корзину, запись меток в файл, запись в медиатеку. Выход ждёт её
/// (<see cref="WaitAll"/>) и честно пишет в журнал, чего не дождался (W10 №6). Из любого потока.
/// </summary>
public static class CriticalWork
{
    private static readonly object Gate = new();
    private static readonly Dictionary<long, string> Running = [];
    private static long _next;

    /// <summary>Работа началась; <c>Dispose</c> — закончилась (успешно или нет).</summary>
    public static IDisposable Begin(string name)
    {
        lock (Gate)
        {
            Running[++_next] = name;
            return new Token(_next);
        }
    }

    public static IReadOnlyList<string> Names { get { lock (Gate) return [.. Running.Values]; } }

    /// <summary>Дождаться всех работ, но не дольше <paramref name="timeout"/>. Возвращает незаконченные.</summary>
    public static IReadOnlyList<string> WaitAll(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        lock (Gate)
        {
            while (Running.Count > 0 && until - DateTime.UtcNow is { Ticks: > 0 } left) Monitor.Wait(Gate, left);
            return [.. Running.Values];
        }
    }

    private sealed class Token(long id) : IDisposable
    {
        public void Dispose()
        {
            lock (Gate) { if (Running.Remove(id)) Monitor.PulseAll(Gate); }
        }
    }
}

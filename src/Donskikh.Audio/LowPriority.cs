namespace Donskikh.Audio;

/// <summary>
/// Пониженный приоритет — только на время чужого (не .NET) кода.
/// <para>
/// Сборка мусора останавливает весь плеер и ждёт, пока каждый поток с нашим кодом дойдёт до безопасного места. Поток с
/// приоритетом ниже обычного на занятом компьютере может не получать процессор секундами — и всё это время молчит звук.
/// Замер на Windows 25.12.2026 (4 ядра заняты, анализ в двух потоках): остановки 3,7–5,9 с; отчёт e8d84a — 15 обрывов за
/// 14 минут. Поэтому у потоков с нашим кодом приоритет обычный, а внутри нейросети, которую сборка мусора не ждёт, — низкий.
/// </para>
/// </summary>
public static class LowPriority
{
    public static T Native<T>(Func<T> call)
    {
        var thread = Thread.CurrentThread;
        var own = thread.Priority;
        if (own != ThreadPriority.Normal || thread.IsThreadPoolThread) return call(); // чужой приоритет не трогаем
        thread.Priority = ThreadPriority.Lowest;
        try { return call(); }
        finally { thread.Priority = own; }
    }
}

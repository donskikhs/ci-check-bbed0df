using System.Diagnostics;

namespace Donskikh.Core;

/// <summary>
/// Что сейчас делает поток окна — для сторожа «Окно не отвечает». Стек потока окна изнутри процесса не снять, поэтому
/// опасные места (звук, карта, медиатека, системная панель) отмечают себя: <c>using (UiSteps.Enter("Пауза"))</c>.
/// Окно зависло — в журнале видно, на каком шаге и сколько он длится (отчёт c2255b, 0.19.6: по журналу не понять было,
/// чего ждало окно). Отмечаются только шаги потока окна; дёшево — без выделения памяти.
/// </summary>
public static class UiSteps
{
    private const int Depth = 16;
    private static readonly string?[] Names = new string?[Depth];
    private static readonly long[] Started = new long[Depth];
    private static int _count;
    private static int _uiThread = -1;

    /// <summary>Поток окна (вызвать из него при запуске).</summary>
    public static void BindToCurrentThread() => _uiThread = Environment.CurrentManagedThreadId;

    /// <summary>Отметить шаг; конец — <see cref="Step.Dispose"/>. Вне потока окна ничего не делает.</summary>
    public static Step Enter(string name)
    {
        if (Environment.CurrentManagedThreadId != _uiThread) return default;
        var level = _count;
        if (level < Depth)
        {
            Names[level] = name;
            Volatile.Write(ref Started[level], Stopwatch.GetTimestamp());
        }
        Volatile.Write(ref _count, level + 1);
        return new Step(level + 1);
    }

    /// <summary>Шаги, в которых сейчас поток окна, с их длительностью; пусто — ни в одном.</summary>
    public static string Describe()
    {
        var count = Math.Min(Volatile.Read(ref _count), Depth);
        if (count == 0) return "";
        var now = Stopwatch.GetTimestamp();
        var parts = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var name = Names[i];
            if (name == null) continue;
            parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} ({1:0.0} с)", name,
                Stopwatch.GetElapsedTime(Volatile.Read(ref Started[i]), now).TotalSeconds));
        }
        return string.Join(" → ", parts);
    }

    public readonly struct Step(int level) : IDisposable
    {
        public void Dispose()
        {
            if (level == 0) return;
            // Шаг закрывается — всё, что глубже, тоже (исключение могло пропустить чей-то Dispose).
            if (level - 1 < Depth) Names[level - 1] = null;
            Volatile.Write(ref _count, level - 1);
        }
    }
}

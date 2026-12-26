using System.Diagnostics;

namespace Donskikh.Audio;

/// <summary>
/// Обрывы звука, которые слышит человек, — чтобы по отчёту было видно, были ли они и почему (отчёт fdbe48: «прерывается звук»,
/// а в журнале ничего). Звуковой поток только считает; пишет сторож, раз в минуту и одной строкой.
/// </summary>
internal sealed class SoundGaps
{
    /// <summary>У карты готово 5 × 20 мс: дольше не просила — успела доиграть всё и замолчать.</summary>
    public const double LateMs = AudioOutput.PeriodMs * AudioOutput.PeriodCount;
    /// <summary>Блок длиной 20 мс должен готовиться быстрее, чем звучит.</summary>
    public const double SlowMs = 20;
    /// <summary>Дольше — это сон компьютера или оборванная карта, о них отдельные записи.</summary>
    private const double IgnoreMs = 5000;

    private long _last;
    private int _late, _slow;
    private double _longestLate, _longestSlow;

    /// <summary>Из звукового потока, после каждого блока. Без выделений памяти и записи.</summary>
    /// <param name="playing">Спрашивается только при задержке: в тишине на паузе обрыва не слышно.</param>
    public void Filled(long started, long ended, Mixing.DeckMixer playing)
    {
        var last = _last;
        _last = started;
        var wait = last == 0 ? 0 : Stopwatch.GetElapsedTime(last, started).TotalMilliseconds;
        var work = Stopwatch.GetElapsedTime(started, ended).TotalMilliseconds;
        if (wait <= LateMs && work <= SlowMs || wait > IgnoreMs || !playing.WantsToPlay) return;
        if (wait > LateMs) { _longestLate = Math.Max(_longestLate, wait); Interlocked.Increment(ref _late); }
        if (work > SlowMs) { _longestSlow = Math.Max(_longestSlow, work); Interlocked.Increment(ref _slow); }
    }

    /// <summary>Забрать накопленное; null — обрывов не было.</summary>
    /// <param name="starvedMs">Сколько звука не хватило из-за чтения файла.</param>
    public string? Take(double starvedMs)
    {
        var late = Interlocked.Exchange(ref _late, 0);
        var slow = Interlocked.Exchange(ref _slow, 0);
        var (longLate, longSlow) = (_longestLate, _longestSlow);
        _longestLate = _longestSlow = 0;
        var parts = new List<string>();
        if (late > 0) parts.Add($"карта не получала звук дольше {LateMs:0} мс — {late} раз (до {longLate:0} мс)");
        if (slow > 0) parts.Add($"звук готовился слишком долго — {slow} раз (до {longSlow:0} мс)");
        if (starvedMs >= 5) parts.Add($"файл не успевал читаться — {starvedMs:0} мс тишины");
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }
}

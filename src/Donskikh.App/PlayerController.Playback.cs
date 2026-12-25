using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Настройки «Воспроизведение» (как на Mac): «Без паузы между треками (gapless)» и «Пропускать тишину в начале и
/// в конце треков» для обычного воспроизведения.
/// </summary>
public sealed partial class PlayerController
{
    private const string KeyGapless = "win.gapless", KeySkipSilence = "win.skipSilence";
    private bool _gapless = true;

    /// <summary>
    /// Пропуск тишины по краям трека (по анализу), общий для всех дек: начало деки и пересчёт времени трека
    /// (<see cref="DeckOffset"/>) должны совпадать, поэтому значение одно на программу.
    /// </summary>
    private static volatile bool s_skipSilence;

    /// <summary>Без паузы между треками: следующий трек открывается заранее и вступает вплотную. Выключено — после конца текущего.</summary>
    public bool Gapless
    {
        get => _gapless;
        set
        {
            if (_gapless == value) return;
            _gapless = value;
            Persist(KeyGapless, value ? "1" : "0");
            PrepareNext();
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Пропускать тишину в начале и в конце треков (как на Mac): трек начинается с первого звука, на тишине в конце
    /// вступает следующий. Работает после анализа; границы, заданные вручную, главнее. Действует со следующего трека.
    /// </summary>
    public bool SkipSilence
    {
        get => s_skipSilence;
        set
        {
            if (s_skipSilence == value) return;
            s_skipSilence = value;
            Persist(KeySkipSilence, value ? "1" : "0");
            PrepareNext();
            Changed?.Invoke();
        }
    }

    private void LoadPlaybackSettings(string? gapless, string? skipSilence)
    {
        _gapless = gapless != "0";
        s_skipSilence = skipSilence == "1";
    }

    /// <summary>Начало звучания (секунды трека): граница вручную, иначе — при пропуске тишины — первый звук по анализу.</summary>
    internal static double? EffectiveStart(Track t) =>
        t.PlayStart is > 0 ? t.PlayStart : s_skipSilence ? SilenceStart(t) : null;

    /// <summary>Конец звучания (секунды трека): граница вручную, иначе — при пропуске тишины — последний звук по анализу.</summary>
    internal static double? EffectiveEnd(Track t) =>
        t.PlayEnd is > 0 ? t.PlayEnd : s_skipSilence ? SilenceEnd(t) : null;

    /// <summary>Тишина в начале длиннее 50 мс — откуда звучит трек; иначе null (обрезать нечего).</summary>
    internal static double? SilenceStart(Track t) =>
        t.CueIn is > 0.05 and var cueIn && cueIn < t.Duration - 1 ? cueIn : null;

    /// <summary>Тишина в конце длиннее 50 мс — где кончается звук; иначе null.</summary>
    internal static double? SilenceEnd(Track t) =>
        t.CueOut is > 0 and var cueOut && cueOut < t.Duration - 0.05 && cueOut > (EffectiveStartNoEnd(t) ?? 0) + 1 ? cueOut : null;

    private static double? EffectiveStartNoEnd(Track t) => t.PlayStart is > 0 ? t.PlayStart : SilenceStart(t);
}

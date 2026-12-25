using Donskikh.Core.Models;

namespace Donskikh.Core.Sound;

/// <summary>
/// Подписи колонки «Качество» — как <c>QualityDisplay</c> на Mac 1.1.17: в ячейке оценка и частота среза (она и есть
/// измерение), подробно — в подсказке. Точный битрейт по звуку не измерить — только ступень по срезу.
/// </summary>
public static class QualityDisplay
{
    /// <summary>Текст ячейки; пусто — трек не проверялся.</summary>
    public static string Label(Track track)
    {
        if (track.Quality is not { } quality) return "";
        var kbps = SpectralQuality.EstimatedKbps(quality);
        var kHz = quality.CutoffHz is { } cut ? KiloHertz(cut) : null;
        return quality.Verdict switch
        {
            QualityVerdict.Genuine when track.IsLosslessFormat => Localizer.T("Без потерь ✓"),
            QualityVerdict.Genuine when kHz == null || kbps == null => Localizer.T("Полный спектр ✓"),
            QualityVerdict.Genuine => Localizer.F("✓ {0} · {1} кГц", kbps, kHz),
            QualityVerdict.Suspicious when kbps == null => Localizer.T("Подозрительно"),
            QualityVerdict.Suspicious when kHz == null => Localizer.F("≈{0} (подозрительно)", kbps),
            QualityVerdict.Suspicious => Localizer.F("≈{0} · {1} кГц (подозрительно)", kbps, kHz),
            _ => "?",
        };
    }

    /// <summary>Подсказка: где кончается спектр и что это значит.</summary>
    public static string Help(Track track)
    {
        if (track.Quality is not { } quality) return "";
        var kbps = SpectralQuality.EstimatedKbps(quality) ?? 0;
        var kHz = quality.CutoffHz is { } cut ? KiloHertz(cut) : null;
        return quality.Verdict switch
        {
            QualityVerdict.Genuine when kHz == null => Localizer.T("Спектр без обрыва — полное качество."),
            QualityVerdict.Genuine when track.IsLosslessFormat => Localizer.F("Спектр до {0} кГц — полное качество.", kHz),
            QualityVerdict.Genuine => Localizer.F("Спектр до {0} кГц — как у MP3 ≈{1} кбит/с.", kHz, kbps),
            QualityVerdict.Suspicious when kHz != null && track.IsLosslessFormat =>
                Localizer.F("Спектр обрывается на {0} кГц: файл без потерь, вероятно, сделан из MP3/AAC ≈{1} кбит/с. Это оценка, а не приговор.", kHz, kbps),
            QualityVerdict.Suspicious when kHz != null && track.DeclaredKbps is { } declared =>
                Localizer.F("Спектр обрывается на {0} кГц — как у MP3 ≈{1} кбит/с, а заявлено {2} кбит/с: вероятно, перекодирован. Это оценка, а не приговор.", kHz, kbps, declared),
            QualityVerdict.Suspicious => Localizer.T("Срез спектра ниже заявленного качества."),
            _ => Localizer.T("Не удалось оценить: трек тихий, в нём мало верхних частот или он слишком короткий."),
        };
    }

    /// <summary>
    /// Ключ сортировки: сначала подозрительные (по оценке битрейта), затем настоящие (по качеству, полный спектр —
    /// последним), затем «не понять»; непроверенные — в самом конце.
    /// </summary>
    public static int SortKey(QualityResult? quality)
    {
        if (quality == null) return int.MaxValue;
        var kbps = SpectralQuality.EstimatedKbps(quality);
        return quality.Verdict switch
        {
            QualityVerdict.Suspicious => 10_000 + (kbps ?? 0),
            QualityVerdict.Genuine => 20_000 + (quality.CutoffHz == null ? 9_999 : kbps ?? 9_999),
            _ => 30_000,
        };
    }

    /// <summary>16 100 → «16,1» (по языку).</summary>
    public static string KiloHertz(double hertz) => (hertz / 1000).ToString("0.0", Localizer.Culture);
}

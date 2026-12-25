namespace Donskikh.Core.Sound;

/// <summary>Итог проверки качества; числа — как в базе (<c>quality_verdict</c>) и на Mac.</summary>
public enum QualityVerdict
{
    /// <summary>Срез соответствует заявленному качеству (или полный спектр).</summary>
    Genuine = 1,
    /// <summary>Срез ниже заявленного: вероятно, перекодирован из более низкого качества.</summary>
    Suspicious = 2,
    /// <summary>Не понять: тихий трек, мало верхов, слишком короткий.</summary>
    Unknown = 3,
}

/// <param name="CutoffHz">Где кончается спектр, Гц; null — резкого обрыва нет (полный спектр до половины частоты файла).</param>
/// <param name="EstimatedKbps">Какому битрейту MP3 соответствует срез; null — полный спектр или неизвестно.</param>
public sealed record QualityResult(QualityVerdict Verdict, double? CutoffHz = null, int? EstimatedKbps = null);

/// <summary>Усреднённый спектр громких кадров: уровень в дБ по полосам <paramref name="BandHz"/> от 0 до половины частоты.</summary>
public sealed record QualitySpectrum(double SampleRate, double BandHz, double[] Levels, int LoudFrames)
{
    public double FrequencyOfBand(int index) => (index + 0.5) * BandHz;
}

/// <summary>Почему итог «не понять».</summary>
public enum QualityUnknownReason { TooQuietOrShort, NoHighFrequencies }

/// <summary>
/// Настоящее ли качество у файла: где кончается спектр — построчный перенос <c>SpectralQuality.swift</c> (Mac 1.1.17).
/// Кодировщик MP3/AAC срезает верхние частоты, и у каждого битрейта свой срез: 128 кбит/с — ~16–17 кГц, 192 — ~18,5–19,
/// 320 — ~20 кГц и выше. Файл «320», у которого спектр обрывается на 16 кГц, — перекодированный 128; FLAC/WAV с таким
/// обрывом — сделан из MP3. Это оценка, а не приговор: старые записи и тёмные мастеры бывают с низким срезом и в оригинале.
/// </summary>
public static class SpectralQuality
{
    public const int FftSize = 4096;
    public const double BandHz = 100;
    /// <summary>Кадр громче этого (дБ полной шкалы) участвует в среднем: в тишине верхов нет и в оригинале.</summary>
    public const double LoudFrameDb = -45;
    /// <summary>Перепад на обрыве: среднее за 1 кГц ниже среза минус наибольший уровень выше — не меньше, дБ.</summary>
    public const double CliffDb = 28;
    public const int MinLoudFrames = 20;

    public const int SegmentCount = 6;
    public const double SegmentSeconds = 6;
    /// <summary>Короткий трек (отрывкам не уместиться в 15–85 % без наложения) читается целиком, но не дольше этого.</summary>
    public const double WholeTrackLimitSeconds = 120;

    /// <summary>
    /// Форматы без потерь: у них срез ниже ~20,5 кГц значит «сделан из MP3/AAC». На Mac — первые пять; APE и WavPack
    /// в медиатеке бывают только на Windows.
    /// </summary>
    private static readonly HashSet<string> Lossless = new(StringComparer.OrdinalIgnoreCase) { "FLAC", "WAV", "AIFF", "ALAC", "W64", "APE", "WV" };

    public static bool IsLossless(string? format) => format != null && Lossless.Contains(format);

    /// <summary>
    /// Какие куски читать (секунды от начала трека, у трека CUE — от начала отрезка): 6 отрывков по 6 с из 15–85 % длины —
    /// вступления и концовки часто тихие. Длина неизвестна — один кусок с начала длиной во все отрывки.
    /// </summary>
    public static IReadOnlyList<(double Start, double Length)> SegmentPlan(double duration)
    {
        const double total = SegmentCount * SegmentSeconds;
        if (!(duration > 0)) return [(0, total)];
        var span = duration * 0.7;
        if (span < total) return [(0, Math.Min(duration, WholeTrackLimitSeconds))];
        var first = duration * 0.15;
        var step = (span - SegmentSeconds) / (SegmentCount - 1);
        return Enumerable.Range(0, SegmentCount).Select(i => (first + i * step, SegmentSeconds)).ToList();
    }

    /// <summary>
    /// Где кончается спектр: самая верхняя полоса, ниже которой (1 кГц) звук есть, а всё выше неё (после зазора 400 Гц)
    /// тише на <see cref="CliffDb"/>. Плавный спад к верхам (настоящая запись) обрывом не считается.
    /// </summary>
    public static double? Cutoff(QualitySpectrum spectrum)
    {
        var levels = spectrum.Levels;
        var bands = levels.Length;
        int below = (int)(1000 / spectrum.BandHz), gap = (int)(400 / spectrum.BandHz), first = (int)(8000 / spectrum.BandHz);
        if (bands <= first + below + gap + 2) return null;
        // Наибольший уровень от полосы k до конца — один проход с конца.
        var maxAbove = new double[bands + 1];
        maxAbove[bands] = -160;
        for (var k = bands - 1; k >= 0; k--) maxAbove[k] = Math.Max(levels[k], maxAbove[k + 1]);
        var lastUseful = bands - 2; // самый край часто срезан фильтром АЦП или пересчёта частоты — не в счёт
        for (var k = lastUseful - gap - 1; k >= first; k--)
        {
            var lower = 0.0;
            for (var i = k - below + 1; i <= k; i++) lower += levels[i];
            lower /= below;
            var upper = maxAbove[Math.Min(bands, k + 1 + gap)];
            if (lower - upper < CliffDb) continue;
            // Окно «ниже» усредняет 1 кГц и цепляет склон: край — последняя полоса, ещё заметно громче «верха».
            // Порог — от уровня звука под срезом (−20 дБ), но не ниже середины перепада: над цифровой тишиной
            // боковые лепестки окна от последних тонов иначе «тянут» край вверх.
            var edge = k;
            var threshold = Math.Max(upper + CliffDb / 2, lower - 20);
            while (edge > first && levels[edge] < threshold) edge--;
            return spectrum.FrequencyOfBand(edge) + spectrum.BandHz / 2;
        }
        return null;
    }

    /// <summary>Какому битрейту MP3 (LAME, по умолчанию) соответствует срез; ступень 224 — с Mac 1.1.17.</summary>
    public static int EstimatedKbps(double cutoffHz) => cutoffHz switch
    {
        < 15_000 => 96,
        < 17_200 => 128,
        < 18_200 => 160,
        < 19_300 => 192,
        < 19_600 => 224,
        < 19_800 => 256,
        _ => 320,
    };

    /// <summary>
    /// Оценка для показа и сортировки — по частоте среза и нынешней таблице, а не записанная раньше: у проверенных до
    /// появления ступени 224 она тоже становится точнее.
    /// </summary>
    public static int? EstimatedKbps(QualityResult quality) => quality.CutoffHz is { } cut ? EstimatedKbps(cut) : quality.EstimatedKbps;

    /// <summary>Итог по спектру и заявленному качеству файла.</summary>
    public static QualityResult Evaluate(QualitySpectrum spectrum, bool lossless, int? declaredKbps)
    {
        if (spectrum.LoudFrames < MinLoudFrames || NoHighFrequencies(spectrum)) return new QualityResult(QualityVerdict.Unknown);
        if (Cutoff(spectrum) is not { } cut) return new QualityResult(QualityVerdict.Genuine);
        var kbps = EstimatedKbps(cut);
        // Без потерь с обрывом ниже 20,5 кГц — почти наверняка из MP3/AAC (у CD спектр идёт до ~21–22 кГц).
        // С потерями — заявлено заметно больше, чем даёт срез (с запасом на разброс кодировщиков).
        var suspicious = lossless ? cut < 20_500 : declaredKbps is > 0 and var declared && kbps + 64 <= declared && cut < 19_300;
        return new QualityResult(suspicious ? QualityVerdict.Suspicious : QualityVerdict.Genuine, cut, kbps);
    }

    public static QualityUnknownReason UnknownReason(QualitySpectrum spectrum) =>
        spectrum.LoudFrames < MinLoudFrames ? QualityUnknownReason.TooQuietOrShort : QualityUnknownReason.NoHighFrequencies;

    /// <summary>
    /// Верхов почти нет совсем (12–16 кГц на 60 дБ тише середины 1–4 кГц) — по такому треку ничего не скажешь:
    /// срез мог быть и в оригинале (тёмный мастер, старая запись).
    /// </summary>
    private static bool NoHighFrequencies(QualitySpectrum spectrum)
    {
        double? Mean(double from, double to)
        {
            int a = (int)(from / spectrum.BandHz), b = Math.Min(spectrum.Levels.Length, (int)(to / spectrum.BandHz));
            return b > a ? spectrum.Levels[a..b].Average() : null;
        }
        return Mean(1_000, 4_000) is { } mid && Mean(12_000, 16_000) is { } high && high < mid - 60;
    }
}

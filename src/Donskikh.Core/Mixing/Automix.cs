using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Donskikh.Core.Models;

namespace Donskikh.Core.Mixing;

/// <summary>Режим автосведения — как один трек переходит в другой (как <c>AutomixMode</c> на Mac; строки JSON те же).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AutomixMode>))]
public enum AutomixMode
{
    /// <summary>Плавное наложение по времени — для любой музыки, без подстройки темпа.</summary>
    [JsonStringEnumMemberName("crossfade")] Crossfade,
    /// <summary>Бит-сведение: темп входящего подстраивается, доли совпадают, равномерный переход за N тактов.</summary>
    [JsonStringEnumMemberName("beatmatch")] Beatmatch,
    /// <summary>Замена баса: как бит-сведение, но бас входящего убран и «меняется местами» в середине перехода.</summary>
    [JsonStringEnumMemberName("bassSwap")] BassSwap,
    /// <summary>Фильтр: уходящий трек растворяется в фильтре высоких частот.</summary>
    [JsonStringEnumMemberName("filter")] Filter,
    /// <summary>Эхо-выход: уходящий трек уходит в эхо, новый вступает на сильную долю.</summary>
    [JsonStringEnumMemberName("echoOut")] EchoOut,
    /// <summary>Склейка на бит: мгновенная смена на сильной доле.</summary>
    [JsonStringEnumMemberName("cut")] Cut,
}

public static class AutomixModes
{
    public static readonly AutomixMode[] All = Enum.GetValues<AutomixMode>();

    public static string Title(this AutomixMode mode) => mode switch
    {
        AutomixMode.Crossfade => Localizer.T("Плавный кроссфейд"),
        AutomixMode.Beatmatch => Localizer.T("Бит-сведение"),
        AutomixMode.BassSwap => Localizer.T("Замена баса"),
        AutomixMode.Filter => Localizer.T("Фильтр-переход"),
        AutomixMode.EchoOut => Localizer.T("Эхо-выход"),
        _ => Localizer.T("Склейка на бит"),
    };

    public static string Details(this AutomixMode mode) => mode switch
    {
        AutomixMode.Crossfade => Localizer.T("Треки плавно перетекают друг в друга. Подходит для любой музыки, темп не меняется."),
        AutomixMode.Beatmatch => Localizer.T("Темп нового трека подстраивается, удары совпадают, громкость меняется плавно — как у диджея."),
        AutomixMode.BassSwap => Localizer.T("Бит-сведение, при котором бас нового трека включается в середине перехода, а у старого убирается. Без гула двух басов."),
        AutomixMode.Filter => Localizer.T("Уходящий трек растворяется в фильтре, новый вступает в такт."),
        AutomixMode.EchoOut => Localizer.T("Уходящий трек «улетает» в эхо, новый начинается с сильной доли. Короткий эффектный переход."),
        _ => Localizer.T("Мгновенная смена точно на сильной доле, без наложения."),
    };

    /// <summary>Строка режима, как в JSON и в истории переходов Mac («beatmatch», «bassSwap»…).</summary>
    public static string RawValue(this AutomixMode mode) => JsonSerializer.Serialize(mode).Trim('"');

    /// <summary>Нужны темп и сетка битов обоих треков.</summary>
    public static bool NeedsBeatGrid(this AutomixMode mode) => mode != AutomixMode.Crossfade;
}

/// <summary>Настройки автосведения — поля и JSON как у <c>AutomixSettings</c> на Mac.</summary>
public sealed record AutomixSettings
{
    [JsonPropertyName("isEnabled")] public bool IsEnabled { get; init; }
    [JsonPropertyName("mode")] public AutomixMode Mode { get; init; } = AutomixMode.Beatmatch;
    /// <summary>Длина перехода в тактах (4 доли) для режимов с сеткой; 0 — «Авто»: по вступлению нового трека
    /// и концовке уходящего (до 8 тактов с каждой стороны).</summary>
    [JsonPropertyName("bars")] public int Bars { get; init; }
    /// <summary>Длина кроссфейда, секунды.</summary>
    [JsonPropertyName("crossfadeSeconds")] public double CrossfadeSeconds { get; init; } = 8;
    /// <summary>Насколько можно менять темп нового трека (0,08 = ±8 %). Больше — переход кроссфейдом.</summary>
    [JsonPropertyName("maxTempoChange")] public double MaxTempoChange { get; init; } = 0.08;
    /// <summary>После перехода плавно вернуть новому треку его собственный темп.</summary>
    [JsonPropertyName("glideTempoBack")] public bool GlideTempoBack { get; init; } = true;
    /// <summary>Пропускать тишину в начале и в конце треков.</summary>
    [JsonPropertyName("skipSilence")] public bool SkipSilence { get; init; } = true;
    /// <summary>Выравнивать громкость треков по результатам анализа.</summary>
    [JsonPropertyName("matchLoudness")] public bool MatchLoudness { get; init; } = true;
    /// <summary>Бас передаётся от трека к треку на сильной доле (эквалайзером), два баса не звучат вместе.</summary>
    [JsonPropertyName("swapBass")] public bool SwapBass { get; init; } = true;
    /// <summary>Учитывать тональность: несочетаемые — короткий переход, гармония нового трека приглушена.</summary>
    [JsonPropertyName("harmonicMixing")] public bool HarmonicMixing { get; init; } = true;
    /// <summary>Не действует с Mac 1.1.5 (тон сохраняется всегда); поле — для совместимости сохранённых настроек.</summary>
    [JsonPropertyName("keyLockOnlyAboveThreshold")] public bool KeyLockOnlyAboveThreshold { get; init; } = true;

    public static readonly int[] BarOptions = [0, 4, 8, 16, 32];
    public static readonly double[] TempoOptions = [0.04, 0.06, 0.08, 0.12];

    private static readonly JsonSerializerOptions Options = new() { NumberHandling = JsonNumberHandling.AllowReadingFromString };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>Сохранённые настройки; неизвестные или повреждённые поля — по умолчанию (как на Mac).</summary>
    public static AutomixSettings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var d = new AutomixSettings();
            var root = doc.RootElement;
            bool B(string name, bool def) => root.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : def;
            double D(string name, double def) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : def;
            var mode = d.Mode;
            if (root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String)
            {
                try { mode = JsonSerializer.Deserialize<AutomixMode>(m.GetRawText()); } catch (JsonException) { }
            }
            return new AutomixSettings
            {
                IsEnabled = B("isEnabled", d.IsEnabled), Mode = mode, Bars = (int)D("bars", d.Bars),
                CrossfadeSeconds = D("crossfadeSeconds", d.CrossfadeSeconds), MaxTempoChange = D("maxTempoChange", d.MaxTempoChange),
                GlideTempoBack = B("glideTempoBack", d.GlideTempoBack), SkipSilence = B("skipSilence", d.SkipSilence),
                MatchLoudness = B("matchLoudness", d.MatchLoudness),
                SwapBass = B("swapBass", d.SwapBass), HarmonicMixing = B("harmonicMixing", d.HarmonicMixing),
                KeyLockOnlyAboveThreshold = B("keyLockOnlyAboveThreshold", d.KeyLockOnlyAboveThreshold),
            };
        }
        catch (JsonException) { return new(); }
    }
}

/// <summary>Сохранённые результаты анализа трека (как <c>StoredAnalysis</c> на Mac).</summary>
public sealed record StoredAnalysis(double? Bpm, string? Key, double? BeatOffset, double CueIn, double CueOut, double Loudness,
    double? GridConfidence)
{
    /// <summary>Порог, ниже которого бит-сведение по сетке не выполняется (переход — кроссфейдом).</summary>
    public const double ReliableGridThreshold = 0.5;

    /// <summary>Строение трека для автосведения; null — ещё не считалось.</summary>
    public MixStructure? Structure { get; init; }

    /// <summary>
    /// Сетке можно доверять: надёжность измерена и не ниже порога. Не измерена — считается ненадёжной:
    /// непроверенная сетка может разойтись на слух, а кроссфейд звучит всегда прилично.
    /// </summary>
    public bool HasReliableGrid => Bpm != null && BeatOffset != null && GridConfidence is >= ReliableGridThreshold;

    public double? BeatAtOrAfter(double time)
    {
        if (Bpm is not > 0 || BeatOffset is not { } offset) return null;
        var period = 60 / Bpm.Value;
        return offset + Math.Ceiling((time - offset) / period) * period;
    }
}

/// <summary>
/// «Доверять темпу из тегов» (как на Mac, 1.0.95): темп из тега, согласованный с анализом (до 4 % или вдвое больше),
/// берётся для сведения; сетка Serato с постоянным темпом — целиком (её обычно правит диджей).
/// </summary>
public static class TagTempoPolicy
{
    public static bool TrustTags { get; set; }

    public static double? GridBpm(double? analyzed, double? tag)
    {
        if (!TrustTags || analyzed is not > 0 || tag is not > 0 || !double.IsFinite(tag.Value)) return analyzed;
        foreach (var factor in new[] { 1.0, 2.0 })
            if (Math.Abs(analyzed.Value * factor - tag.Value) / tag.Value < 0.04) return tag;
        return analyzed;
    }

    public static (double? Bpm, double? Offset, double? Confidence) Grid(double? analyzedBpm, double? analyzedOffset, double? tagBpm,
        (double Bpm, double FirstBeat)? serato, double? analyzedConfidence)
    {
        if (TrustTags && serato is { } s && analyzedBpm != null) return (s.Bpm, s.FirstBeat, 1);
        return (GridBpm(analyzedBpm, tagBpm), analyzedOffset, analyzedConfidence);
    }
}

/// <summary>Конкретный переход между двумя треками (как <c>TransitionPlan</c> на Mac).</summary>
public sealed record TransitionPlan
{
    /// <summary>Режим, который будет применён (может отличаться от выбранного: нет сетки, слишком разный темп).</summary>
    public AutomixMode Mode { get; init; }
    /// <summary>Время в уходящем треке (секунды файла), когда начинается переход.</summary>
    public double OutStart { get; init; }
    /// <summary>С какого места (секунды файла) начинает играть новый трек.</summary>
    public double InStart { get; init; }
    /// <summary>Длительность перехода в реальном времени, секунды.</summary>
    public double Duration { get; init; }
    /// <summary>Темп нового трека на время перехода (1 — исходный).</summary>
    public double IncomingRate { get; init; } = 1;
    /// <summary>Длительность доли в реальном времени (для эха), секунды; 0 — без сетки.</summary>
    public double BeatPeriod { get; init; }
    /// <summary>Почему выбранный режим заменён (для подсказки).</summary>
    public string? FallbackReason { get; init; }
    /// <summary>Точка смены (доля перехода 0…1): новый трек выходит на полную громкость, уходящий начинает уходить.</summary>
    public double Cross { get; init; } = 0.5;
    /// <summary>Где уходящий трек теряет бас и где новый его получает (доли перехода); null — по кривой режима.</summary>
    public double? BassOutAt { get; init; }
    public double? BassInAt { get; init; }
    /// <summary>Гармония нового трека приглушена фильтром до точки смены (несочетаемые тональности, вход на «дроп»).</summary>
    public bool LowPassIncoming { get; init; }
    /// <summary>Громкость обоих треков до точки смены почти полная («как у диджея»), а не равномощная кривая.</summary>
    public bool BothUp { get; init; }
    /// <summary>Новый трек сохраняет высоту тона при смене темпа (с Mac 1.1.5 — всегда).</summary>
    public bool KeepsPitch { get; init; } = true;
    /// <summary>Как выбран переход — для журнала: «phrase», «structure», «drop», «bar», «safe».</summary>
    public string Anchor { get; init; } = "";
}

/// <summary>Уровни одной деки в момент перехода (как <c>DeckLevels</c> на Mac).</summary>
public readonly record struct DeckLevels(float Volume = 1, float Dry = 1, float BassCut = 0, float HighPass = 10, float EchoWet = 0)
{
    public DeckLevels() : this(1, 1, 0, 10, 0) { }
    public static readonly DeckLevels Neutral = new();
    /// <summary>Частота среза фильтра низких частот, Гц (≥ 19 000 — фильтр выключен).</summary>
    public float LowPass { get; init; } = 22_000;
    /// <summary>Фильтры и эхо ничего не меняют.</summary>
    public bool EffectsNeutral => Dry >= 1 && Math.Abs(BassCut) < 0.01f && HighPass <= 25 && EchoWet <= 0.01f && LowPass >= 19_000;
}

/// <summary>Кривые перехода: уровни уходящего и нового трека по прогрессу 0…1 (как на Mac).</summary>
public static class TransitionCurves
{
    public const float BassKill = -30;

    public static (DeckLevels Outgoing, DeckLevels Incoming) Levels(AutomixMode mode, double progress)
    {
        var p = Math.Clamp(progress, 0, 1);
        // Равномощная кривая: суммарная громкость не проседает посередине.
        static float FadeIn(double x) => (float)Math.Sin(Math.Clamp(x, 0, 1) * Math.PI / 2);
        static float FadeOut(double x) => (float)Math.Cos(Math.Clamp(x, 0, 1) * Math.PI / 2);
        var o = DeckLevels.Neutral;
        var i = DeckLevels.Neutral;
        switch (mode)
        {
            case AutomixMode.Crossfade or AutomixMode.Beatmatch:
                o = o with { Volume = FadeOut(p) };
                i = i with { Volume = FadeIn(p) };
                break;
            case AutomixMode.BassSwap:
                // Новый входит в первой четверти без баса; в середине басы меняются; старый уходит в последней четверти.
                i = i with { Volume = FadeIn(p / 0.25), BassCut = p < 0.5 ? BassKill : 0 };
                o = o with { Volume = FadeOut((p - 0.75) / 0.25), BassCut = p < 0.5 ? 0 : BassKill };
                break;
            case AutomixMode.Filter:
                // Фильтр уходящего поднимается от 20 Гц до 4 кГц (экспоненциально), громкость уходит во второй половине.
                o = o with { HighPass = (float)(20 * Math.Pow(200, p)), Volume = FadeOut((p - 0.5) / 0.5) };
                i = i with { Volume = FadeIn(p / 0.5) };
                break;
            case AutomixMode.EchoOut:
                // Эхо включается сразу, сухой сигнал уходит за 1/8 перехода, хвост затухает до конца.
                o = o with { EchoWet = 60, Dry = FadeOut(p / 0.125), Volume = FadeOut(p) };
                i = i with { Volume = FadeIn(p / 0.1) };
                break;
            default:
                o = o with { Volume = p < 0.5 ? 1 : 0 };
                i = i with { Volume = p < 0.5 ? 0 : 1 };
                break;
        }
        return (o, i);
    }
}

/// <summary>Уровни по плану перехода (Mac 1.1.5): точка смены, передача баса, фильтр нового трека, «оба на громкости».</summary>
public static class PlanCurves
{
    /// <summary>Срез баса при передаче баса эквалайзером, дБ (как у диджейского пульта: −26 дБ).</summary>
    public const float SwapKill = -26;

    public static (DeckLevels Outgoing, DeckLevels Incoming) Levels(TransitionPlan plan, double raw)
    {
        var (o, i) = TransitionCurves.Levels(plan.Mode, raw);
        var p = Math.Clamp(raw, 0, 1);
        var c = Math.Clamp(plan.Cross, 0.05, 0.98);
        if (plan.BothUp && plan.Mode is AutomixMode.Beatmatch or AutomixMode.BassSwap)
        {
            // Новый поднимается до 0,8 к точке смены, там — до полной за 15 % остатка; уходящий полный до смены,
            // затем 0,8 и плавно уходит (схема автоматического диджея Vande Veire & De Bie, как в Songate).
            if (p < c)
            {
                i = i with { Volume = (float)(0.8 * Math.Sin(p / c * Math.PI / 2)) };
                o = o with { Volume = 1 };
            }
            else
            {
                var u = (p - c) / (1 - c);
                i = i with { Volume = (float)(0.8 + 0.2 * Math.Min(1, u / 0.15)) };
                o = o with { Volume = (float)(u < 0.15 ? 1 - 0.2 * u / 0.15 : 0.8 * Math.Cos((u - 0.15) / 0.85 * Math.PI / 2)) };
            }
        }
        if (plan.BassOutAt != null || plan.BassInAt != null)
        {
            // Бас меняется на долях за короткий отрезок: за долю при обычной передаче, за ~30 мс на «дропе».
            var beat = plan.Duration > 0 && plan.BeatPeriod > 0 ? plan.BeatPeriod / plan.Duration : 0.02;
            var width = plan.Mode == AutomixMode.BassSwap
                ? Math.Clamp(0.03 / Math.Max(plan.Duration, 0.1), 0.001, 0.05)
                : Math.Clamp(beat * 0.5, 0.005, 0.08);
            float Step(double at)
            {
                var u = Math.Clamp((p - (at - width)) / width, 0, 1);
                return (float)(u * u * (3 - 2 * u));
            }
            if (plan.BassOutAt is { } outAt) o = o with { BassCut = SwapKill * Step(outAt) };
            if (plan.BassInAt is { } inAt) i = i with { BassCut = SwapKill * (1 - Step(inAt)) };
        }
        if (plan.LowPassIncoming && p < c)
            i = i with { LowPass = (float)(1_000 * Math.Pow(20.0, p / c)) }; // фильтр открывается от 1 кГц к точке смены
        if (plan.BothUp)
        {
            // Два трека почти на полной громкости громче одного — общий уровень чуть убавляется (бас — ~40 % энергии).
            static float Low(float db) => MathF.Pow(10, db / 20);
            var power = i.Volume * i.Volume * (0.4f * Low(i.BassCut) * Low(i.BassCut) + 0.6f)
                        + o.Volume * o.Volume * (0.4f * Low(o.BassCut) * Low(o.BassCut) + 0.6f);
            var balance = Math.Clamp(1 / MathF.Sqrt(Math.Max(power, 1e-4f)), 0.5f, 1f);
            i = i with { Volume = i.Volume * balance };
            o = o with { Volume = o.Volume * balance };
        }
        return (o, i);
    }

    /// <summary>Расстояние на круге Camelot: 0 — та же, 1 — соседняя или параллельная, 3+ — не сочетаются; null — неизвестно.</summary>
    public static int? KeyDistance(string? a, string? b)
    {
        if (a == null || b == null || Camelot.FromKey(a) is not { } ca || Camelot.FromKey(b) is not { } cb) return null;
        if (!int.TryParse(ca[..^1], out var na) || !int.TryParse(cb[..^1], out var nb)) return null;
        var d = Math.Abs(na - nb);
        return Math.Min(d, 12 - d) + (ca[^1] != cb[^1] ? 1 : 0);
    }
}

/// <summary>Выбор моментов и параметров перехода по анализу двух треков — перенос <c>TransitionPlanner</c> (Mac 1.1.5).</summary>
public static class TransitionPlanner
{
    /// <summary>
    /// Переход по команде: начало — сейчас. По сетке — на границе такта уходящего (от сильной доли, если строение
    /// известно), если она ближе <paramref name="maxBarWait"/> с, иначе на ближайшей доле. Без сетки — через
    /// <paramref name="lead"/> с. Время уходящего идёт со скоростью его темпа — ожидание в реальных секундах.
    /// </summary>
    public static TransitionPlan StartingNow(TransitionPlan plan, Track outgoing, double currentTime, double outgoingDuration,
        double outgoingRate = 1, Track? incoming = null, AutomixSettings? settings = null, double lead = 0.3, double maxBarWait = 2.5)
    {
        var result = RawStartingNow(plan, outgoing, currentTime, outgoingDuration, outgoingRate, lead, maxBarWait);
        if (incoming != null)
        {
            var end = Math.Min(outgoing.PlayEnd ?? outgoingDuration, outgoingDuration);
            result = Fitted(result, IncomingWindow(incoming, settings ?? new AutomixSettings()), Math.Max(end, 0), outgoingRate);
        }
        return Sanitized(result, incoming?.Duration);
    }

    /// <summary>Длина перехода по кнопке, если в настройках «Авто», такты.</summary>
    public const int ManualBars = 8;
    /// <summary>То же, если тональности не сочетаются (настройка «Учитывать тональность»).</summary>
    public const int ManualClashBars = 4;

    /// <summary>
    /// Переход по кнопке (Ctrl+→): длина всегда одна — из настроек или <see cref="ManualBars"/> тактов. Обычный план берёт её
    /// по концовке уходящего, а до неё ещё далеко: одно и то же нажатие давало то 3 такта, то 16 (отзыв тестера 28.12.2026).
    /// Громкая часть нового трека остаётся на точке смены. Короче — только когда музыки не хватает или тональности не сочетаются.
    /// </summary>
    public static TransitionPlan Manual(TransitionPlan planned, Track outgoing, double currentTime, double outgoingDuration,
        double outgoingRate, Track incoming, AutomixSettings settings)
    {
        TransitionPlan Now(TransitionPlan p) => StartingNow(p, outgoing, currentTime, outgoingDuration, outgoingRate, incoming, settings);
        if (planned.Mode is not (AutomixMode.Beatmatch or AutomixMode.BassSwap or AutomixMode.Filter) || !(planned.BeatPeriod > 0)) return Now(planned);
        var clash = settings.HarmonicMixing && (PlanCurves.KeyDistance(Key(outgoing), Key(incoming)) ?? 0) >= 3;
        var bars = settings.Bars > 0 ? settings.Bars : ManualBars;
        if (clash && bars > ManualClashBars) bars = ManualClashBars; else clash = false;
        var bar = 4 * planned.BeatPeriod;
        var plan = Now(WithBars(planned, bars, incoming, settings));
        // До конца уходящего (или нового) меньше — столько целых тактов, сколько помещается: точка смены остаётся на такте.
        if (plan.Mode == planned.Mode && plan.Duration < bars * bar - 1e-3 && (int)(plan.Duration / bar + 1e-6) is > 0 and var fits)
            plan = Now(WithBars(planned, fits, incoming, settings));
        return clash && plan.FallbackReason == null
            ? plan with { FallbackReason = Localizer.T("Тональности не сочетаются — переход короче") } : plan;
    }

    private static TransitionPlan WithBars(TransitionPlan plan, int bars, Track incoming, AutomixSettings settings)
    {
        var bar = 4 * plan.BeatPeriod;
        var length = bars * bar;
        var inBar = bar * plan.IncomingRate; // такт нового трека в секундах его файла
        var lead = Math.Max(bars / 2, bars > 1 ? 1 : 0);
        var inStart = plan.InStart;
        if (plan.Anchor is "structure" or "drop")
        {
            // Громкая часть нового трека; вступления до неё меньше половины перехода — она наступит раньше.
            var loud = plan.InStart + plan.Cross * plan.Duration * plan.IncomingRate;
            var before = (int)Math.Floor((loud - IncomingWindow(incoming, settings).Lo) / inBar + 0.02);
            lead = Math.Min(lead, Math.Max(before, 0));
            inStart = loud - lead * inBar;
        }
        var cross = lead / (double)bars;
        return plan with
        {
            Duration = length, InStart = inStart, Cross = cross,
            BassOutAt = plan.BassOutAt == null ? null : cross, BassInAt = plan.BassInAt == null ? null : cross,
        };
    }

    private static TransitionPlan RawStartingNow(TransitionPlan plan, Track outgoing, double currentTime, double outgoingDuration,
        double outgoingRate, double lead, double maxBarWait)
    {
        var rate = double.IsFinite(outgoingRate) && outgoingRate > 0 ? outgoingRate : 1;
        var end = Math.Min(outgoing.PlayEnd ?? outgoingDuration, outgoingDuration);
        var earliest = currentTime + lead * rate;
        var tail = 0.06 * rate;
        double outStart;
        if (plan.Mode != AutomixMode.Crossfade && outgoing.Analysis is { Bpm: > 0, BeatOffset: { } beatOffset } a)
        {
            var bpm = a.Bpm!.Value;
            // Граница такта — от сильной доли, если строение трека известно.
            var offset = UsableStructure(a.Structure, bpm, beatOffset)?.Downbeat ?? beatOffset;
            var beat = 60 / bpm;
            var bar = 4 * beat;
            var nextBar = offset + Math.Max(Math.Ceiling((earliest - offset) / bar), 0) * bar;
            var nextBeat = offset + Math.Max(Math.Ceiling((earliest - offset) / beat), 0) * beat;
            var start = (nextBar - earliest) / rate <= maxBarWait ? nextBar : nextBeat;
            // Доля за концом звучания недостижима: начинаем сразу.
            if (start > end - tail) start = earliest;
            outStart = start;
        }
        else
        {
            outStart = earliest;
        }
        // Никогда не позже конца уходящего: иначе дек замолкнет раньше, чем начнётся переход.
        outStart = Math.Max(Math.Min(outStart, end - tail), Math.Min(currentTime, end));
        var remaining = Math.Max((end - outStart) / rate, 0.06);
        return plan with { OutStart = outStart, Duration = Math.Min(plan.Duration, remaining) };
    }

    /// <summary>Последняя проверка: повреждённые данные (BPM inf, нулевая длительность) не дают движку NaN или отрицательное время.</summary>
    public static TransitionPlan Sanitized(TransitionPlan plan, double? incomingDuration)
    {
        static double Finite(double v, double fallback) => double.IsFinite(v) ? v : fallback;
        var inStart = Math.Max(Finite(plan.InStart, 0), 0);
        if (incomingDuration is { } d && double.IsFinite(d) && d > 0 && inStart >= d) inStart = 0;
        return plan with
        {
            OutStart = Math.Max(Finite(plan.OutStart, 0), 0),
            InStart = inStart,
            Duration = Math.Max(Finite(plan.Duration, 0.06), 0),
            IncomingRate = double.IsFinite(plan.IncomingRate) && plan.IncomingRate > 0 ? plan.IncomingRate : 1,
            BeatPeriod = Math.Max(Finite(plan.BeatPeriod, 0), 0),
            Cross = double.IsFinite(plan.Cross) ? Math.Clamp(plan.Cross, 0, 1) : 0.5,
        };
    }

    public static TransitionPlan Plan(Track outgoing, Track incoming, AutomixSettings settings, double outgoingRate = 1,
        double? outgoingDuration = null)
    {
        var raw = RawPlan(outgoing, outgoingRate, outgoingDuration, incoming, settings);
        var fitted = Fitted(raw, IncomingWindow(incoming, settings),
            OutgoingEnd(outgoing, outgoingDuration ?? outgoing.Duration, settings), outgoingRate);
        return Sanitized(fitted, incoming.Duration);
    }

    // ── Окна звучания ─────────────────────────────────────────────────────────

    /// <summary>
    /// Где у нового трека есть звук: от заданного начала (или начала звучания) до заданного конца (или конца звучания).
    /// Переход не может начаться или продолжаться за этим окном — иначе новый дек получит ноль кадров.
    /// </summary>
    public static (double Lo, double Hi) IncomingWindow(Track track, AutomixSettings settings)
    {
        var length = double.IsFinite(track.Duration) && track.Duration > 0 ? track.Duration : double.MaxValue;
        var end = Math.Min(track.PlayEnd ?? length, length);
        var a = track.Analysis;
        if (settings.SkipSilence && a != null && double.IsFinite(a.CueOut) && a.CueOut > 0) end = Math.Min(end, a.CueOut);
        var start = Math.Max(track.PlayStart ?? 0, 0);
        if (settings.SkipSilence && a != null && double.IsFinite(a.CueIn)) start = Math.Max(start, a.CueIn);
        if (!(start < end)) start = Math.Max(Math.Min(track.PlayStart ?? 0, end), 0);
        return (start, Math.Max(end, start));
    }

    /// <summary>Последний момент звучания уходящего трека, секунды файла.</summary>
    public static double OutgoingEnd(Track track, double duration, AutomixSettings settings)
    {
        var length = double.IsFinite(duration) && duration > 0 ? duration : double.IsFinite(track.Duration) ? track.Duration : 0;
        var end = Math.Min(track.PlayEnd ?? length, length);
        if (settings.SkipSilence && track.Analysis is { } a && double.IsFinite(a.CueOut) && a.CueOut > (track.PlayStart ?? 0))
            end = Math.Min(end, a.CueOut);
        return Math.Max(end, 0);
    }

    /// <summary>
    /// Последняя проверка плана по окнам звучания обоих треков: начало нового — внутри его окна; длительность — не больше,
    /// чем есть звука у нового и чем осталось у уходящего; места нет совсем — склейка у конца уходящего.
    /// </summary>
    public static TransitionPlan Fitted(TransitionPlan plan, (double Lo, double Hi) window, double outgoingEnd, double outgoingRate)
    {
        var result = plan;
        var inRate = double.IsFinite(plan.IncomingRate) && plan.IncomingRate > 0 ? plan.IncomingRate : 1;
        var outRate = double.IsFinite(outgoingRate) && outgoingRate > 0 ? outgoingRate : 1;
        if (!(result.InStart >= window.Lo - 0.05 && result.InStart < window.Hi)) result = result with { InStart = window.Lo };
        if (result.OutStart > outgoingEnd) result = result with { OutStart = Math.Max(outgoingEnd - 0.06 * outRate, 0) };
        var incomingSeconds = (window.Hi - result.InStart) / inRate;
        var outgoingSeconds = (outgoingEnd - result.OutStart) / outRate;
        var available = Math.Min(incomingSeconds, Math.Max(outgoingSeconds, 0));
        if (!(result.Duration > available + 1e-6)) return result;
        if (incomingSeconds >= 0.5 && outgoingSeconds >= 0.5)
            return result with { Duration = available }; // короче, но в тех же точках: доли и фразы на местах
        // Места нет: склейка в конце звучания уходящего, новый — с начала своего окна.
        return result with
        {
            Mode = AutomixMode.Cut, InStart = window.Lo, OutStart = Math.Max(Math.Min(result.OutStart, outgoingEnd), 0), Duration = 0.06,
            BassOutAt = null, BassInAt = null, LowPassIncoming = false, BothUp = false, Cross = 0.5, Anchor = "safe",
        };
    }

    private static TransitionPlan RawPlan(Track outgoing, double outgoingRate, double? outgoingDuration, Track incoming, AutomixSettings settings)
    {
        var outDuration = outgoingDuration ?? outgoing.Duration;
        // Пользовательские границы: уходящий замолкает на PlayEnd, новый не начинается раньше своего PlayStart.
        var bounded = Math.Min(outgoing.PlayEnd ?? outDuration, outDuration);
        var outA = outgoing.Analysis;
        var inA = incoming.Analysis;
        var analysedEnd = settings.SkipSilence ? Math.Min(outA?.CueOut ?? bounded, bounded) : bounded;
        var outEnd = Math.Max(analysedEnd, Math.Min(outgoing.PlayStart ?? 0, bounded));
        var inCue = Math.Max(settings.SkipSilence ? inA?.CueIn ?? 0 : 0, incoming.PlayStart ?? 0);
        var inEnd = IncomingWindow(incoming, settings).Hi;

        var mode = settings.Mode;
        string? reason = null;
        double? outBpm = outA?.Bpm * outgoingRate;
        var ratio = 1.0;
        if (mode.NeedsBeatGrid())
        {
            var unreliable = new[] { outA, inA }.Where(a => a?.BeatOffset != null && !a.HasReliableGrid).ToList();
            if (unreliable.Count > 0)
            {
                mode = AutomixMode.Crossfade;
                reason = unreliable.Any(a => a!.GridConfidence != null)
                    ? Localizer.T("Сетка ударов ненадёжна (темп меняется по ходу трека) — переход кроссфейдом")
                    : Localizer.T("Надёжность сетки ударов не определена — переход кроссфейдом");
            }
            else if (outBpm is { } ob && inA?.Bpm is { } native0 && outA?.BeatOffset != null && inA.BeatOffset != null)
            {
                // Двойной и половинный темп сводятся друг с другом (87 и 174 BPM).
                var native = native0;
                if (native * 1.5 < ob) native *= 2;
                if (native > ob * 1.5) native /= 2;
                ratio = ob / native;
                if (Math.Abs(ratio - 1) > settings.MaxTempoChange)
                {
                    mode = AutomixMode.Crossfade;
                    reason = Localizer.F("Темп различается на {0:0}% — переход кроссфейдом", Math.Abs(ratio - 1) * 100);
                }
            }
            else
            {
                mode = AutomixMode.Crossfade;
                reason = Localizer.T("Нет сетки битов — переход кроссфейдом");
            }
        }

        if (mode == AutomixMode.Crossfade || outBpm == null || inA == null || outA?.BeatOffset is not { } outOffset || outA.Bpm is not { } nativeOutBpm)
        {
            // Кроссфейд по времени.
            var length = Math.Min(Math.Max(settings.CrossfadeSeconds, 0.5), Math.Max(outEnd / 3, 0.5));
            return new TransitionPlan
            {
                Mode = AutomixMode.Crossfade, OutStart = Math.Max(outEnd - length, 0), InStart = inCue, Duration = length,
                IncomingRate = 1, BeatPeriod = 0, FallbackReason = reason,
            };
        }

        var outPeriodFile = 60 / nativeOutBpm; // доля в секундах файла уходящего
        var bar = 4 * outPeriodFile;
        var realPeriod = 60 / outBpm.Value;
        var inPeriodFile = 60 / Math.Max(inA.Bpm ?? nativeOutBpm, 1);
        var inBar = 4 * inPeriodFile;
        var inOffset = inA.BeatOffset ?? inCue;
        var outCueIn = Math.Max(outA.CueIn, outgoing.PlayStart ?? 0);
        // Тональности, которые не сочетаются, — переход короче, гармония нового трека приглушена до смены.
        var clash = settings.HarmonicMixing && (PlanCurves.KeyDistance(Key(outgoing), Key(incoming)) ?? 0) >= 3;
        // Сетка надёжна, но не безупречно (темп чуть «плавает»): длинный переход мог бы разойтись.
        var shaky = Math.Min(outA.GridConfidence ?? 0, inA.GridConfidence ?? 0) < 0.7;
        var structureA = UsableStructure(outA.Structure, nativeOutBpm, outOffset);
        var structureB = inA.Bpm is { } inNative ? UsableStructure(inA.Structure, inNative, inOffset) : null;

        // 1. По строению: вступление нового звучит под концовкой уходящего, громкая часть нового (или его «дроп») —
        //    ровно на такт, где у уходящего начинается концовка. Всё — целыми тактами по фразам.
        if (mode is AutomixMode.Beatmatch or AutomixMode.BassSwap && structureA != null && structureB != null &&
            StructuredPlan(structureA, structureB, mode, settings, outEnd, outCueIn, inCue, bar, inBar, clash, shaky) is { } join)
        {
            var duration = join.BeatsCount * realPeriod;
            // Новому треку должно хватить звука на весь переход (его заданный конец мог быть раньше дропа).
            if (join.InStart >= inCue - 0.05 && join.InStart + duration * ratio <= inEnd + 1e-6)
            {
                var swap = mode == AutomixMode.BassSwap || settings.SwapBass;
                return new TransitionPlan
                {
                    Mode = mode, OutStart = join.OutStart, InStart = join.InStart, Duration = duration, IncomingRate = ratio,
                    BeatPeriod = realPeriod, FallbackReason = reason, Cross = join.Cross, BothUp = true,
                    BassOutAt = swap ? join.BassOutAt : null, BassInAt = swap ? join.Cross : null,
                    LowPassIncoming = join.IsDrop || clash, KeepsPitch = true, Anchor = join.IsDrop ? "drop" : "structure",
                };
            }
        }

        // Новый трек вступает на сильную долю (начало такта), а если её нет — на первую долю после начала звучания.
        var inStart = inA.BeatAtOrAfter(Math.Max(inCue, 0)) ?? inCue;
        if (structureB != null)
            inStart = structureB.Downbeat + Math.Max(Math.Ceiling((inCue - structureB.Downbeat) / inBar - 1e-6), 0) * inBar;
        if (inStart >= inEnd) inStart = inCue;
        // Сколько долей нового трека есть до конца его звучания (в долях уходящего, с учётом темпа).
        var incomingBeats = (inEnd - inStart) / (realPeriod * ratio);

        // 2. По фразам: длина — из настроек (или 16 тактов в «Авто»), начало — на границе 8-тактовой фразы.
        var chosenBars = settings.Bars > 0 ? settings.Bars : 16;
        double beats = mode switch
        {
            AutomixMode.Cut => 1,
            AutomixMode.EchoOut => Math.Min(chosenBars, 4) * 4,
            _ => chosenBars * 4,
        };
        if (clash && mode is AutomixMode.Beatmatch or AutomixMode.BassSwap or AutomixMode.Filter) beats = Math.Min(beats, 16);
        if (shaky) beats = Math.Min(beats, 32);
        // Переход не длиннее трети трека и не длиннее звучания нового.
        while (beats > 4 && (beats * outPeriodFile > outEnd / 3 || beats > incomingBeats)) beats /= 2;

        var latestStart = outEnd - (mode == AutomixMode.Cut ? 0 : beats * outPeriodFile);
        var outStart = outOffset + Math.Floor((latestStart - outOffset) / bar) * bar;
        if (outStart < outOffset) outStart = Math.Max(latestStart, 0);
        var anchor = "bar";
        if (structureA is { } sa)
        {
            // Граница фразы не позже последнего возможного начала; переход удлиняется целыми тактами до конца звучания
            // (не больше чем вдвое), чтобы музыка уходящего не обрывалась раньше времени.
            var phrase = 8 * bar;
            var origin = sa.BarTime(sa.PhraseBar);
            var phraseStart = origin + Math.Floor((latestStart - origin) / phrase) * phrase;
            if (phraseStart >= outCueIn + 15 && mode != AutomixMode.Cut)
            {
                var extraBars = Math.Floor((latestStart - phraseStart) / bar + 1e-6);
                if (extraBars * 4 <= beats && beats + extraBars * 4 <= incomingBeats)
                {
                    outStart = phraseStart;
                    beats += extraBars * 4;
                    anchor = "phrase";
                }
            }
            else if (mode == AutomixMode.Cut)
            {
                var cutPoint = origin + Math.Floor((outEnd - origin) / phrase) * phrase;
                if (cutPoint >= outCueIn + 15 && outEnd - cutPoint <= phrase) { outStart = cutPoint; anchor = "phrase"; }
            }
            else
            {
                outStart = sa.Downbeat + Math.Floor((outStart - sa.Downbeat) / bar) * bar;
            }
        }

        var plan = new TransitionPlan
        {
            Mode = mode, OutStart = outStart, InStart = inStart, Duration = mode == AutomixMode.Cut ? 0.06 : beats * realPeriod,
            IncomingRate = ratio, BeatPeriod = realPeriod, FallbackReason = reason,
            LowPassIncoming = clash && mode is AutomixMode.Beatmatch or AutomixMode.BassSwap, KeepsPitch = true, Anchor = anchor,
        };
        if (mode == AutomixMode.Beatmatch && settings.SwapBass && beats >= 8)
        {
            // Бас меняется посередине — на сильной доле, если переход — целое чётное число тактов.
            var half = Math.Floor(beats / 2 / 4) * 4 / beats;
            plan = plan with { BassOutAt = half, BassInAt = half, Cross = half };
        }
        return plan;
    }

    // ── Строение ──────────────────────────────────────────────────────────────

    /// <summary>Тональность трека: из тегов (Camelot или обычная запись), иначе из анализа.</summary>
    public static string? Key(Track track)
    {
        var tagged = track.DisplayKey.Trim();
        return tagged.Length == 0 ? track.Analysis?.Key : tagged;
    }

    /// <summary>
    /// Строение годится для перехода: посчитано по той же сетке, по которой трек играет, и сильная доля надёжна.
    /// Сильная доля переносится на ближайшую долю этой сетки.
    /// </summary>
    public static MixStructure? UsableStructure(MixStructure? structure, double bpm, double offset)
    {
        if (structure is not { HasBars: true, DownbeatSure: >= 0.5 } s || bpm <= 0 || s.GridBpm <= 0 || Math.Abs(s.GridBpm - bpm) / bpm >= 0.005)
            return null;
        var period = 60 / bpm;
        return s with { Downbeat = offset + Math.Round((s.Downbeat - offset) / period, MidpointRounding.AwayFromZero) * period, GridBpm = bpm };
    }

    public sealed record StructuredJoin(double OutStart, double InStart, int LeadBars, int TailBars, double BassOutAt, bool IsDrop)
    {
        public int BeatsCount => (LeadBars + TailBars) * 4;
        public double Cross => (double)LeadBars / (LeadBars + TailBars);
    }

    /// <summary>Медиана трёх соседних тактов — одиночный тихий или громкий такт не считается сменой части.</summary>
    public static byte[] Median3(byte[] v) =>
        v.Select((_, i) =>
        {
            byte[] w = [v[Math.Max(i - 1, 0)], v[i], v[Math.Min(i + 1, v.Length - 1)]];
            Array.Sort(w);
            return w[1];
        }).ToArray();

    /// <summary>Переход по строению (<paramref name="a"/> — уходящий, <paramref name="b"/> — новый); null — не подходит.</summary>
    public static StructuredJoin? StructuredPlan(MixStructure a, MixStructure b, AutomixMode mode, AutomixSettings settings,
        double outEnd, double outCueIn, double inCue, double bar, double inBar, bool clash, bool shaky)
    {
        var la = Median3(a.Bars);
        var lb = Median3(b.Bars);
        if (la.Length <= 12 || lb.Length <= 4) return null;
        var cap = settings.Bars > 0 ? Math.Max(settings.Bars / 2, 2) : 8;
        if (clash) cap = 2;
        else if (shaky) cap = Math.Min(cap, 4);
        double? drop = b.DropAt is { } d && d >= Math.Max(inCue, b.Downbeat) + 4 * inBar - 0.01 ? d : null;
        var useDrop = drop != null && (mode == AutomixMode.BassSwap || settings.SwapBass) && !clash;

        // Где у уходящего начинается концовка: после последних громких тактов (для «дропа» — после последнего баса).
        var last = -1;
        for (var i = Math.Min(la.Length, a.Bass.Length) - 1; i >= 1; i--)
        {
            var loud = la[i] >= 7 && la[i - 1] >= 7;
            var bassy = a.Bass[i] >= 7 && a.Bass[i - 1] >= 7 && la[i] >= 6;
            if (useDrop ? bassy : loud) { last = i; break; }
        }
        if (last <= 8) return null;
        // На сетке фраз (шаг 4 такта). При входе на «дроп» уходящий звучит полностью до смены.
        var xBar = a.PhraseBar + 4 * (int)Math.Floor((last + 1 - a.PhraseBar) / 4.0);
        var endBar = (int)Math.Floor((outEnd - a.Downbeat) / bar + 1e-6);
        if (useDrop)
        {
            var fades = outEnd - a.FadeStart >= 2;
            var fadeBar = fades ? (int)Math.Floor((a.FadeStart - a.Downbeat) / bar + 1e-6) : endBar - 2;
            xBar = Math.Max(xBar, Math.Min(fadeBar, endBar - 2));
        }
        if (endBar <= 0) return null;
        // После смены нужен хотя бы такт: не помещается — фразой раньше, а не на такт мимо фразы.
        if (useDrop) xBar = Math.Min(xBar, endBar - 1);
        else while (xBar > endBar - 1) xBar -= 4;
        if (xBar <= 0) return null;
        var x = a.BarTime(xBar);
        var tail = Math.Min(Math.Max(endBar - xBar, 1), useDrop ? 2 : cap);

        int lead;
        double inStart;
        if (useDrop && drop is { } dropAt)
        {
            var before = (int)Math.Floor((dropAt - Math.Max(b.Downbeat, inCue)) / inBar + 0.02);
            lead = Math.Min(8, before) / 4 * 4;
            if (lead < 4) return null;
            inStart = dropAt - lead * inBar;
        }
        else
        {
            var firstLoud = -1;
            for (var i = 0; i + 3 < lb.Length && firstLoud < 0; i++)
                if (lb[i] >= 7 && lb[i + 1] >= 7 && lb[i + 2] >= 7 && lb[i + 3] >= 7) firstLoud = i;
            if (firstLoud < 0) return null;
            // Смена — на начале фразы нового трека (шаг 4 такта), как и у уходящего (Mac 1.1.18, отзыв автора 20.12.2026): медиана
            // громкости ошибается на такт, а громкий с самого начала трек вступал за 2 такта, посреди фразы.
            var first = Math.Max((int)Math.Ceiling((inCue - b.Downbeat) / inBar - 1e-6), 0);
            if (first is < 0 or >= 100_000) return null; // испорченная сетка или начало звучания
            var phase = b.PhraseBar % 4;
            var target = phase + 4 * (int)Math.Round((firstLoud - phase) / 4.0, MidpointRounding.AwayFromZero);
            while (target - first < Math.Min(cap, 4)) target += 4;
            lead = Math.Min(target - first, cap);
            inStart = b.BarTime(target - lead);
        }
        var start = x - lead * bar;
        while (lead > 2 && start < outCueIn + 15)
        {
            lead -= useDrop ? 4 : 2;
            start = x - lead * bar;
            // Точка смены у нового трека остаётся на своей фразе — он вступает ближе к ней.
            inStart = useDrop && drop is { } dd ? dd - lead * inBar : inStart + 2 * inBar;
        }
        if (lead < 2 || start < outCueIn + 15 || x >= outEnd) return null;
        tail = Math.Max(tail, 1);

        // Бас уходящего на «дропе» убирается заранее (на 1/4 подводки, минимум такт), новый получает свой — на дропе.
        var bassOut = (double)lead / (lead + tail);
        if (useDrop)
        {
            var bridge = Math.Min(Math.Max((int)Math.Round(lead * 0.25, MidpointRounding.AwayFromZero), 1), lead / 2);
            bassOut = (double)(lead - bridge) / (lead + tail);
        }
        return new StructuredJoin(start, inStart, lead, tail, bassOut, useDrop);
    }
}

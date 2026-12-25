using System.Globalization;

namespace Donskikh.Core.Mixing;

/// <summary>
/// Строение трека для автосведения — перенос <c>MixStructure</c> (Mac 1.1.5): такты, 8-тактовые фразы, вступление,
/// затухание, «дроп», энергия. Хранится одной строкой в <c>tracks.mix_structure</c> — та же строка, что на Mac.
/// </summary>
public sealed record MixStructure(
    double GridBpm, double Downbeat, double DownbeatSure, int PhraseBar, double IntroEnd, double FadeStart,
    double? DropAt, double Energy, byte[] Bars, byte[] Bass)
{
    /// <summary>Версия расчёта: запись другой версии считается отсутствующей и пересчитывается.</summary>
    public const int Version = 1;

    /// <summary>Три границы частей, которые можно поправить руками (Mac 1.1.14).</summary>
    public sealed record Marks(double IntroEnd, double FadeStart, double? DropAt);

    /// <summary>Границы, найденные анализом, если их поправили руками (null — правок нет). Поля выше — действующие.</summary>
    public Marks? Analyzed { get; init; }

    /// <summary>Части трека, размеченные руками целиком; null — части по анализу.</summary>
    public IReadOnlyList<TrackSections.Section>? Manual { get; init; }

    public Marks Current => new(IntroEnd, FadeStart, DropAt);
    public bool IsEdited => Analyzed != null || Manual != null;

    /// <summary>
    /// Копия с частями, размеченными руками; границы для автосведения берутся из них. Совпали с найденными анализом
    /// (<paramref name="analyzedSections"/>) и за краями звучания ничего ручного — правки нет. Правка на укороченном
    /// звучании вставляется в прежнюю разметку (части за краями остаются).
    /// </summary>
    public MixStructure WithSections(IReadOnlyList<TrackSections.Section> sections, IReadOnlyList<TrackSections.Section>? analyzedSections,
        double cueIn, double cueOut)
    {
        var baseline = ResettingEdits();
        var fitted = TrackSections.Fitted(sections, cueIn, cueOut);
        var full = Manual is { } m ? TrackSections.Merging(fitted, m, cueIn, cueOut) : fitted;
        if (analyzedSections != null && fitted.SequenceEqual(analyzedSections) && full.SequenceEqual(fitted)) return baseline;
        var lo = Math.Min(full.Count > 0 ? full[0].Start : cueIn, cueIn);
        var hi = Math.Max(full.Count > 0 ? full[^1].End : cueOut, cueOut);
        return baseline.Edited(TrackSections.MarksOf(full, lo, hi), lo, hi) with { Analyzed = baseline.Current, Manual = full };
    }

    /// <summary>Копия с поправленными границами (вступление раньше концовки, дроп между ними); совпало с анализом — правки нет.</summary>
    public MixStructure Edited(Marks marks, double cueIn, double cueOut)
    {
        var original = Analyzed ?? Current;
        double lo = Math.Min(cueIn, cueOut), hi = Math.Max(cueIn, cueOut);
        var fade = Math.Min(Math.Max(marks.FadeStart, lo), hi);
        var copy = this with
        {
            FadeStart = fade,
            IntroEnd = Math.Min(Math.Max(marks.IntroEnd, lo), fade),
            DropAt = marks.DropAt is { } d && d > lo && d < fade ? d : null,
        };
        return copy with { Analyzed = copy.Current == original ? null : original };
    }

    /// <summary>Границы и части, как их нашёл анализ («Как нашёл анализ»).</summary>
    public MixStructure ResettingEdits() => Analyzed is not { } a
        ? this with { Manual = null }
        : this with { IntroEnd = a.IntroEnd, FadeStart = a.FadeStart, DropAt = a.DropAt, Analyzed = null, Manual = null };

    /// <summary>Новый анализ того же трека с правками прежней записи: найденное — новое, действующее — поправленное.</summary>
    public MixStructure KeepingEdits(MixStructure? previous)
    {
        if (previous is not { IsEdited: true }) return this;
        var copy = this with
        {
            Analyzed = Current, IntroEnd = previous.IntroEnd, FadeStart = previous.FadeStart, DropAt = previous.DropAt,
            Manual = previous.Manual,
        };
        return copy.Current == Current && copy.Manual == null ? copy with { Analyzed = null } : copy;
    }

    public bool HasBars => Downbeat >= 0 && Bars.Length > 0;
    public double BarLength => GridBpm > 0 ? 240 / GridBpm : 0;
    public double BarTime(int index) => Downbeat + index * BarLength;

    /// <summary>
    /// «1|bpm|downbeat|sure|phrase|intro|fade|drop|energy|bars|bass» — как на Mac; с правкой (Mac 1.1.14) ещё
    /// «|intro;fade;drop» найденного анализом и «|вид@начало@конец,…» — части, размеченные руками.
    /// </summary>
    public string Encoded
    {
        get
        {
            static string F(double v, int digits = 3) => v.ToString("F" + digits, CultureInfo.InvariantCulture);
            var parts = new List<string> { Version.ToString(CultureInfo.InvariantCulture), F(GridBpm, 4), F(Downbeat, 4), F(DownbeatSure, 2),
                PhraseBar.ToString(CultureInfo.InvariantCulture), F(IntroEnd), F(FadeStart), F(DropAt ?? -1, 4), F(Energy, 2),
                new string(Bars.Select(b => (char)('0' + b)).ToArray()), new string(Bass.Select(b => (char)('0' + b)).ToArray()) };
            if (Analyzed != null || Manual != null)
                parts.Add(Analyzed is { } a ? $"{F(a.IntroEnd)};{F(a.FadeStart)};{F(a.DropAt ?? -1, 4)}" : "");
            if (Manual is { Count: > 0 } manual)
                parts.Add(string.Join(',', manual.Select(x => $"{TrackSections.Code(x.Kind)}@{F(x.Start)}@{F(x.End)}")));
            return string.Join('|', parts);
        }
    }

    /// <summary>Разбор строки из базы; другая версия или повреждённая запись — null.</summary>
    public static MixStructure? Parse(string? encoded)
    {
        if (encoded == null) return null;
        var p = encoded.Split('|');
        if (p.Length is < 11 or > 13 || p[0] != Version.ToString(CultureInfo.InvariantCulture)) return null;
        static double? D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
        if (D(p[1]) is not { } bpm || D(p[2]) is not { } downbeat || D(p[3]) is not { } sure || !int.TryParse(p[4], out var phrase)
            || D(p[5]) is not { } intro || D(p[6]) is not { } fade || D(p[7]) is not { } drop || D(p[8]) is not { } energy) return null;
        static byte[]? Digits(string s) => s.All(c => c is >= '0' and <= '9') ? s.Select(c => (byte)(c - '0')).ToArray() : null;
        if (Digits(p[9]) is not { } bars || Digits(p[10]) is not { } bass) return null;
        var result = new MixStructure(bpm, downbeat, Math.Clamp(sure, 0, 1), Math.Clamp(phrase, 0, 7), intro, fade, drop >= 0 ? drop : null,
            energy, bars, bass);
        if (p.Length >= 12 && p[11].Length > 0)
        {
            var v = p[11].Split(';').Select(D).ToList();
            if (v.Count != 3 || v.Any(x => x == null)) return null;
            result = result with { Analyzed = new Marks(v[0]!.Value, v[1]!.Value, v[2]!.Value >= 0 ? v[2] : null) };
        }
        if (p.Length == 13)
        {
            var sections = new List<TrackSections.Section>();
            foreach (var item in p[12].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var f = item.Split('@');
                if (f.Length != 3 || TrackSections.FromCode(f[0]) is not { } kind || D(f[1]) is not { } a || D(f[2]) is not { } b || !(b > a)) return null;
                sections.Add(new TrackSections.Section(kind, a, b));
            }
            if (sections.Count == 0) return null;
            result = result with { Manual = sections };
        }
        return result;
    }

    // Сравнение по содержимому (массивы в record сравниваются по ссылке).
    public bool Equals(MixStructure? other) => other is not null && Encoded == other.Encoded;
    public override int GetHashCode() => Encoded.GetHashCode(StringComparison.Ordinal);
}

namespace Donskikh.Core.Library;

/// <summary>Сортировка таблицы по одной колонке: ключ колонки и направление.</summary>
public readonly record struct SortKey(string Column, bool Ascending)
{
    public SortKey Flipped() => this with { Ascending = !Ascending };
}

/// <summary>
/// Щелчок по заголовку колонки — как <c>TrackHeaderSort</c> на Mac: обычный щелчок задаёт основную сортировку
/// (повторный — меняет направление, по дополнительной — меняет их местами), Ctrl-щелчок — дополнительную
/// (вторую) колонку, Ctrl+Shift-щелчок по дополнительной — убирает её.
/// </summary>
public static class HeaderSort
{
    public static IReadOnlyList<SortKey> Apply(IReadOnlyList<SortKey> current, string clicked, bool ctrl, bool shift)
    {
        SortKey? primary = current.Count > 0 ? current[0] : null;
        SortKey? secondary = current.Count > 1 ? current[1] : null;
        bool Is(SortKey? key) => key is { } k && k.Column == clicked;

        if (ctrl && primary is { } p)
        {
            if (Is(primary)) return current; // основная уже выбрана — Ctrl её не меняет
            if (shift) return Is(secondary) ? [p] : current;
            if (secondary is { } s && Is(secondary)) return [p, s.Flipped()];
            return [p, new SortKey(clicked, p.Ascending)]; // по умолчанию — в ту же сторону, что и основная
        }

        if (primary is { } first && Is(primary))
            return secondary is { } second ? [first.Flipped(), second.Flipped()] : [first.Flipped()];
        if (secondary is { } sec && Is(secondary) && primary is { } prim)
            return [sec, prim]; // поменять местами
        var key = new SortKey(clicked, true);
        return secondary is { } keep ? [key, keep] : [key];
    }

    /// <summary>Подпись: «Тональность ↑, затем BPM ↑» (null — без сортировки).</summary>
    public static string? Describe(IReadOnlyList<SortKey> order, Func<string, string?> name)
    {
        var parts = order.Take(2).Select(k => name(k.Column) is { } n ? $"{n} {(k.Ascending ? "↑" : "↓")}" : null).OfType<string>().ToList();
        return parts.Count == 0 ? null : string.Join(Localizer.T(", затем "), parts);
    }
}

/// <summary>Фильтр по формату (как меню «Фильтр» на Mac): какие форматы предложить и подходит ли трек.</summary>
public static class FormatFilter
{
    private static readonly string[] Order = ["MP3", "AAC", "M4A", "ALAC", "FLAC", "WAV", "AIFF", "OGG", "OPUS", "WMA", "APE", "WV",
        "MP4", "MOV", "3GP", "3G2", "MKV", "WEBM", "AVI", "WMV", "FLV", "TS", "MPG"];

    /// <summary>Форматы, которые есть в медиатеке: сначала привычные по порядку Mac, затем остальные по алфавиту.</summary>
    public static IReadOnlyList<string> Available(IEnumerable<Models.Track> tracks)
    {
        var present = tracks.Select(t => t.Format?.Trim()).Where(f => !string.IsNullOrEmpty(f))
            .Select(f => f!.ToUpperInvariant()).ToHashSet();
        return Order.Where(present.Contains).Concat(present.Except(Order).OrderBy(f => f, StringComparer.Ordinal)).ToList();
    }

    public static bool Matches(Models.Track track, string? format) =>
        format == null || string.Equals(track.Format?.Trim(), format, StringComparison.OrdinalIgnoreCase);
}

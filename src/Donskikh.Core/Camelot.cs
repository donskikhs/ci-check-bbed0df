namespace Donskikh.Core;

/// <summary>
/// Нотация Camelot: разбор тональности из тега (Am, F# minor, Dbm, 8A…) и цвет на круге.
/// Прямой перенос <c>Models/CamelotKey.swift</c> macOS-версии — результаты должны совпадать.
/// </summary>
public static class Camelot
{
    private static readonly Dictionary<int, int> MajorByPitchClass = new()
    {
        [11] = 1, [6] = 2, [1] = 3, [8] = 4, [3] = 5, [10] = 6, [5] = 7, [0] = 8, [7] = 9, [2] = 10, [9] = 11, [4] = 12,
    };

    private static readonly Dictionary<int, int> MinorByPitchClass = new()
    {
        [8] = 1, [3] = 2, [10] = 3, [5] = 4, [0] = 5, [7] = 6, [2] = 7, [9] = 8, [4] = 9, [11] = 10, [6] = 11, [1] = 12,
    };

    /// <summary>Ключ Camelot («8A», «11B») или <c>null</c>, если запись не распознана.</summary>
    public static string? FromKey(string? keyString)
    {
        var trimmed = keyString?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (Normalize(trimmed) is { } normalized) return normalized;
        if (ParseKey(trimmed) is not var (pitchClass, isMinor)) return null;
        var table = isMinor ? MinorByPitchClass : MajorByPitchClass;
        return table.TryGetValue(pitchClass, out var number) ? $"{number}{(isMinor ? 'A' : 'B')}" : null;
    }

    /// <summary>«8a», «08A» → «8A».</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var upper = value.ToUpperInvariant();
        var letter = upper[^1];
        if (letter is not ('A' or 'B')) return null;
        if (!int.TryParse(upper.AsSpan(0, upper.Length - 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var number)) return null;
        return number is >= 1 and <= 12 ? $"{number}{letter}" : null;
    }

    /// <summary>
    /// Ключ сортировки по кругу: 1A, 1B, 2A, 2B … 12B. Без тональности — в конце (1000).
    /// Совпадает с <c>TrackRow.harmonicKey</c> macOS-версии.
    /// </summary>
    public static double HarmonicSortKey(string? camelot)
    {
        if (Normalize(camelot) is not { } code) return 1_000;
        var number = int.Parse(code.AsSpan(0, code.Length - 1), System.Globalization.CultureInfo.InvariantCulture);
        return number * 2 + (code[^1] == 'B' ? 1 : 0);
    }

    /// <summary>Цвет в модели HSB (0…1). A (минор) — насыщеннее и темнее, B (мажор) — светлее.</summary>
    public readonly record struct WheelColor(double Hue, double Saturation, double Brightness)
    {
        /// <summary>Перевод HSB → RGB (0…255).</summary>
        public (byte R, byte G, byte B) ToRgb()
        {
            var h = Hue * 6;
            var i = (int)Math.Floor(h) % 6;
            var f = h - Math.Floor(h);
            double v = Brightness, p = v * (1 - Saturation), q = v * (1 - f * Saturation), t = v * (1 - (1 - f) * Saturation);
            var (r, g, b) = i switch
            {
                0 => (v, t, p),
                1 => (q, v, p),
                2 => (p, v, t),
                3 => (p, q, v),
                4 => (t, p, v),
                _ => (v, p, q),
            };
            return ((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
        }
    }

    /// <summary>1 — бирюзовый, по кругу через зелёный, жёлтый, оранжевый, красный (7) … голубой (12).</summary>
    public static WheelColor? WheelColorFor(string? code)
    {
        if (Normalize(code) is not { } normalized) return null;
        var number = int.Parse(normalized.AsSpan(0, normalized.Length - 1), System.Globalization.CultureInfo.InvariantCulture);
        var degrees = (170 - (number - 1) * 30.0 + 360) % 360;
        return normalized[^1] == 'A'
            ? new WheelColor(degrees / 360, 0.72, 0.86)
            : new WheelColor(degrees / 360, 0.48, 0.97);
    }

    private static (int PitchClass, bool IsMinor)? ParseKey(string value)
    {
        var rest = value.AsSpan();
        int @base = char.ToUpperInvariant(rest[0]) switch
        {
            'C' => 0, 'D' => 2, 'E' => 4, 'F' => 5, 'G' => 7, 'A' => 9, 'B' => 11,
            _ => -1,
        };
        if (@base < 0) return null;
        rest = rest[1..];

        var offset = 0;
        if (!rest.IsEmpty)
        {
            if (rest[0] is '#' or '♯') { offset = 1; rest = rest[1..]; }
            else if (rest[0] is 'b' or '♭') { offset = -1; rest = rest[1..]; }
        }

        bool isMinor;
        switch (rest.ToString().Trim().ToLowerInvariant())
        {
            case "" or "maj" or "major" or "dur": isMinor = false; break;
            case "m" or "min" or "minor" or "moll": isMinor = true; break;
            default: return null;
        }
        return ((@base + offset + 12) % 12, isMinor);
    }
}

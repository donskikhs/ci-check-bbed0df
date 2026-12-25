namespace Donskikh.Core.Library;

/// <summary>
/// Цветная заглушка обложки — тот же расчёт, что <c>ArtworkView.gradientColors</c> на Mac: FNV-1a от
/// «альбом + исполнитель альбома», оттенок = хэш mod 360, второй цвет сдвинут на 0,06–0,15.
/// </summary>
public static class ArtworkSeed
{
    public static string For(Models.Track? track) =>
        track == null ? "" : (track.Album ?? "") + (track.AlbumArtist ?? track.Artist ?? "");

    /// <summary>Стабильный FNV-1a 64 по UTF-8 (как на Mac).</summary>
    public static ulong StableHash(string seed)
    {
        var hash = 0xcbf29ce484222325UL;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(seed))
        {
            hash ^= b;
            hash *= 0x00000100000001B3UL;
        }
        return hash;
    }

    /// <summary>Два цвета градиента (сверху слева → снизу справа) как 0xRRGGBB.</summary>
    public static (uint Top, uint Bottom) Colors(string seed)
    {
        if (string.IsNullOrEmpty(seed)) return (Gray(0.32), Gray(0.18));
        var hash = StableHash(seed);
        var hue = (hash % 360) / 360.0;
        var shift = 0.06 + ((hash >> 12) % 10) / 100.0;
        return (Hsb(hue, 0.55, 0.72), Hsb((hue + shift) % 1, 0.7, 0.38));
    }

    private static uint Gray(double v) { var c = (uint)Math.Round(v * 255); return c << 16 | c << 8 | c; }

    public static uint Hsb(double h, double s, double v)
    {
        var i = (int)Math.Floor(h * 6) % 6;
        var f = h * 6 - Math.Floor(h * 6);
        double p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
        var (r, g, b) = i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
        static uint C(double x) => (uint)Math.Round(Math.Clamp(x, 0, 1) * 255);
        return C(r) << 16 | C(g) << 8 | C(b);
    }
}

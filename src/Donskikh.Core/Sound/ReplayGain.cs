using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Donskikh.Core.Sound;

/// <summary>Значения ReplayGain из тегов: усиление (дБ к эталону 89 дБ SPL) и пик (1,0 — полная шкала). Перенос с Mac.</summary>
public sealed record ReplayGainInfo(double? TrackGain = null, double? TrackPeak = null, double? AlbumGain = null, double? AlbumPeak = null)
{
    public bool IsEmpty => TrackGain == null && AlbumGain == null;

    /// <summary>«-6.54 dB», «+1,20 dB», «−3.1» → дБ; вне −60…+60 — ошибка в теге, отбрасывается.</summary>
    public static double? ParseGain(string? text) => Number(text) is { } v && v is >= -60 and <= 60 ? v : null;

    /// <summary>«0.987654» → пик; допустимо 0 &lt; пик ≤ 10 (выше 1 бывает у файлов с перегрузкой).</summary>
    public static double? ParsePeak(string? text) => Number(text) is { } v && v is > 0 and <= 10 ? v : null;

    private static double? Number(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().Replace('−', '-').Replace(',', '.');
        if (t.EndsWith("db", StringComparison.OrdinalIgnoreCase)) t = t[..^2].Trim();
        if (t.StartsWith('+')) t = t[1..];
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    }

    /// <summary>Значения по именам тегов (REPLAYGAIN_TRACK_GAIN и т. п., без учёта регистра); первое найденное.</summary>
    public static ReplayGainInfo FromPairs(IEnumerable<(string Name, string? Value)> pairs)
    {
        double? tg = null, tp = null, ag = null, ap = null;
        foreach (var (name, value) in pairs)
        {
            switch (name.Trim().ToUpperInvariant())
            {
                case "REPLAYGAIN_TRACK_GAIN": tg ??= ParseGain(value); break;
                case "REPLAYGAIN_TRACK_PEAK": tp ??= ParsePeak(value); break;
                case "REPLAYGAIN_ALBUM_GAIN": ag ??= ParseGain(value); break;
                case "REPLAYGAIN_ALBUM_PEAK": ap ??= ParsePeak(value); break;
            }
        }
        return new ReplayGainInfo(tg, tp, ag, ap);
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<ReplayGainMode>))]
public enum ReplayGainMode
{
    [JsonStringEnumMemberName("off")] Off,
    [JsonStringEnumMemberName("track")] Track,
    [JsonStringEnumMemberName("album")] Album,
}

/// <summary>Настройки ReplayGain. По умолчанию выключено — громкость не меняется без решения пользователя.</summary>
public sealed record ReplayGainSettings
{
    [JsonPropertyName("mode")] public ReplayGainMode Mode { get; init; } = ReplayGainMode.Off;
    /// <summary>Предусиление (дБ) для треков с тегами, −12…+12.</summary>
    [JsonPropertyName("preamp")] public double Preamp { get; init; }
    /// <summary>Усиление (дБ) для треков без тегов и без расчёта, −12…+6.</summary>
    [JsonPropertyName("untaggedGain")] public double UntaggedGain { get; init; }
    /// <summary>Не поднимать выше, чем позволяет пик трека (без перегрузки).</summary>
    [JsonPropertyName("preventsClipping")] public bool PreventsClipping { get; init; } = true;

    public bool IsEnabled => Mode != ReplayGainMode.Off;

    public ReplayGainSettings Sanitized() => this with
    {
        Preamp = Clamp(Preamp, -12, 12),
        UntaggedGain = Clamp(UntaggedGain, -12, 6),
    };

    private static double Clamp(double v, double lo, double hi) => double.IsFinite(v) ? Math.Clamp(v, lo, hi) : 0;

    public string ToJson() => JsonSerializer.Serialize(this);
    public static ReplayGainSettings FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new ReplayGainSettings();
        try { return (JsonSerializer.Deserialize<ReplayGainSettings>(json) ?? new ReplayGainSettings()).Sanitized(); }
        catch (JsonException) { return new ReplayGainSettings(); }
    }
}

public enum ReplayGainSource { Track, Album, Untagged }

/// <summary>Итоговое усиление трека по ReplayGain (перенос <c>ReplayGainDecision</c>).</summary>
public sealed record ReplayGainDecision(double GainDb, ReplayGainSource Source, bool LimitedByPeak)
{
    /// <summary>null — ReplayGain выключен.</summary>
    public static ReplayGainDecision? Resolve(ReplayGainInfo? info, ReplayGainSettings settings)
    {
        settings = settings.Sanitized();
        if (!settings.IsEnabled) return null;
        info ??= new ReplayGainInfo();
        double? gain, peak;
        ReplayGainSource source;
        if (settings.Mode == ReplayGainMode.Track)
            (gain, peak, source) = info.TrackGain != null
                ? (info.TrackGain, info.TrackPeak, ReplayGainSource.Track)
                : (info.AlbumGain, info.AlbumPeak, ReplayGainSource.Album);
        else
            (gain, peak, source) = info.AlbumGain != null
                ? (info.AlbumGain, info.AlbumPeak, ReplayGainSource.Album)
                : (info.TrackGain, info.TrackPeak, ReplayGainSource.Track);
        if (gain is not { } g) return new ReplayGainDecision(Engine(settings.UntaggedGain), ReplayGainSource.Untagged, false);
        var result = g + settings.Preamp;
        var limited = false;
        if (settings.PreventsClipping && peak is > 0)
        {
            // Пик после усиления не выше 1,0: усиление ≤ −20·log10(пик).
            var ceiling = -20 * Math.Log10(peak.Value);
            if (result > ceiling) { result = ceiling; limited = true; }
        }
        return new ReplayGainDecision(Engine(result), source, limited);
    }

    private static double Engine(double v) => Math.Clamp(v, -24, 12);
}

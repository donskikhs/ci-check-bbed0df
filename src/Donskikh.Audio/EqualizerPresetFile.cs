using System.Text.Json;
using System.Text.Json.Serialization;
using Donskikh.Core;

namespace Donskikh.Audio;

/// <summary>
/// Файл пресетов эквалайзера — тот же формат, что у Mac (<c>EqualizerPresetFile.swift</c>): пресеты переносятся
/// между Mac и Windows. Другие наборы полос (10 полос старых версий, чужие) пересчитываются на 30.
/// </summary>
public static class EqualizerPresetFile
{
    public const string Format = "donskikh.equalizer-presets";
    public const int Version = 1;
    public const int MaxFileSize = 1_048_576, MaxPresets = 500, MaxNameLength = 80;

    public sealed class ImportException(string message) : Exception(message);

    private sealed record Payload(
        [property: JsonPropertyName("bandFrequencies")] float[] BandFrequencies,
        [property: JsonPropertyName("format")] string Format,
        [property: JsonPropertyName("presets")] Item[] Presets,
        [property: JsonPropertyName("version")] int Version);

    private sealed record Item(
        [property: JsonPropertyName("gains")] float[] Gains,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("preamp")] float? Preamp);

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Encode(IEnumerable<EqualizerPreset> presets) =>
        JsonSerializer.Serialize(new Payload(EqualizerDesign.Frequencies, Format,
            presets.Select(p => new Item(p.Gains.Select(EqualizerDesign.Clamp).ToArray(), p.Name, p.Preamp)).ToArray(), Version), Pretty);

    /// <summary>Проверить и перенести пресеты на 30 полос. Ошибки формата — понятным текстом.</summary>
    public static IReadOnlyList<EqualizerPreset> Decode(byte[] data)
    {
        if (data.Length > MaxFileSize) throw new ImportException(Localizer.T("Файл слишком большой для пресетов эквалайзера."));
        Payload? payload;
        try { payload = JsonSerializer.Deserialize<Payload>(data); }
        catch (JsonException) { payload = null; }
        if (payload is null || payload.Format != Format || payload.Presets is null || payload.BandFrequencies is null)
            throw new ImportException(Localizer.T("Это не файл пресетов эквалайзера DONSKIKH."));
        if (payload.Version > Version) throw new ImportException(Localizer.T("Файл создан более новой версией плеера. Обновите DONSKIKH Media Player."));
        var freqs = payload.BandFrequencies;
        if (freqs.Length == 0 || freqs.Length > 64 || freqs.Any(f => !float.IsFinite(f) || f <= 0))
            throw new ImportException(Localizer.T("Это не файл пресетов эквалайзера DONSKIKH."));
        var presets = new List<EqualizerPreset>();
        foreach (var item in payload.Presets.Take(MaxPresets))
        {
            var name = (item.Name ?? "").Trim();
            if (name.Length > MaxNameLength) name = name[..MaxNameLength];
            if (name.Length == 0 || item.Gains is null || item.Gains.Length != freqs.Length) continue;
            var gains = item.Gains.Select(EqualizerDesign.Clamp).ToArray();
            var converted = freqs.SequenceEqual(EqualizerDesign.Frequencies) ? gains
                : freqs.SequenceEqual(EqualizerDesign.LegacyFrequencies) ? EqualizerDesign.MigrateLegacy(gains)
                : Resample(gains, freqs);
            presets.Add(new EqualizerPreset
            {
                Id = "user-" + Guid.NewGuid().ToString("N")[..8], Name = name, Gains = converted,
                Preamp = EqualizerDesign.Clamp(item.Preamp ?? 0),
            });
        }
        if (presets.Count == 0) throw new ImportException(Localizer.T("В файле нет пресетов, которые можно добавить."));
        return presets;
    }

    /// <summary>«Имя», «Имя 2», «Имя 3»… — первое, которого ещё нет (без учёта регистра).</summary>
    public static string UniqueName(string name, ISet<string> existingLower)
    {
        if (!existingLower.Contains(name.ToLowerInvariant())) return name;
        var i = 2;
        while (existingLower.Contains($"{name} {i}".ToLowerInvariant())) i++;
        return $"{name} {i}";
    }

    /// <summary>Перенос с других частот: линейно по логарифму частоты (как <c>EqualizerDesign.resample</c> на Mac).</summary>
    public static float[] Resample(IReadOnlyList<float> gains, IReadOnlyList<float> from)
    {
        var pairs = from.Zip(gains).Where(p => float.IsFinite(p.First) && p.First > 0 && float.IsFinite(p.Second)).OrderBy(p => p.First).ToList();
        if (pairs.Count == 0) return new float[EqualizerDesign.Frequencies.Length];
        static float R(float v) => MathF.Round(EqualizerDesign.Clamp(v) * 10) / 10;
        return EqualizerDesign.Frequencies.Select(f =>
        {
            if (f <= pairs[0].First) return R(pairs[0].Second);
            if (f >= pairs[^1].First) return R(pairs[^1].Second);
            var u = pairs.FindIndex(p => p.First >= f);
            var (f1, g1) = pairs[u - 1];
            var (f2, g2) = pairs[u];
            var t = (MathF.Log2(f) - MathF.Log2(f1)) / MathF.Max(MathF.Log2(f2) - MathF.Log2(f1), float.Epsilon);
            return R(g1 + (g2 - g1) * t);
        }).ToArray();
    }
}

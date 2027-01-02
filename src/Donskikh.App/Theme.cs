using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>
/// Цветовые схемы — как <c>ThemeSettings</c> на Mac (тёмный вариант): схема (лайм, индиго, бирюза, оранжевый),
/// оттенок акцента и тон фона. Применяется при запуске (новая схема — после перезапуска).
/// </summary>
public sealed record ThemeSettings
{
    [JsonPropertyName("preset")] public string Preset { get; init; } = "lime";
    [JsonPropertyName("accentID")] public string AccentId { get; init; } = "classic";
    [JsonPropertyName("background")] public string Background { get; init; } = "graphite";

    public sealed record Accent(string Id, string Name, uint Rgb);
    public sealed record Scheme(string Id, string Title, Accent[] Accents, uint OnAccent, string DefaultBackground, uint[] SchemeBackground);
    public sealed record Tone(string Id, string Title, uint[]? Colors);

    public static readonly Scheme[] Schemes =
    [
        new("lime", L.T("Лайм на графите"), [new("classic", L.T("Классический"), 0xB8F04A), new("neon", L.T("Неон"), 0xC6FF3D), new("soft", L.T("Мягкий"), 0xA6D65A), new("acid", L.T("Кислотный"), 0xD4FF00)],
            0x1B2600, "graphite", [0x111410, 0x161A14, 0x13170F, 0x252B20]),
        new("indigo", L.T("Индиго"), [new("classic", L.T("Классический"), 0x7C6CFF), new("light", L.T("Светлый"), 0x9D90FF), new("deep", L.T("Глубокий"), 0x6455F0), new("electric", L.T("Электрик"), 0x8A5CFF)],
            0xFFFFFF, "scheme", [0x0F1020, 0x14152A, 0x121327, 0x24264A]),
        new("teal", L.T("Бирюза"), [new("classic", L.T("Классическая"), 0x2DD4B4), new("mint", L.T("Мятная"), 0x3FE0C5), new("deep", L.T("Глубокая"), 0x1FB89C), new("aqua", L.T("Аква"), 0x22D3EE)],
            0x04231D, "scheme", [0x0D1416, 0x111B1E, 0x0F181A, 0x1E2E31]),
        new("orange", L.T("Оранжевый"), [new("classic", L.T("Классический"), 0xFF7C52), new("amber", L.T("Янтарный"), 0xFF9A3D), new("coral", L.T("Коралловый"), 0xFF6B5A), new("soft", L.T("Мягкий"), 0xF0905F)],
            0xFFFFFF, "graphite", [0x141210, 0x1A1715, 0x171412, 0x2A2522]),
        // Просьба тестера 26.12: в темноте и на ярком солнце видно лучше всего.
        new("blackOrange", L.T("Чёрный с оранжевым"), [new("classic", L.T("Классический"), 0xFF8A00), new("amber", L.T("Янтарный"), 0xFFB000), new("deep", L.T("Глубокий"), 0xFF6A00), new("soft", L.T("Мягкий"), 0xFFA64D)],
            0x1A0D00, "scheme", [0x000000, 0x0B0B0B, 0x050505, 0x2B2B2B]),
    ];

    /// <summary>Тона фона (окно, панель, полоса, разделитель); «графит» — привычные цвета Windows-версии.</summary>
    public static readonly Tone[] Backgrounds =
    [
        new("graphite", L.T("Графит"), null),
        new("scheme", L.T("В оттенке схемы"), []),
        new("black", L.T("Чёрный графит"), [0x0E0E0E, 0x141414, 0x121212, 0x1F1F1F]),
        new("warm", L.T("Тёплый графит"), [0x141311, 0x1B1A17, 0x171613, 0x2A2824]),
        new("cool", L.T("Холодный графит"), [0x101214, 0x16191C, 0x13161A, 0x252A2E]),
    ];

    public Scheme CurrentScheme => Schemes.FirstOrDefault(s => s.Id == Preset) ?? Schemes[0];

    public static ThemeSettings Default(string preset)
    {
        var scheme = Schemes.FirstOrDefault(s => s.Id == preset) ?? Schemes[0];
        return new ThemeSettings { Preset = scheme.Id, AccentId = "classic", Background = scheme.DefaultBackground };
    }

    /// <summary>Записать цвета схемы в ресурсы приложения (до создания окон).</summary>
    public void Apply(IResourceDictionary resources)
    {
        var scheme = CurrentScheme;
        var accent = (scheme.Accents.FirstOrDefault(a => a.Id == AccentId) ?? scheme.Accents[0]).Rgb;
        resources["Accent"] = Brush(accent);
        resources["AccentText"] = Brush(scheme.OnAccent);
        resources["SystemAccentColor"] = ColorOf(accent);
        // Светлые и тёмные оттенки акцента (ползунки под указателем и при нажатии) — иначе Fluent берёт синие по умолчанию.
        foreach (var key in new[] { "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3",
                                    "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3" })
            resources[key] = ColorOf(accent);
        var tone = Backgrounds.FirstOrDefault(b => b.Id == Background) ?? Backgrounds[0];
        var colors = tone.Colors is { Length: 0 } ? scheme.SchemeBackground : tone.Colors;
        colors ??= GraphiteColors; // «Графит» — цвета из App.axaml (нужны и при смене схемы на ходу)
        // Порядок Mac: окно, боковая панель, полоса плеера, разделитель. Раньше фоном списка была полоса — светлее, чем на Mac.
        resources["Background"] = Brush(colors[0]);
        resources["Bar"] = Brush(colors[2]);
        resources["Surface"] = Brush(colors[1]);
        resources["SurfaceHigh"] = Brush(colors[3]);
        // Таблица на Mac светлее окна (1E1E1E и 292929 через строку); чёрная схема остаётся чёрной — её просили для темноты.
        var list = colors[0] == 0 ? 0 : Lighten(colors[0], 12);
        resources["ListBack"] = Brush(list);
        resources["RowAlt"] = Brush(Lighten(list, 11));
        resources["SelectionIdle"] = Brush(Lighten(colors[3], 0x20));
        resources["AccentSoft"] = new SolidColorBrush(ColorOf(accent), 0.15);
        var fill = Darken(accent, 0.84);
        var ink = InkOn(fill);
        resources["SelectionFill"] = Brush(fill);
        resources["SelectionInk"] = Brush(ink);
        resources["SelectionInk2"] = new SolidColorBrush(ColorOf(ink), 0.8);
    }

    /// <summary>Цвета «Графита» из App.axaml: окно, панель, полоса, разделитель.</summary>
    private static readonly uint[] GraphiteColors = [0x121212, 0x181818, 0x151515, 0x262626]; // как на Mac

    /// <summary>Цвет акцента выбранного оттенка (для образцов в настройках).</summary>
    public uint AccentRgb => (CurrentScheme.Accents.FirstOrDefault(a => a.Id == AccentId) ?? CurrentScheme.Accents[0]).Rgb;

    /// <summary>Цвет фона окна при этом тоне (для карточек-образцов в настройках).</summary>
    public uint WindowRgb
    {
        get
        {
            var tone = Backgrounds.FirstOrDefault(b => b.Id == Background) ?? Backgrounds[0];
            return (tone.Colors is { Length: 0 } ? CurrentScheme.SchemeBackground : tone.Colors ?? GraphiteColors)[0];
        }
    }

    internal static Color ColorOf(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    private static SolidColorBrush Brush(uint rgb) => new(ColorOf(rgb));
    private static uint Darken(uint rgb, double by) =>
        (uint)((rgb >> 16 & 0xFF) * by) << 16 | (uint)((rgb >> 8 & 0xFF) * by) << 8 | (uint)((rgb & 0xFF) * by);

    private const uint DarkInk = 0x0D1200, LightInk = 0xFFFFFF;

    /// <summary>Текст на цветной подложке — тёмный или белый, что контрастнее (Mac <c>RowInk.ink(on:)</c>).</summary>
    internal static uint InkOn(uint background) => Contrast(DarkInk, background) >= Contrast(LightInk, background) ? DarkInk : LightInk;

    internal static double Contrast(uint a, uint b)
    {
        static double Luminance(uint rgb)
        {
            static double Part(uint v) { var c = (v & 0xFF) / 255.0; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
            return 0.2126 * Part(rgb >> 16) + 0.7152 * Part(rgb >> 8) + 0.0722 * Part(rgb);
        }
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static uint Lighten(uint rgb, int by) =>
        (uint)(Math.Min(255, (int)(rgb >> 16 & 0xFF) + by) << 16 | Math.Min(255, (int)(rgb >> 8 & 0xFF) + by) << 8 | Math.Min(255, (int)(rgb & 0xFF) + by));
}

/// <summary>
/// Настройки, нужные до открытия медиатеки: язык и цветовая схема — файл ui.json рядом с медиатекой.
/// </summary>
public sealed record UiSettings
{
    [JsonPropertyName("language")] public string? Language { get; init; }
    [JsonPropertyName("theme")] public ThemeSettings Theme { get; init; } = new();
    /// <summary>Спрашивать «Закрыть DONSKIKH Media Player?» при выходе (как на Mac; по умолчанию — да).</summary>
    [JsonPropertyName("confirmQuit")] public bool ConfirmQuit { get; init; } = true;
    /// <summary>Названия и исполнители из имени файла (теги не меняются).</summary>
    [JsonPropertyName("titlesFromFileName")] public bool TitlesFromFileName { get; init; }
    /// <summary>Играющий трек в списке (как на Mac): «center» — в центре, «ifHidden» — только если не виден, «off» — не прокручивать.</summary>
    [JsonPropertyName("followPlaying")] public string FollowPlaying { get; init; } = FollowCenter;
    /// <summary>Размер текста в списке треков (Mac: 11 / 13 / 15 / 17).</summary>
    [JsonPropertyName("listTextSize")] public int ListTextSize { get; init; } = StandardListTextSize;
    /// <summary>Ход трека на значке плеера в панели задач Windows.</summary>
    [JsonPropertyName("taskbarProgress")] public bool TaskbarProgress { get; init; } = true;
    /// <summary>Проверять папки медиатеки при запуске.</summary>
    [JsonPropertyName("rescanOnLaunch")] public bool RescanOnLaunch { get; init; } = true;
    /// <summary>Следить за папками: новые файлы появляются сразу.</summary>
    [JsonPropertyName("watchFolders")] public bool WatchFolders { get; init; } = true;
    /// <summary>Автоматическая резервная копия: «off», «daily», «weekly» (как на Mac).</summary>
    [JsonPropertyName("autoBackup")] public string AutoBackup { get; init; } = BackupDaily;

    public const string FollowCenter = "center", FollowIfHidden = "ifHidden", FollowOff = "off";
    public const string BackupOff = "off", BackupDaily = "daily", BackupWeekly = "weekly";
    public const int StandardListTextSize = 13;
    /// <summary>Ступени размера текста в списке (просьба тестера: 3–4 ступени).</summary>
    public static readonly (int Size, string Title)[] ListTextSizes =
        [(11, "Мелкий"), (13, "Обычный"), (15, "Крупный"), (17, "Очень крупный")];

    /// <summary>Размер из файла — к ближайшей ступени (руками вписанное 100 не ломает список).</summary>
    [JsonIgnore] public int ListTextSizeClamped => ListTextSizes.MinBy(s => Math.Abs(s.Size - ListTextSize)).Size;

    /// <summary>Промежуток автокопий или null — выключено.</summary>
    [JsonIgnore] public TimeSpan? AutoBackupInterval => AutoBackup switch
    {
        BackupOff => null,
        BackupWeekly => TimeSpan.FromDays(7),
        _ => TimeSpan.FromHours(24),
    };

    public static string FilePath => Path.Combine(Path.GetDirectoryName(Core.Database.LibraryDatabase.DefaultPath())!, "ui.json");

    public static UiSettings Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FilePath)) ?? new() : new(); }
        catch (Exception ex) when (ex is JsonException or IOException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }
}

using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Avalonia.Markup.Xaml;

namespace Donskikh.App;

/// <summary>
/// Язык интерфейса: 10 языков, как на Mac. Ключ — русская строка; переводы — из каталога Mac-версии
/// (<c>Localization/mac.json</c>, собирается tools/make_strings.py) и свои строки Windows-версии
/// (<c>Localization/windows.json</c>). Нет перевода — показывается русский текст. Язык меняется после перезапуска.
/// </summary>
public static class L
{
    public sealed record Language(string Code, string NativeName);

    public static readonly Language[] All =
    [
        new("ru", "Русский"), new("en", "English"), new("zh-Hans", "简体中文"), new("es", "Español"), new("fr", "Français"),
        new("de", "Deutsch"), new("pt", "Português"), new("ja", "日本語"), new("ko", "한국어"), new("tr", "Türkçe"),
    ];

    private static Dictionary<string, string> _map = [];

    /// <summary>Код текущего языка (ru, en, zh-Hans…).</summary>
    public static string Current { get; private set; } = "ru";

    public static CultureInfo Culture => CultureInfo.GetCultureInfo(Current == "zh-Hans" ? "zh-CN" : Current);

    /// <summary>Язык по умолчанию: первый поддерживаемый язык системы, иначе английский (как на Mac).</summary>
    public static string DefaultLanguage(string? systemCulture = null)
    {
        var name = (systemCulture ?? CultureInfo.CurrentUICulture.Name).ToLowerInvariant();
        if (name.StartsWith("zh-hans") || name is "zh" || name.StartsWith("zh-cn") || name.StartsWith("zh-sg")) return "zh-Hans";
        var basePart = name.Split('-', '_')[0];
        return All.FirstOrDefault(l => l.Code == basePart)?.Code ?? "en";
    }

    public static void Load(string? code)
    {
        // Проверки (тесты окна) задают язык явно: тексты сверяются по-русски на любой системе.
        code = Environment.GetEnvironmentVariable("DONSKIKH_LANGUAGE") ?? code;
        Current = All.Any(l => l.Code == code) ? code! : DefaultLanguage();
        _map = Translations(Current);
        // Подписи ядра (режимы, форматы, сообщения) — тем же переводом.
        Core.Localizer.Translate = T;
        Core.Localizer.Culture = Culture;
    }

    /// <summary>Все переводы языка: каталог Mac, поверх — свои строки Windows-версии. Для русского — пусто.</summary>
    public static Dictionary<string, string> Translations(string code)
    {
        var map = new Dictionary<string, string>();
        if (code == "ru") return map;
        foreach (var file in new[] { "mac.json", "windows.json" })
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Donskikh.App.Localization.{file}");
            if (stream == null) continue;
            var all = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream) ?? [];
            if (file == "mac.json")
            {
                if (all.TryGetValue(code, out var lang)) foreach (var (k, v) in lang) map[k] = v;
            }
            else
            {
                // windows.json: ключ → язык → перевод (свои строки важнее строк Mac).
                foreach (var (key, langs) in all) if (langs.TryGetValue(code, out var v)) map[key] = v;
            }
        }
        return map;
    }

    /// <summary>Перевод строки (ключ — русский текст).</summary>
    public static string T(string russian) => _map.TryGetValue(russian, out var v) ? v : russian;

    /// <summary>Перевод строки с подстановками {0}, {1}.</summary>
    public static string F(string russian, params object?[] args) => string.Format(Culture, T(russian), args);

    /// <summary>
    /// Число со словом на текущем языке: ключ — «{0} треков» (русская форма «много»), у единицы — «{0} трек»
    /// или форма «one» из каталога Mac. Нет перевода — английские правила не угадываются, показывается как есть.
    /// </summary>
    public static string Plural(int n, string russianOne, string russianMany)
    {
        var number = n.ToString("N0", Culture);
        var oneKey = "{0} " + russianOne;
        var manyKey = "{0} " + russianMany;
        string? pattern = null;
        if (n == 1) pattern = _map.GetValueOrDefault(oneKey) ?? _map.GetValueOrDefault(manyKey + "\u0001one");
        pattern ??= _map.GetValueOrDefault(manyKey) ?? _map.GetValueOrDefault(oneKey) ?? manyKey;
        return string.Format(Culture, pattern, number);
    }

    /// <summary>Есть ли перевод (для проверки охвата).</summary>
    public static bool Has(string russian) => Current == "ru" || _map.ContainsKey(russian);
}

/// <summary>Перевод в разметке окна: <c>Content="{l:T 'Добавить папку…'}"</c>.</summary>
public sealed class TExtension(string text) : MarkupExtension
{
    public string Text { get; } = text;
    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Text);
}

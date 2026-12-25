using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Donskikh.App.Tests;

/// <summary>Языки интерфейса: у каждой строки Windows-версии есть все 9 переводов, а подстановки {0} совпадают.</summary>
public sealed class LocalizationTests
{
    private static readonly Regex Placeholder = new(@"\{\d+(:[^}]*)?\}");

    [Fact]
    public void EveryOwnStringHasAllLanguagesWithSamePlaceholders()
    {
        using var stream = typeof(L).Assembly.GetManifestResourceStream("Donskikh.App.Localization.windows.json")!;
        var all = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream)!;
        Assert.True(all.Count > 250);
        var languages = L.All.Select(l => l.Code).Where(c => c != "ru").ToList();
        foreach (var (key, langs) in all)
        {
            var expected = Placeholder.Matches(key).Select(m => m.Value).Order().ToList();
            foreach (var code in languages)
            {
                Assert.True(langs.TryGetValue(code, out var text) && text.Length > 0, $"{key} → {code}");
                Assert.Equal(expected, Placeholder.Matches(text!).Select(m => m.Value).Order().ToList());
            }
        }
    }

    [Fact]
    public void TranslationsMergeMacCatalogAndOwnStrings()
    {
        Assert.Empty(L.Translations("ru"));
        var en = L.Translations("en");
        Assert.Equal("Menu ▾", en["Меню ▾"]);
        Assert.Equal("Keyboard shortcuts", en["Горячие клавиши"]);
        Assert.True(en.Count > 1000); // каталог Mac тоже на месте
        foreach (var code in L.All.Select(l => l.Code).Where(c => c != "ru"))
            Assert.True(L.Translations(code).ContainsKey("Меню ▾"), code);
    }

    [Theory]
    [InlineData("ru-RU", "ru")]
    [InlineData("en-US", "en")]
    [InlineData("zh-Hans-CN", "zh-Hans")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("pt-BR", "pt")]
    [InlineData("pl-PL", "en")]
    public void DefaultLanguageFollowsSystem(string system, string expected) =>
        Assert.Equal(expected, L.DefaultLanguage(system));
}

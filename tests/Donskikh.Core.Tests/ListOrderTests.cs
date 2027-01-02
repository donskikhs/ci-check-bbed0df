using System.Globalization;
using Donskikh.Core.Library;

namespace Donskikh.Core.Tests;

public sealed class ListOrderTests
{
    [Theory]
    [InlineData("Май", "маи")]
    [InlineData("Ма\u0438\u0306", "маи")] // имена файлов с Mac: «й» двумя знаками
    [InlineData("ЁЛКА Ўзбек Ї", "елка узбек і")]
    [InlineData("Beyoncé – Halo", "beyonce – halo")]
    [InlineData("ＡＢ", "ab")]
    [InlineData("", "")]
    public void FoldLikeOnMac(string text, string expected) => Assert.Equal(expected, TextFold.Fold(text));

    /// <summary>Оборванная пара из повреждённого тега не роняет поиск.</summary>
    [Fact]
    public void BrokenTextIsFolded() => Assert.Equal("\uFFFDe", TextFold.Fold((char)0xD83D + "é"));

    [Fact]
    public void TextOrder()
    {
        string[] names = ["Zebra", "Трек 10", "«Ария»", "трек 2", "Éclair", "007", "Ёлка", "Ива"];
        Assert.Equal(["«Ария»", "007", "Ёлка", "Ива", "трек 2", "Трек 10", "Éclair", "Zebra"],
            names.OrderBy(ListOrder.TextKey, StringComparer.Ordinal));
        Assert.Null(ListOrder.TextKey("  "));
        Assert.Equal(ListOrder.TextKey("Трек 2"), ListOrder.TextKey("ТРЕК 02"));
    }
}

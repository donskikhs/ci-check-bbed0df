using System.Text;

namespace Donskikh.Audio.Tests;

/// <summary>Файл пресетов эквалайзера — формат Mac: обмен в обе стороны, старые 10 полос, понятные ошибки.</summary>
public sealed class EqualizerPresetFileTests
{
    [Fact]
    public void RoundTripAndMacFormat()
    {
        var gains = Enumerable.Range(0, 30).Select(i => (float)Math.Round(Math.Sin(i) * 6, 1)).ToArray();
        var text = EqualizerPresetFile.Encode([new EqualizerPreset { Id = "u1", Name = "Клуб", Gains = gains, Preamp = -3 }]);
        Assert.Contains("\"format\": \"donskikh.equalizer-presets\"", text);
        Assert.Contains("Клуб", text); // кириллица без \u-экранирования, как у Mac
        var back = Assert.Single(EqualizerPresetFile.Decode(Encoding.UTF8.GetBytes(text)));
        Assert.Equal("Клуб", back.Name);
        Assert.Equal(gains, back.Gains);
        Assert.Equal(-3, back.Preamp);
        Assert.StartsWith("user-", back.Id);
    }

    [Fact]
    public void LegacyTenBandsAndForeignBandsAreConverted()
    {
        const string mac = """
            {"bandFrequencies":[31,62,125,250,500,1000,2000,4000,8000,16000],"format":"donskikh.equalizer-presets",
             "presets":[{"gains":[6,5.5,4.5,2.5,1,0,0,0,0,0],"name":"Бас","preamp":0},{"gains":[1],"name":"Битый"}],"version":1}
            """;
        var p = Assert.Single(EqualizerPresetFile.Decode(Encoding.UTF8.GetBytes(mac)));
        Assert.Equal(EqualizerPreset.BuiltIn.First(b => b.Id == "bass").Gains, p.Gains);

        const string three = """{"bandFrequencies":[100,1000,10000],"format":"donskikh.equalizer-presets","presets":[{"gains":[6,0,-6],"name":"X"}],"version":1}""";
        var r = Assert.Single(EqualizerPresetFile.Decode(Encoding.UTF8.GetBytes(three)));
        Assert.Equal(6, r.Gains[0]);
        Assert.Equal(0, r.Gains[16]); // 1 кГц
        Assert.Equal(-6, r.Gains[^1]);
        Assert.InRange(r.Gains[11], 0.5f, 3f); // между 100 Гц и 1 кГц — по логарифму
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("не json")]
    [InlineData("""{"bandFrequencies":[100],"format":"donskikh.equalizer-presets","presets":[],"version":1}""")]
    [InlineData("""{"bandFrequencies":[100],"format":"donskikh.equalizer-presets","presets":[{"gains":[1],"name":"A"}],"version":9}""")]
    public void BadFilesGiveReadableErrors(string json)
    {
        var ex = Assert.Throws<EqualizerPresetFile.ImportException>(() => EqualizerPresetFile.Decode(Encoding.UTF8.GetBytes(json)));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Fact]
    public void UniqueNamesGetNumbers() =>
        Assert.Equal("Бас 3", EqualizerPresetFile.UniqueName("Бас", new HashSet<string> { "бас", "бас 2" }));
}

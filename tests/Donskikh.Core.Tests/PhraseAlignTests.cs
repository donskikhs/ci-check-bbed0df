using Donskikh.Core.Mixing;

namespace Donskikh.Core.Tests;

/// <summary>Переходы «по строению» меняют треки на начале фразы обоих, а не посреди неё (Mac 1.1.18, PhraseAlign118Tests).</summary>
public class PhraseAlignTests
{
    // Строение настоящих треков (строка базы).
    private const string SuperFreak = "1|132.4391|0.8411|0.55|5|0.395|197.091|-1.0000|7.20|87777777777979888979797988897979797999778977887787989889889888988797979797999777978887887888898989888888887888640|99999999999999999999999999989998888888999999999999999999999999999998989898889888999999999999999999999999999861";
    private const string Abba = "1|134.0000|0.0430|1.00|0|0.000|223.848|-1.0000|7.30|7766767687887788887777779899899989987778788878888888787899989898998899989988777787888788888788879899898989987999899887677676|9999999999999999999999999999799999999999999999999999999999979899999999999999999999999999999999999999899999999999999999999999";
    private const string Marmalade = "1|120.1953|1.8473|0.80|4|0.139|228.182|-1.0000|5.50|7878988898878898888966688887999988979898989989788778887899888888999788889988988799997979899986958685868686879888740|9999999799979998989899998999999899989898799989899999999999999999998999999998998989789998989870885879796879887889898852";
    private const string HotStuff = "1|120.4776|0.5365|1.00|4|0.186|314.807|-1.0000|6.70|7778777888877878878798899898999988888898888788888887988998998889899889798988888988888888889888888898888989888888899888|9999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999999";
    private static MixStructure S(string text) => MixStructure.Parse(text)!;

    private static TransitionPlanner.StructuredJoin? Join(MixStructure a, MixStructure b, double outEnd, double inCue = 0, int bars = 0) =>
        TransitionPlanner.StructuredPlan(a, b, AutomixMode.Beatmatch, new AutomixSettings { IsEnabled = true, Mode = AutomixMode.Beatmatch, Bars = bars },
            outEnd, 0, inCue, a.BarLength, b.BarLength, clash: false, shaky: false);

    /// <summary>Такт смены у обоих отстоит от начала фразы на число, кратное 4.</summary>
    private static void AssertOnPhrases(TransitionPlanner.StructuredJoin plan, MixStructure a, MixStructure b)
    {
        foreach (var (s, start) in new[] { (a, plan.OutStart), (b, plan.InStart) })
        {
            var bar = (start - s.Downbeat) / s.BarLength + plan.LeadBars - s.PhraseBar;
            Assert.Equal(0, bar - Math.Round(bar / 4) * 4, 0.01);
        }
    }

    [Fact]
    public void IntroOfEightBarsIsNotSeven()
    {
        MixStructure a = S(SuperFreak), b = S(Abba);
        var plan = Join(a, b, 199.8)!;
        Assert.Equal(8, plan.LeadBars);
        Assert.Equal(b.Downbeat, plan.InStart, 0.01);
        AssertOnPhrases(plan, a, b);
    }

    [Fact]
    public void LoudStartGetsWholePhrase()
    {
        MixStructure a = S(Marmalade), b = S(HotStuff);
        var plan = Join(a, b, 231.4, 0.2)!;
        Assert.Equal(4, plan.LeadBars);
        Assert.Equal(b.Downbeat, plan.InStart, 0.01);
        AssertOnPhrases(plan, a, b);
    }

    /// <summary>Любое место выхода на громкость, фаза фразы и начало звучания: смена — на фразе, начало — не раньше звучания.</summary>
    [Fact]
    public void AlwaysOnPhrase()
    {
        var a = S(SuperFreak);
        var checkedPlans = 0;
        for (var loudFrom = 0; loudFrom <= 20; loudFrom++)
            for (var phase = 0; phase < 8; phase++)
                foreach (var cue in (double[])[0, 2.5, 9])
                    foreach (var (bars, end) in ((int, double)[])[(0, 199.8), (4, 201.6), (8, 198), (16, 194)])
                    {
                        var b = S(Abba);
                        b = b with { PhraseBar = phase, Bars = b.Bars.Select((_, i) => (byte)(i < loudFrom ? 3 : 8)).ToArray() };
                        if (Join(a, b, end, cue, bars) is not { } plan) continue;
                        checkedPlans++;
                        AssertOnPhrases(plan, a, b);
                        Assert.True(plan.InStart >= cue - 0.05 && plan.LeadBars >= 2);
                    }
        Assert.True(checkedPlans > 1000, $"{checkedPlans}");
    }

    [Fact]
    public void ShortenedLeadKeepsPhrase()
    {
        var a = S(SuperFreak);
        a = a with { Bars = a.Bars[..16], Bass = a.Bass[..16] };
        var b = S(Abba);
        var plan = Join(a, b, a.BarTime(16))!;
        Assert.True(plan.LeadBars < 8);
        AssertOnPhrases(plan, a, b);
    }
}

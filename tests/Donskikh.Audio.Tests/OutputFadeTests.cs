using Donskikh.Audio.Mixing;
using Donskikh.Core.Mixing;

namespace Donskikh.Audio.Tests;

/// <summary>Кнопка «Фейд»: звук выхода сходит на нет за заданное время, отмена возвращает его без щелчка.</summary>
public class OutputFadeTests
{
    private const int Rate = 48000;

    private static float[] Tone(double seconds, double hz = 440)
    {
        var data = new float[(int)(seconds * Rate) * 2];
        for (var i = 0; i < data.Length / 2; i++) data[i * 2] = data[i * 2 + 1] = 0.4f * (float)Math.Sin(2 * Math.PI * hz * i / Rate);
        return data;
    }

    private static DeckMixer Playing(double seconds = 20)
    {
        var mixer = new DeckMixer(prefetch: false);
        mixer.Active.Load(new ArraySource(Tone(seconds), 2, Rate));
        mixer.Active.Volume = 1;
        mixer.SetPlaying(true);
        Render(mixer, 0.5);
        return mixer;
    }

    private static float[] Render(DeckMixer mixer, double seconds, int block = 480)
    {
        var output = new float[(int)(seconds * Rate) * 2];
        for (var done = 0; done < output.Length / 2; done += block)
            mixer.Render(output.AsSpan(done * 2, Math.Min(block, output.Length / 2 - done) * 2), 2, Rate);
        return output;
    }

    private static double Rms(ReadOnlySpan<float> s) { var sum = 0.0; foreach (var v in s) sum += v * v; return Math.Sqrt(sum / Math.Max(1, s.Length)); }
    private static double Part(float[] all, double from, double to) => Rms(all.AsSpan((int)(from * Rate) * 2, (int)((to - from) * Rate) * 2));
    private static float Jump(float[] s) { var max = 0f; for (var i = 2; i < s.Length; i++) max = Math.Max(max, Math.Abs(s[i] - s[i - 2])); return max; }

    [Theory]
    [InlineData(FadeKind.Volume)]
    [InlineData(FadeKind.Filter)]
    [InlineData(FadeKind.Echo)]
    public void SoundGoesSilentInTheChosenTimeAndReportsOnce(FadeKind kind)
    {
        var mixer = Playing();
        var reached = 0;
        mixer.FadeReached += () => reached++;
        mixer.StartFade(kind, 2, 0.5, Rate);
        Assert.Equal(0, mixer.FadeProgress);
        var sound = Render(mixer, 1.9);
        Assert.Equal(0, reached);
        Assert.InRange(mixer.FadeProgress!.Value, 0.94, 0.96);
        Assert.True(Part(sound, 0, 0.1) > 0.1, "начинается с полного звука");
        Assert.True(Part(sound, 1.7, 1.9) < Part(sound, 0, 0.1) * 0.5, "к концу тише");
        Render(mixer, 0.2);
        var after = Render(mixer, 1);
        Assert.Equal(1, reached);
        Assert.All(after, v => Assert.True(Math.Abs(v) < 1e-4));
        Assert.Equal(1, mixer.FadeProgress);
    }

    [Fact]
    public void CancelledFadeReturnsSoundWithoutClick()
    {
        foreach (var kind in FadeCurves.All)
        {
            var mixer = Playing();
            var clean = Jump(Render(mixer, 0.2));
            mixer.StartFade(kind, 2, 0.5, Rate);
            Render(mixer, 1.5);
            mixer.ReleaseFade();
            Assert.Null(mixer.FadeProgress);
            var back = Render(mixer, 1);
            Assert.True(Jump(back) < clean * 2.5, $"{kind}: скачок {Jump(back)} против {clean}");
            Assert.InRange(Part(back, 0.8, 1), 0.27, 0.29);
        }
    }

    [Fact]
    public void PauseHoldsTheFade()
    {
        var mixer = Playing();
        mixer.StartFade(FadeKind.Volume, 2, 0, Rate);
        Render(mixer, 0.5);
        mixer.SetPlaying(false);
        Render(mixer, 0.5);
        var at = mixer.FadeProgress!.Value;
        Render(mixer, 3);
        Assert.Equal(at, mixer.FadeProgress!.Value, 6);
        mixer.DropFade();
        Assert.Null(mixer.FadeProgress);
    }

    [Fact]
    public void FadeCoversBothTracksOfARunningTransition()
    {
        var mixer = Playing();
        mixer.Standby.Load(new ArraySource(Tone(20, 300), 2, Rate));
        mixer.Standby.Volume = 1;
        mixer.StartTransition(new TransitionPlan { Mode = AutomixMode.Crossfade, OutStart = 0.6, InStart = 0, Duration = 6, IncomingRate = 1 });
        Render(mixer, 1);
        mixer.StartFade(FadeKind.Volume, 1, 0, Rate);
        Render(mixer, 1.1);
        Assert.All(Render(mixer, 0.5), v => Assert.True(Math.Abs(v) < 1e-4));
    }
}

using Donskikh.Audio.Mixing;
using Donskikh.Core.Mixing;

namespace Donskikh.Audio.Tests;

internal sealed class ArraySource(float[] data, int channels, int rate) : IFrameSource
{
    private long _pos;
    public int Channels => channels;
    public int SampleRate => rate;
    public long LengthFrames => data.Length / channels;
    public int Read(Span<float> destination)
    {
        var n = (int)Math.Min(destination.Length / channels, LengthFrames - _pos);
        if (n <= 0) return 0;
        data.AsSpan((int)(_pos * channels), n * channels).CopyTo(destination);
        _pos += n;
        return n;
    }
    public void Seek(long frame) => _pos = Math.Clamp(frame, 0, LengthFrames);
    public void Dispose() { }
}

public class DeckMixerTests
{
    private const int Rate = 48000;

    /// <summary>Щелчки только в одном канале (0 — левый, 1 — правый) и тихий тон в обоих.</summary>
    private static float[] Clicks(double bpm, double seconds, double first, int channel)
    {
        var n = (int)(seconds * Rate);
        var data = new float[n * 2];
        for (var i = 0; i < n; i++) data[i * 2] = data[i * 2 + 1] = 0.02f * (float)Math.Sin(2 * Math.PI * 220 * i / Rate);
        for (var t = first; t < seconds - 0.05; t += 60 / bpm)
        {
            var at = (int)Math.Round(t * Rate);
            for (var k = 0; k < 96 && at + k < n; k++)
                data[(at + k) * 2 + channel] += 0.8f * (float)Math.Exp(-k / 20.0) * (k % 2 == 0 ? 1 : -1);
        }
        return data;
    }

    private static List<double> Onsets(float[] data, int channel, double from, double to, float threshold = 0.15f)
    {
        var result = new List<double>();
        var last = -100000;
        for (var i = (int)(from * Rate); i < Math.Min(data.Length / 2, (int)(to * Rate)); i++)
        {
            if (Math.Abs(data[i * 2 + channel]) > threshold && i - last > Rate / 10) { result.Add(i / (double)Rate); last = i; }
        }
        return result;
    }

    private static float[] RenderSeconds(DeckMixer mixer, double seconds, int block = 480)
    {
        var frames = (int)(seconds * Rate);
        var output = new float[frames * 2];
        for (var done = 0; done < frames; done += block)
        {
            var n = Math.Min(block, frames - done);
            mixer.Render(output.AsSpan(done * 2, n * 2), 2, Rate);
        }
        return output;
    }

    [Fact]
    public void PauseStopsIncomingDeckEvenAfterOutgoingHasEnded()
    {
        var mixer = new DeckMixer(prefetch: false);
        mixer.Active.Load(new ArraySource(Clicks(120, 1, 0.1, 0), 2, Rate));
        mixer.Standby.Load(new ArraySource(Clicks(120, 5, 0.1, 1), 2, Rate));
        mixer.SetPlaying(true);
        mixer.StartTransition(new TransitionPlan
        {
            Mode = AutomixMode.Crossfade, OutStart = 0.5, InStart = 0, Duration = 3, IncomingRate = 1,
        });
        RenderSeconds(mixer, 1.2);

        Assert.Equal(DeckState.Ended, mixer.Active.State);
        Assert.True(mixer.WantsToPlay);

        mixer.SetPlaying(false);
        var output = RenderSeconds(mixer, 0.2);
        Assert.False(mixer.WantsToPlay);
        Assert.All(output.Skip(output.Length / 2), sample => Assert.Equal(0f, sample));

        mixer.SetPlaying(true);
        Assert.Equal(DeckState.Ended, mixer.Active.State);
        Assert.True(mixer.Standby.WantsToPlay);
    }

    [Theory]
    [InlineData(AutomixMode.Beatmatch)]
    [InlineData(AutomixMode.BassSwap)]
    [InlineData(AutomixMode.Filter)]
    public void IncomingBeatsLandOnOutgoingBeats(AutomixMode mode)
    {
        var mixer = new DeckMixer(prefetch: false);
        mixer.Active.Load(new ArraySource(Clicks(120, 40, 0.1, 0), 2, Rate));
        mixer.Active.Volume = 1;
        mixer.Active.Play();
        mixer.Standby.Load(new ArraySource(Clicks(125, 40, 0.3, 1), 2, Rate));
        mixer.Standby.Volume = 1;
        object? started = null, finished = null;
        mixer.TransitionStarted += t => started = t;
        mixer.TransitionFinished += t => finished = t;
        // Переход с доли 10,1 с уходящего; новый — со своей доли 0,3 с, в темпе 120/125.
        var plan = new TransitionPlan { Mode = mode, OutStart = 10.1, InStart = 0.3, Duration = 16 * 0.5, IncomingRate = 120.0 / 125, BeatPeriod = 0.5 };
        mixer.StartTransition(plan, "B");
        var output = RenderSeconds(mixer, 20);
        Assert.Equal("B", started);
        Assert.Equal("B", finished);
        Assert.False(mixer.HasTransition);
        var limiter = Rate / 500 / (double)Rate; // постоянная задержка ограничителя
        var left = Onsets(output, 0, 9, 18.1);
        var right = Onsets(output, 1, 9, 18.1, threshold: 0.05f);
        // Новый трек вступил ровно в момент, когда уходящий дошёл до 10,1 с: его удары — на долях 10,1 + k × 0,5 с
        // (первые не слышны — громкость нового в начале перехода почти ноль).
        foreach (var r in right.Where(r => r < 18 - 0.05))
        {
            var k = Math.Round((r - limiter - 10.1) / 0.5);
            Assert.InRange(r - limiter - (10.1 + k * 0.5), -0.0005, 0.0005);
        }
        // Пока слышны оба, удары нового — на найденных ударах уходящего (±1 мс).
        foreach (var r in right.Where(r => r < 16))
        {
            var nearest = left.MinBy(l => Math.Abs(l - r));
            Assert.True(Math.Abs(nearest - r) < 0.001, $"удар нового {r:0.0000} с, ближайший уходящего {nearest:0.0000} с ({mode})");
        }
        Assert.True(right.Count(r => r < 18) >= 14, $"ударов нового: {right.Count}");
        // После перехода играет новый трек.
        Assert.Equal(DeckState.Playing, mixer.Active.State);
        Assert.InRange(mixer.Active.Tempo, 0.959, 0.961);
    }

    /// <summary>
    /// Видео тестера 02.12 («два трека играет»): пауза за миг до перехода — новый трек не вступает ни во время
    /// затухания паузы, ни после; продолжение — переход идёт как положено.
    /// </summary>
    [Fact]
    public void PauseRightBeforeTransitionDoesNotStartIncoming()
    {
        var mixer = new DeckMixer(prefetch: false);
        mixer.Active.Load(new ArraySource(Clicks(120, 20, 0.1, 0), 2, Rate));
        mixer.Active.Play();
        mixer.Standby.Load(new ArraySource(Clicks(120, 20, 0.1, 1), 2, Rate));
        mixer.StartTransition(new TransitionPlan { Mode = AutomixMode.Crossfade, OutStart = 2.1, InStart = 0, Duration = 3 }, "B");
        RenderSeconds(mixer, 2.09);
        mixer.Active.Pause(); // затухание паузы (30 мс) перекрывает место перехода (2,1 с)
        var paused = RenderSeconds(mixer, 3);
        Assert.Null(mixer.TransitionProgress);
        Assert.NotEqual(DeckState.Playing, mixer.Standby.State);
        Assert.Empty(Onsets(paused, 1, 0.5, 3, 0.3f));
        Assert.Empty(Onsets(paused, 0, 0.5, 3, 0.3f));
        mixer.Active.Play();
        RenderSeconds(mixer, 1);
        Assert.NotNull(mixer.TransitionProgress); // после продолжения переход начался
    }

    /// <summary>
    /// Аудит 08.12: пауза посреди начавшегося сведения дольше его остатка — переход стоит; после продолжения оба трека
    /// звучат дальше по кривой, а не новый сразу громко без старого. Подготовленная вторая дека — тишина.
    /// </summary>
    [Fact]
    public void PauseDuringTransitionFreezesIt()
    {
        var mixer = new DeckMixer(prefetch: false);
        mixer.Active.Load(new ArraySource(Sine(440, 30), 2, Rate));
        mixer.Active.Play();
        mixer.Standby.Load(new ArraySource(Sine(660, 30), 2, Rate));
        mixer.StartTransition(new TransitionPlan { Mode = AutomixMode.Crossfade, OutStart = 1, InStart = 0, Duration = 8 }, "B");
        RenderSeconds(mixer, 0.5);
        Assert.True(mixer.Standby.IsSilent, "подготовленная дека не звучит");
        RenderSeconds(mixer, 1.5); // переход идёт ~1 с
        var before = mixer.TransitionProgress;
        Assert.NotNull(before);
        var outgoing = mixer.Active;
        var incoming = mixer.Standby;
        outgoing.Pause();
        incoming.Pause();
        RenderSeconds(mixer, 10); // пауза дольше остатка перехода
        Assert.True(mixer.IsSilent);
        Assert.NotNull(mixer.TransitionProgress);
        Assert.InRange(mixer.TransitionProgress!.Value - before!.Value, 0, 0.02); // стоял (кроме 30 мс затухания)
        Assert.Same(outgoing, mixer.Active);
        outgoing.Play();
        incoming.Play();
        RenderSeconds(mixer, 1);
        Assert.NotNull(mixer.TransitionProgress); // продолжился, а не кончился за паузу
        Assert.Equal(DeckState.Playing, outgoing.State);
    }

    /// <summary>Оба трека перехода доиграли раньше его конца (короткие) — переход заканчивается, а не стоит вечно.</summary>
    [Fact]
    public void TransitionOfEndedDecksStillFinishes()
    {
        var mixer = new DeckMixer(prefetch: false);
        string? finished = null;
        mixer.TransitionFinished += tag => finished = tag as string;
        mixer.Active.Load(new ArraySource(Sine(440, 1.5), 2, Rate));
        mixer.Active.Play();
        mixer.Standby.Load(new ArraySource(Sine(660, 0.5), 2, Rate));
        mixer.StartTransition(new TransitionPlan { Mode = AutomixMode.Crossfade, OutStart = 1, InStart = 0, Duration = 8 }, "B");
        RenderSeconds(mixer, 10);
        Assert.Null(mixer.TransitionProgress);
        Assert.Equal("B", finished);
    }

    private static float[] Sine(double hz, double seconds, float amp = 0.5f)
    {
        var frames = (int)(seconds * Rate);
        var data = new float[frames * 2];
        for (var i = 0; i < frames; i++) data[2 * i] = data[2 * i + 1] = amp * (float)Math.Sin(2 * Math.PI * hz * i / Rate);
        return data;
    }

    private static float MaxStep(float[] output)
    {
        var max = 0f;
        for (var i = 2; i < output.Length; i += 2) max = Math.Max(max, Math.Abs(output[i] - output[i - 2]));
        return max;
    }

    /// <summary>
    /// Mac 1.1.15: «Вперёд» и перемотка посреди сведения — без щелчка. Раньше уходящий трек обрывался, а новый скачком
    /// становился громким; теперь оба затихают за 30 мс, новый продолжает с того же места и нарастает.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinishingTransitionMidwayHasNoClick(bool soft)
    {
        var mixer = new DeckMixer(prefetch: false);
        mixer.Active.Load(new ArraySource(Sine(233, 20), 2, Rate)); // не кратно 1 с — обрыв не на нуле синусоиды
        mixer.Active.Play();
        mixer.Standby.Load(new ArraySource(Sine(331, 20), 2, Rate));
        mixer.StartTransition(new TransitionPlan { Mode = AutomixMode.Crossfade, OutStart = 1, InStart = 0, Duration = 4 }, "B");
        var before = RenderSeconds(mixer, 2.0037, block: 64); // первая четверть перехода: звучат оба
        Assert.NotNull(mixer.TransitionProgress);
        var parts = new List<float>(before[^2..]);
        if (soft)
        {
            Assert.True(mixer.BeginFadeOut());
            for (var i = 0; i < 100 && !mixer.IsSilent; i++) parts.AddRange(RenderSeconds(mixer, 64.0 / Rate, block: 64));
            Assert.True(mixer.IsSilent);
        }
        mixer.FinishTransitionNow();
        if (soft) mixer.Active.Play();
        var incoming = mixer.Active;
        parts.AddRange(RenderSeconds(mixer, 0.2, block: 64));
        var step = MaxStep(parts.ToArray());
        if (soft)
        {
            Assert.True(step < 0.05f, $"скачок {step:0.000}");
            Assert.Equal(DeckState.Playing, incoming.State);
            Assert.InRange(incoming.Position.TotalSeconds, 1.0, 1.3); // новый — с того же места
        }
        else Assert.True(step > 0.1f, $"без затухания — щелчок ({step:0.000})"); // так было до правки
    }

    [Fact]
    public void CancelledTransitionKeepsOutgoingPlaying()
    {
        var mixer = new DeckMixer(prefetch: false);
        mixer.Active.Load(new ArraySource(Clicks(120, 20, 0.1, 0), 2, Rate));
        mixer.Active.Play();
        mixer.Standby.Load(new ArraySource(Clicks(120, 20, 0.1, 1), 2, Rate));
        mixer.StartTransition(new TransitionPlan { Mode = AutomixMode.Crossfade, OutStart = 5, InStart = 0, Duration = 3 }, "B");
        RenderSeconds(mixer, 2);
        mixer.CancelTransition();
        var output = RenderSeconds(mixer, 6);
        Assert.Empty(Onsets(output, 1, 0, 6, 0.3f));
        Assert.NotEmpty(Onsets(output, 0, 0, 6, 0.3f));
        Assert.Equal(DeckState.Empty, mixer.Standby.State);
    }

    [Fact]
    public void GlideReturnsTempoAndPositionStaysExact()
    {
        var deck = new Deck(prefetch: false);
        deck.Load(new ArraySource(Clicks(120, 60, 0.1, 0), 2, Rate));
        deck.Cue(TimeSpan.Zero);
        deck.SetTempo(1.06);
        deck.PlayNow();
        var buffer = new float[480 * 2];
        for (var i = 0; i < 100 * 10; i++) deck.Render(buffer, 2, Rate); // 10 с
        Assert.InRange(deck.Position.TotalSeconds, 10.6 - 0.002, 10.6 + 0.002);
        deck.GlideTempo(1, 4);
        for (var i = 0; i < 100 * 5; i++) deck.Render(buffer, 2, Rate); // 5 с: 4 с скольжения (в среднем 1,03) + 1 с
        Assert.Equal(1, deck.Tempo);
        // После возврата к темпу 1 звук продолжается с места, где реально было зерно растяжки (до ±10 мс от расчётного).
        Assert.InRange(deck.Position.TotalSeconds, 10.6 + 4 * 1.03 + 1 - 0.012, 10.6 + 4 * 1.03 + 1 + 0.012);
    }

    [Fact]
    public void LimiterKeepsPeaksBelowFullScale()
    {
        var limiter = new PeakLimiter();
        var data = new float[48000 * 2];
        for (var i = 0; i < 48000; i++) data[i * 2] = data[i * 2 + 1] = 1.6f * (float)Math.Sin(2 * Math.PI * 100 * i / 48000);
        limiter.Process(data, 2, 48000);
        Assert.True(data.Max(MathF.Abs) <= 1f);
        var quiet = new float[4800 * 2];
        for (var i = 0; i < 4800; i++) quiet[i * 2] = 0.5f * (float)Math.Sin(i * 0.01);
        var copy = (float[])quiet.Clone();
        var fresh = new PeakLimiter();
        fresh.Process(quiet, 2, 48000);
        // Тихий сигнал — без изменений, только задержка 2 мс.
        for (var i = 96; i < 4800; i++) Assert.Equal(copy[(i - 96) * 2], quiet[i * 2]);
    }
}

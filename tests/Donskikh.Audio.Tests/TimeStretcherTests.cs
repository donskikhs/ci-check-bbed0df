using Donskikh.Audio.Mixing;

namespace Donskikh.Audio.Tests;

public class TimeStretcherTests
{
    private const int Rate = 48000;

    /// <summary>Щелчки (короткие пачки) на каждую долю + тихий тон: по ним видно, где доли после растяжки.</summary>
    internal static float[] ClickTrack(double bpm, double seconds, int channels = 2, double first = 0.1)
    {
        var n = (int)(seconds * Rate);
        var data = new float[n * channels];
        for (var i = 0; i < n; i++)
        {
            var v = 0.05f * (float)Math.Sin(2 * Math.PI * 330 * i / Rate);
            for (var c = 0; c < channels; c++) data[i * channels + c] = v;
        }
        for (var t = first; t < seconds - 0.05; t += 60 / bpm)
        {
            var at = (int)Math.Round(t * Rate);
            for (var k = 0; k < 96 && at + k < n; k++)
            {
                var v = 0.9f * (float)Math.Exp(-k / 20.0) * (k % 2 == 0 ? 1 : -1);
                for (var c = 0; c < channels; c++) data[(at + k) * channels + c] += v;
            }
        }
        return data;
    }

    internal static List<double> Onsets(float[] data, int channels, double threshold = 0.5)
    {
        var result = new List<double>();
        var frames = data.Length / channels;
        var last = -100000;
        for (var i = 0; i < frames; i++)
        {
            if (Math.Abs(data[i * channels]) > threshold && i - last > Rate / 10)
            {
                result.Add(i / (double)Rate);
                last = i;
            }
        }
        return result;
    }

    private static float[] Run(TimeStretcher s, float[] input, int channels, int outFrames)
    {
        var pos = 0;
        var output = new float[outFrames * channels];
        var done = 0;
        while (done < outFrames)
        {
            var n = Math.Min(512, outFrames - done);
            var got = s.Render(output.AsSpan(done * channels), n, (dst, frames) =>
            {
                var k = Math.Min(frames, input.Length / channels - pos);
                if (k <= 0) return 0;
                input.AsSpan(pos * channels, k * channels).CopyTo(dst);
                pos += k;
                return k;
            });
            if (got == 0) break;
            done += got;
        }
        return output;
    }

    [Fact]
    public void RateOneKeepsSoundUnchanged()
    {
        var input = ClickTrack(120, 5);
        var output = Run(new TimeStretcher(2, Rate), input, 2, 4 * Rate);
        var maxError = 0f;
        for (var i = 0; i < output.Length; i++) maxError = Math.Max(maxError, Math.Abs(output[i] - input[i]));
        Assert.True(maxError < 1e-5f, $"отличие {maxError}");
    }

    [Theory]
    [InlineData(1.05)]
    [InlineData(0.93)]
    public void BeatsFollowNewTempoWithoutDrift(double rate)
    {
        var input = ClickTrack(120, 40);
        var stretcher = new TimeStretcher(2, Rate) { Rate = rate };
        var output = Run(stretcher, input, 2, (int)(30 * Rate));
        var onsets = Onsets(output, 2);
        var period = 0.5 / rate;
        Assert.True(onsets.Count > 50, $"щелчков {onsets.Count}");
        // Каждый щелчок — там, где он должен быть при новом темпе: не дальше 3 мс, без накопления к концу.
        Console.WriteLine($"rate {rate}: {onsets.Count} щелчков, ожидалось {(int)((30 - 0.1 / rate) / period) + 1}; первые: " + string.Join(", ", onsets.Take(12).Select((t, i) => $"{(t - (0.1 / rate + i * period)) * 1000:0.0}")));
        var worst = onsets.Select((t, i) => Math.Abs(t - (0.1 / rate + i * period))).Max();
        Assert.True(worst < 0.001, $"худшее отклонение {worst * 1000:0.0} мс");
        // Позиция во входе для следующего кадра — 30 с × темп.
        Assert.InRange(stretcher.Position / Rate, 30 * rate - 0.001, 30 * rate + 0.001);
    }

    [Fact]
    public void DrainContinuesInputSeamlessly()
    {
        var input = ClickTrack(120, 6);
        var stretcher = new TimeStretcher(2, Rate) { Rate = 1 };
        var pos = 0;
        int Pull(Span<float> dst, int frames)
        {
            var k = Math.Min(frames, input.Length / 2 - pos);
            input.AsSpan(pos * 2, k * 2).CopyTo(dst);
            pos += k;
            return k;
        }
        var head = new float[Rate * 2 * 2];
        stretcher.Render(head, Rate * 2, Pull);
        var tail = stretcher.Drain();
        // Звук «как есть» — продолжаем прямым чтением с того места, где остановился вход.
        var rest = new float[Rate * 2];
        var k2 = Pull(rest, Rate);
        var joined = head.Concat(tail).Concat(rest.Take(k2 * 2)).ToArray();
        var maxError = 0f;
        for (var i = 0; i < joined.Length; i++) maxError = Math.Max(maxError, Math.Abs(joined[i] - input[i]));
        Assert.True(maxError < 1e-5f, $"шов: {maxError}");
    }

    /// <summary>«Голос»: гармоники с плывущей высотой; удары — бочка, малый и хэт, слабее голоса в моменте.</summary>
    private static (float[] Voice, float[] Mix) VoiceAndDrums(double seconds)
    {
        var n = (int)(seconds * Rate);
        var random = new Random(7);
        var voice = new float[n];
        var mix = new float[n];
        double phase = 0;
        for (var i = 0; i < n; i++)
        {
            var t = i / (double)Rate;
            var pitch = 170 * (1 + 0.15 * Math.Sin(2 * Math.PI * 0.7 * t) + 0.02 * Math.Sin(2 * Math.PI * 5.5 * t));
            phase += 2 * Math.PI * pitch / Rate;
            double v = 0;
            for (var h = 1; h <= 12; h++) v += Math.Sin(h * phase + h * h) / h;
            voice[i] = (float)(0.12 * v);
            var beat = t % 0.5;
            var hit = 0.6 * Math.Sin(2 * Math.PI * 50 * beat) * Math.Exp(-beat * 9) + 0.4 * (random.NextDouble() * 2 - 1) * Math.Exp(-beat * 400);
            var hat = 0.12 * (random.NextDouble() * 2 - 1) * Math.Exp(-(t % 0.25) * 60);
            mix[i] = voice[i] + (float)(hit + hat);
        }
        return (voice, mix);
    }

    /// <summary>Отчёт a0cedb: при бит-сведении голос нового трека «троил» — на каждом ударе он 20 мс звучал поверх себя со сдвигом.</summary>
    [Theory]
    [InlineData(0.955)]
    [InlineData(0.984)]
    [InlineData(1.016)]
    [InlineData(1.065)]
    public void VoiceIsNotDoubledAndBeatsStayExact(double rate)
    {
        var (voice, mix) = VoiceAndDrums(20);
        var stereo = new float[mix.Length * 2];
        for (var i = 0; i < mix.Length; i++) stereo[2 * i] = stereo[2 * i + 1] = mix[i];
        double doubled = 0;
        var stretcher = new TimeStretcher(2, Rate) { Rate = rate };
        stretcher.Spliced = (from, to, fade) =>
        {
            if (fade == 0 || from == to || from + fade > voice.Length || to + fade > voice.Length) return;
            double a = 1e-9, b = 1e-9, ab = 0;
            for (var i = 0; i < fade; i++)
            {
                double x = voice[from + i], y = voice[to + i];
                a += x * x; b += y * y; ab += x * y;
            }
            if (ab / Math.Sqrt(a * b) < 0.5) doubled += fade / (double)Rate;
        };
        var seconds = 18 / rate;
        var output = Run(stretcher, stereo, 2, (int)(seconds * Rate));
        Assert.True(doubled / seconds < 0.020, $"голос двоится {doubled / seconds * 1000:0.0} мс в секунду");
        // Каждая бочка — на своём месте при новом темпе: лучшее совпадение 6 мс вокруг атаки.
        for (var beat = 1; beat < 34; beat++)
        {
            var source = beat * Rate / 2 - 20;
            var due = (int)(beat * 0.5 / rate * Rate) - 20;
            var best = double.NegativeInfinity;
            var at = 0;
            for (var d = -600; d <= 600; d++)
            {
                double dot = 0, energy = 1e-9;
                for (var i = 0; i < 300; i++) { double y = output[(due + d + i) * 2]; dot += mix[source + i] * y; energy += y * y; }
                if (dot / Math.Sqrt(energy) > best) { best = dot / Math.Sqrt(energy); at = d; }
            }
            Assert.True(Math.Abs(at) < Rate * 0.0025, $"удар {beat}: {at / 48.0:0.0} мс");
        }
    }

    /// <summary>Аккорд без ударных плохо похож сам на себя, и склейки выходят вынужденными: звук всё равно без разрывов.</summary>
    [Theory]
    [InlineData(0.96)]
    [InlineData(1.04)]
    [InlineData(1.08)]
    public void ForcedSplicesDoNotClick(double rate)
    {
        var input = new float[12 * Rate];
        for (var i = 0; i < input.Length; i++)
            foreach (var f in new[] { 110, 220.3, 277.2, 329.6 }) input[i] += 0.1f * (float)Math.Sin(2 * Math.PI * f * i / Rate);
        var forced = 0;
        var stretcher = new TimeStretcher(1, Rate) { Rate = rate };
        stretcher.Spliced = (_, _, fade) => { if (fade is > 0 and < 960) forced++; };
        var output = Run(stretcher, input, 1, (int)(10 / rate * Rate));
        Assert.True(forced > 0, "вынужденных склеек не было — проверять нечего");
        Assert.True(Jump(output) < 1.5 * Jump(input), $"щелчок: скачок {Jump(output):0.000}, во входе {Jump(input):0.000}");

        static double Jump(float[] x) { var worst = 0f; for (var i = 1; i < x.Length; i++) worst = Math.Max(worst, Math.Abs(x[i] - x[i - 1])); return worst; }
    }

    /// <summary>Тихий хэт над громким басом: короткую склейку он не закрыл бы — её и нет.</summary>
    [Fact]
    public void QuietHatDoesNotBreakBass()
    {
        var random = new Random(3);
        var input = new float[10 * Rate];
        for (var i = 0; i < input.Length; i++)
            input[i] = 0.4f * (float)Math.Sin(2 * Math.PI * 52 * i / Rate) + 0.02f * (float)((random.NextDouble() * 2 - 1) * Math.Exp(-(i / (double)Rate % 0.25) * 80));
        var snaps = 0;
        var stretcher = new TimeStretcher(1, Rate) { Rate = 1.04 };
        stretcher.Spliced = (_, _, fade) => { if (fade is > 0 and <= 144) snaps++; };
        Run(stretcher, input, 1, 9 * Rate);
        Assert.Equal(0, snaps);
    }
}

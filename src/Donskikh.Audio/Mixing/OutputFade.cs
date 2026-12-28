using Donskikh.Core.Mixing;

namespace Donskikh.Audio.Mixing;

/// <summary>
/// Фейд всего выхода (обеих дек): считается в звуковом потоке шагами по 64 кадра, как кривые сведения. Дошёл до конца —
/// держит тишину, пока плеер не остановит трек; отменён — уровни возвращаются за 50 мс, без щелчка.
/// </summary>
internal sealed class OutputFade
{
    private const int Step = 64;
    private const double ReleaseSeconds = 0.05;

    private readonly DeckEffects _effects;
    private readonly FadeKind _kind;
    private readonly int _channels;
    private readonly long _length, _releaseLength;
    private long _elapsed, _released;
    private DeckLevels _level = DeckLevels.Neutral, _releaseFrom;
    private bool _reported;

    public OutputFade(FadeKind kind, double seconds, double beatPeriod, int channels, int rate)
    {
        _kind = kind;
        _channels = channels;
        _length = Math.Max(1, (long)(seconds * rate));
        _releaseLength = Math.Max(1, (long)(ReleaseSeconds * rate));
        _effects = new DeckEffects(channels, rate);
        _effects.SetEcho(beatPeriod);
    }

    public bool Releasing { get; private set; }
    public bool Reached => !Releasing && _elapsed >= _length;
    /// <summary>Уровни вернулись — обработка больше не нужна.</summary>
    public bool Released => Releasing && _released >= _releaseLength;
    public double Progress => Math.Min(1, _elapsed / (double)_length);

    public void Release()
    {
        if (Releasing) return;
        Releasing = true;
        _releaseFrom = _level;
    }

    /// <summary>Обработать готовый звук. true — фейд только что дошёл до тишины (один раз).</summary>
    public bool Process(Span<float> output, int channels)
    {
        if (channels != _channels)
        {
            // Моно-выход: без фильтров, только громкость.
            var before = _level.Volume;
            Advance(output.Length / channels);
            var frames = output.Length / channels;
            for (var i = 0; i < frames; i++)
            {
                var g = before + (_level.Volume - before) * (i + 1) / frames;
                for (var c = 0; c < channels; c++) output[i * channels + c] *= g;
            }
        }
        else
        {
            for (var done = 0; done < output.Length / channels;)
            {
                var n = Math.Min(Step, output.Length / channels - done);
                Advance(n);
                _effects.Target = _level;
                _effects.Process(output.Slice(done * channels, n * channels), n);
                done += n;
            }
        }
        if (!Reached || _reported) return false;
        _reported = true;
        return true;
    }

    private void Advance(int frames)
    {
        if (!Releasing)
        {
            _elapsed += frames;
            _level = FadeCurves.At(_kind, Progress);
            return;
        }
        _released += frames;
        var t = (float)Math.Min(1, _released / (double)_releaseLength);
        float To(float from, float to) => from + (to - from) * t;
        _level = t >= 1 ? DeckLevels.Neutral : new DeckLevels(To(_releaseFrom.Volume, 1), To(_releaseFrom.Dry, 1), 0,
            To(_releaseFrom.HighPass, 10), To(_releaseFrom.EchoWet, 0));
    }
}

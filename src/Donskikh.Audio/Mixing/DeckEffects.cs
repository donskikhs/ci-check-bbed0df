using Donskikh.Core.Mixing;

namespace Donskikh.Audio.Mixing;

/// <summary>
/// Обработка деки на время перехода — как цепочка узлов деки на Mac: громкость «сухого» сигнала → полка басов
/// 200 Гц (срез до −30 дБ) → фильтр высоких частот (Баттерворт 2-го порядка) → фильтр низких частот (Mac 1.1.5:
/// приглушить гармонию нового трека до точки смены) → эхо (задержка 3/4 доли,
/// обратная связь 55 %, в петле — фильтр 6 кГц, доля эха 0…100 %) → громкость деки.
/// Параметры плавно меняются внутри блока (без «ступенек»). Нейтральные уровни и затихшее эхо — звук идёт мимо, бит в бит.
/// </summary>
public sealed class DeckEffects
{
    private readonly int _channels;
    private readonly int _rate;
    private DeckLevels _current = DeckLevels.Neutral;
    private bool _initialized;

    private readonly Biquad[] _bass;
    private readonly Biquad[] _highPass;
    private readonly Biquad[] _lowPass;
    private float _bassDb, _hpHz, _lpHz;

    private float[] _delay;
    private int _delayWrite;
    private int _delayFrames;
    private readonly float[] _loopLowPass;
    private float _echoEnergy;
    private float _wet;

    public DeckEffects(int channels, int sampleRate)
    {
        _channels = channels;
        _rate = sampleRate;
        _bass = Enumerable.Range(0, channels).Select(_ => new Biquad()).ToArray();
        _highPass = Enumerable.Range(0, channels).Select(_ => new Biquad()).ToArray();
        _lowPass = Enumerable.Range(0, channels).Select(_ => new Biquad()).ToArray();
        _delay = new float[2 * sampleRate * channels + channels];
        _loopLowPass = new float[channels];
        SetEcho(0);
    }

    /// <summary>Эхо на 3/4 доли — «плывущий» хвост эхо-выхода (без сетки — 0,375 с). Как <c>setEcho</c> на Mac.</summary>
    public void SetEcho(double beatPeriod)
    {
        var seconds = beatPeriod > 0 ? Math.Min(beatPeriod * 0.75, 2) : 0.375;
        _delayFrames = Math.Clamp((int)Math.Round(seconds * _rate), 1, _delay.Length / _channels - 1);
    }

    /// <summary>Уровни, к которым придут параметры к концу следующего блока.</summary>
    public DeckLevels Target { get; set; } = DeckLevels.Neutral;

    /// <summary>Ничего не меняет: нейтральные уровни и эхо затихло.</summary>
    public bool IsIdle => _current == DeckLevels.Neutral && Target == DeckLevels.Neutral && _echoEnergy < 1e-10f;

    /// <summary>Сбросить хвост эха и фильтров (новый переход).</summary>
    public void Reset(DeckLevels levels)
    {
        _current = Target = levels;
        _initialized = false;
        Array.Clear(_delay);
        Array.Clear(_loopLowPass);
        _echoEnergy = 0;
        foreach (var b in _bass) b.Clear();
        foreach (var b in _highPass) b.Clear();
        foreach (var b in _lowPass) b.Clear();
    }

    public void Process(Span<float> buffer, int frames)
    {
        if (IsIdle) return;
        var from = _initialized ? _current : Target;
        var to = Target;
        _initialized = true;
        var ch = _channels;
        // Фильтры пересчитываются раз в блок (блоки по 64–512 кадров — изменения плавные на слух).
        var bassDb = to.BassCut;
        var hp = to.HighPass;
        if (Math.Abs(bassDb - _bassDb) > 0.01f) { foreach (var b in _bass) b.LowShelf(_rate, 200, bassDb); _bassDb = bassDb; }
        if (Math.Abs(hp - _hpHz) > 0.01f) { foreach (var b in _highPass) b.HighPass(_rate, Math.Max(hp, 10)); _hpHz = hp; }
        var useBass = Math.Abs(bassDb) >= 0.01f || Math.Abs(from.BassCut) >= 0.01f;
        var useHp = hp > 25 || from.HighPass > 25;
        var lp = to.LowPass;
        var useLp = lp < 19_000 || from.LowPass < 19_000;
        if (useLp && Math.Abs(lp - _lpHz) > 0.5f) { foreach (var b in _lowPass) b.LowPass(_rate, Math.Max(Math.Min(lp, 20_000), 200)); _lpHz = lp; }
        var echoOn = to.EchoWet > 0.01f || from.EchoWet > 0.01f || _echoEnergy > 1e-10f;
        var len = _delay.Length / ch;
        // Фильтр в петле эха ~6 кГц (как lowPassCutoff у AVAudioUnitDelay).
        var lpK = (float)(1 - Math.Exp(-2 * Math.PI * 6000 / _rate));
        float energy = 0;
        for (var i = 0; i < frames; i++)
        {
            var t = frames > 1 ? (float)i / (frames - 1) : 1f;
            var dry = from.Dry + (to.Dry - from.Dry) * t;
            var vol = from.Volume + (to.Volume - from.Volume) * t;
            var wet = (from.EchoWet + (to.EchoWet - from.EchoWet) * t) / 100f;
            for (var c = 0; c < ch; c++)
            {
                var k = i * ch + c;
                var x = buffer[k] * dry;
                if (useBass) x = _bass[c].Process(x);
                if (useHp) x = _highPass[c].Process(x);
                if (useLp) x = _lowPass[c].Process(x);
                if (echoOn)
                {
                    var read = (_delayWrite - _delayFrames + len) % len;
                    var echo = _delay[read * ch + c];
                    _loopLowPass[c] += lpK * (echo - _loopLowPass[c]);
                    _delay[_delayWrite * ch + c] = x + 0.55f * _loopLowPass[c];
                    energy += echo * echo;
                    x = x * (1 - wet) + echo * wet;
                }
                buffer[k] = x * vol;
            }
            if (echoOn) _delayWrite = (_delayWrite + 1) % len;
        }
        _echoEnergy = echoOn ? energy / Math.Max(frames * ch, 1) : 0;
        // Эхо уже не слышно — хвост сбрасывается, чтобы обработка выключилась.
        if (to.EchoWet <= 0.01f && _echoEnergy < 1e-10f && echoOn) { Array.Clear(_delay); Array.Clear(_loopLowPass); _echoEnergy = 0; }
        _current = to;
        _wet = to.EchoWet;
    }

    /// <summary>Биквадратный фильтр (формулы RBJ).</summary>
    private sealed class Biquad
    {
        private double _b0 = 1, _b1, _b2, _a1, _a2, _z1, _z2;

        public void Clear() { _z1 = _z2 = 0; }

        public void LowShelf(double rate, double freq, double gainDb)
        {
            var a = Math.Pow(10, gainDb / 40);
            var w = 2 * Math.PI * freq / rate;
            var cos = Math.Cos(w);
            var alpha = Math.Sin(w) / 2 * Math.Sqrt(2); // наклон S = 1
            var sq = 2 * Math.Sqrt(a) * alpha;
            var a0 = (a + 1) + (a - 1) * cos + sq;
            Set((a * ((a + 1) - (a - 1) * cos + sq)) / a0, (2 * a * ((a - 1) - (a + 1) * cos)) / a0,
                (a * ((a + 1) - (a - 1) * cos - sq)) / a0, (-2 * ((a - 1) + (a + 1) * cos)) / a0,
                ((a + 1) + (a - 1) * cos - sq) / a0);
        }

        public void HighPass(double rate, double freq)
        {
            var w = 2 * Math.PI * Math.Min(freq, rate * 0.45) / rate;
            var cos = Math.Cos(w);
            var alpha = Math.Sin(w) / (2 * Math.Sqrt(0.5));
            var a0 = 1 + alpha;
            Set((1 + cos) / 2 / a0, -(1 + cos) / a0, (1 + cos) / 2 / a0, -2 * cos / a0, (1 - alpha) / a0);
        }

        public void LowPass(double rate, double freq)
        {
            var w = 2 * Math.PI * Math.Min(freq, rate * 0.45) / rate;
            var cos = Math.Cos(w);
            var alpha = Math.Sin(w) / (2 * Math.Sqrt(0.5));
            var a0 = 1 + alpha;
            Set((1 - cos) / 2 / a0, (1 - cos) / a0, (1 - cos) / 2 / a0, -2 * cos / a0, (1 - alpha) / a0);
        }

        private void Set(double b0, double b1, double b2, double a1, double a2) { _b0 = b0; _b1 = b1; _b2 = b2; _a1 = a1; _a2 = a2; }

        public float Process(float x)
        {
            var y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return (float)y;
        }
    }
}

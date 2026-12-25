namespace Donskikh.Audio.Mixing;

/// <summary>
/// Смена темпа без смены высоты тона. Звук идёт как есть, кусками входа; расхождение с новым темпом убирают склейки:
/// <list type="bullet">
/// <item>между ударами — плавная (20 мс) и только туда, где звук совпадает сам с собой (голос не двоится);</item>
/// <item>перед ударом — короткая (3 мс), если он прозвучал бы не вовремя: её закрывает сам удар, и доли двух треков не расходятся.</item>
/// </list>
/// Раньше (до 0.19.9) зерно с ударом накладывалось 20 мс на что придётся — голос на каждом ударе «троил» (отчёт a0cedb).
/// Номинальное место во входе считается без накопления ошибки. При темпе 1 вход выходит бит в бит; переход обратно на
/// прямое воспроизведение (<see cref="Drain"/>) — без потерь и повторов.
/// </summary>
public sealed class TimeStretcher
{
    /// <summary>Откуда брать звук обычной скорости (кадры, перемежающиеся каналы); вернуть сколько выдано.</summary>
    public delegate int Pull(Span<float> destination, int frames);

    private readonly int _channels;
    private readonly int _hop;      // наибольший шаг вывода и длина плавной склейки, кадры
    private readonly int _seek;     // звук расходится с номинальным местом не больше, кадры
    private readonly int _snap;     // короткая склейка перед ударом, кадры
    private readonly int _close;    // расхождение, которое не слышно, кадры

    // Вход: кадры с номерами [_inBase, _inBase + _inCount).
    private float[] _in;
    private float[] _voice;   // те же кадры: моно без баса — по нему ищется сходство (бас похож на себя почти везде и прячет голос)
    private float[] _bright;  // те же кадры: верх — по нему видны удары, даже когда их накрывает голос
    private readonly double _lowCut, _brightCut;
    private double _low1, _low2, _bright1, _bright2;
    private long _inBase;
    private int _inCount;
    private bool _inputEnded;

    // Выход: готовые кадры текущего шага.
    private readonly float[] _ready;
    private int _readyPos;
    private int _readyCount;

    private double _nominal;  // номинальное место следующего шага (кадр входа)
    private long _read;       // откуда звук идёт на самом деле (кадр входа)
    private double _segmentNominal; // номинальное место во входе для первого кадра текущего шага
    private double _segmentRate = 1;
    private readonly float[] _mono;
    private readonly float[] _reference;

    /// <param name="startFrame">Номер кадра входа, с которого начинается звук (позиция в обычной шкале).</param>
    public TimeStretcher(int channels, int sampleRate, long startFrame = 0)
    {
        _channels = channels;
        _hop = Math.Max(64, (int)Math.Round(sampleRate * 0.020));
        _seek = Math.Max(16, (int)Math.Round(sampleRate * 0.010));
        _snap = Math.Max(16, (int)Math.Round(sampleRate * 0.003));
        _close = Math.Max(4, (int)Math.Round(sampleRate * 0.0005));
        _in = new float[(_hop * 8 + _seek * 4) * channels];
        _voice = new float[_in.Length / channels];
        _bright = new float[_voice.Length];
        _lowCut = 1 - Math.Exp(-2 * Math.PI * 180 / sampleRate);
        _brightCut = 1 - Math.Exp(-2 * Math.PI * 4000 / sampleRate);
        _ready = new float[_hop * channels];
        _mono = new float[_hop + 2 * _seek + 1];
        _reference = new float[_hop];
        Reset(startFrame);
    }

    /// <summary>Темп: кадров входа на кадр выхода (1,05 — на 5 % быстрее). Меняется на ходу, со следующего шага.</summary>
    public double Rate { get; set; } = 1;

    /// <summary>Номер кадра входа, который звучит в следующем выданном кадре (номинальная шкала — точная, без накопления).</summary>
    public double Position => _segmentNominal + _readyPos * _segmentRate;

    /// <summary>Сколько кадров входа уже взято, но ещё не прозвучало (для перевода позиции чтения в позицию звучания).</summary>
    public double Lookahead => _inBase + _inCount - Position;

    public void Reset(long startFrame)
    {
        _inBase = startFrame;
        _inCount = 0;
        _inputEnded = false;
        _readyPos = 0;
        _readyCount = 0;
        _read = startFrame;
        _segmentNominal = startFrame;
        _segmentRate = 1;
        _nominal = startFrame;
        _low1 = _low2 = _bright1 = _bright2 = 0;
        _onsets.Clear();
        _detectPos = long.MinValue;
        _energyCount = 0;
        _lastOnset = -1_000_000_000;
    }

    /// <summary>Выдать <paramref name="frames"/> кадров; меньше — вход кончился.</summary>
    public int Render(Span<float> output, int frames, Pull pull)
    {
        var done = 0;
        while (done < frames)
        {
            if (_readyPos >= _readyCount && !NextSegment(pull)) break;
            var n = Math.Min(frames - done, _readyCount - _readyPos);
            _ready.AsSpan(_readyPos * _channels, n * _channels).CopyTo(output.Slice(done * _channels, n * _channels));
            _readyPos += n;
            done += n;
        }
        return done;
    }

    /// <summary>
    /// Переход на прямое воспроизведение: всё, что уже взято из входа, выдаётся так, чтобы следующий кадр
    /// входа шёл сразу за последним выданным (при темпе 1 — без шва). Возвращает кадры для вывода до прямого чтения.
    /// </summary>
    public float[] Drain()
    {
        var list = new List<float>();
        for (var i = _readyPos; i < _readyCount; i++)
            for (var c = 0; c < _channels; c++) list.Add(_ready[i * _channels + c]);
        for (var at = Math.Max(0, _read - _inBase); at < _inCount; at++)
            for (var c = 0; c < _channels; c++) list.Add(_in[at * _channels + c]);
        Reset(_inBase + _inCount);
        return [.. list];
    }

    private bool NextSegment(Pull pull)
    {
        var rate = Math.Clamp(Rate, 0.5, 2.0);
        // Вперёд видно шаг, склейку после него и удар за ними.
        Ensure(Math.Max(_read, (long)_nominal) + _hop * 3 + _seek, pull);
        var end = _inBase + _inCount;
        if (_read >= end) return false;

        var target = _read;      // куда склеить; _read — никуда
        var fade = 0;
        var frames = _hop;
        if (NextOnset(rate) is { } onset)
        {
            // Удар прозвучал бы не вовремя: перейти на нужное место перед самой атакой — и там, и тут она ещё не началась.
            var due = (onset - _nominal) / rate;
            var before = (int)Math.Min(due, onset - _read) - DetectGuard;
            if (before - _snap > 0) frames = Math.Min(_hop, before - _snap);
            else
            {
                fade = frames = Math.Clamp(before, DetectGuard, _snap);
                target = onset - (long)Math.Round(due);
            }
        }
        if (fade == 0 && frames == _hop && BestStart(rate) is var (better, alike))
        {
            target = better;
            fade = alike ? _hop : _snap * 2; // непохожее вместе — как можно короче
        }
        target = Math.Clamp(target, _inBase, end - 1);

        for (var i = 0; i < frames; i++)
        {
            var w = i < fade ? (float)(0.5 - 0.5 * Math.Cos(Math.PI * (i + 0.5) / fade)) : 1f; // склейка кончилась — звук уже на новом месте
            for (var c = 0; c < _channels; c++)
            {
                var x = Sample(_read + i, c);
                _ready[i * _channels + c] = fade == 0 ? x : x + (Sample(target + i, c) - x) * w;
            }
        }
        Spliced?.Invoke(_read, target, fade);
        _segmentNominal = _nominal;
        _segmentRate = rate;
        _read = target + frames;
        _nominal += frames * rate;
        _readyPos = 0;
        _readyCount = frames;
        Trim(Math.Min(_read, (long)Math.Floor(_nominal) - _seek) - _hop);
        return true;
    }

    /// <summary>Для проверок: откуда звук шёл, куда перешёл и за сколько кадров (0 — без склейки).</summary>
    internal Action<long, long, int>? Spliced { get; set; }

    // ── Удары ──
    private readonly List<(long Frame, double Strength)> _onsets = [];
    private long _detectPos = long.MinValue;
    private readonly double[] _energyHistory = new double[8];
    private int _energyCount;
    private long _lastOnset = -1_000_000_000;
    private const int DetectBlock = 48;
    /// <summary>Запас до атаки: место удара известно с точностью до нескольких кадров.</summary>
    private const int DetectGuard = 12;

    /// <summary>Ближайший удар впереди, который без склейки прозвучит не вовремя.</summary>
    private long? NextOnset(double rate)
    {
        foreach (var (frame, _) in _onsets)
        {
            if (frame < _read + DetectGuard) continue; // уже звучит
            if (!Covers(frame)) continue;
            var late = frame - _read - (frame - _nominal) / rate;
            return Math.Abs(late) > _close ? frame : null;
        }
        return null;
    }

    /// <summary>
    /// Удар закроет короткую склейку: с ним весь звук (а не только верх) заметно громче, чем до него. Тихий хэт над громким
    /// басом не закрывает — сбой фазы баса был бы слышен, а разницу в несколько миллисекунд у такого хэта не слышно.
    /// </summary>
    private bool Covers(long frame)
    {
        double before = 1e-9, after = 0;
        for (var i = 1; i <= _hop * 2 / 5; i++)
        {
            double a = Full(frame - DetectGuard - i), b = Full(frame + i);
            before += a * a;
            after += b * b;
        }
        return after > before * 1.5;

        double Full(long at) => _channels == 1 ? Sample(at, 0) : (Sample(at, 0) + Sample(at, 1)) * 0.5;
    }

    private bool OnsetBetween(long from, long to)
    {
        foreach (var (frame, _) in _onsets) if (frame >= from && frame < to) return true;
        return false;
    }

    /// <summary>Поиск ударов во взятом входе: энергия блока 1 мс резко выше средней за предыдущие 8 мс.</summary>
    private void DetectOnsets()
    {
        if (_detectPos == long.MinValue) _detectPos = _inBase;
        var end = _inBase + _inCount;
        while (_detectPos + DetectBlock <= end)
        {
            double e = 0;
            float peak = 0;
            for (var i = 0; i < DetectBlock; i++)
            {
                var x = At(_bright, _detectPos + i);
                e += x * x;
                peak = MathF.Max(peak, MathF.Abs(x));
            }
            double avg = 0;
            for (var k = 0; k < _energyCount; k++) avg += _energyHistory[k];
            avg = _energyCount > 0 ? avg / _energyCount : e;
            if (_energyCount == _energyHistory.Length && e > 8 * avg + 1e-7 && e > 1e-6 * DetectBlock
                && _detectPos - _lastOnset > _hop)
            {
                // Точное место — первый отсчёт блока, громче трети его пика.
                var at = _detectPos;
                for (var i = 0; i < DetectBlock; i++)
                    if (MathF.Abs(At(_bright, _detectPos + i)) > peak * 0.33f) { at = _detectPos + i; break; }
                _onsets.Add((at, e / Math.Max(avg, 1e-12)));
                _lastOnset = at;
            }
            if (_energyCount < _energyHistory.Length) _energyHistory[_energyCount++] = e;
            else
            {
                Array.Copy(_energyHistory, 1, _energyHistory, 0, _energyHistory.Length - 1);
                _energyHistory[^1] = e;
            }
            _detectPos += DetectBlock;
        }
        _onsets.RemoveAll(o => o.Frame < _inBase);
    }

    /// <summary>
    /// Место ближе к номинальному, где звук продолжает нынешний так же (нормированная корреляция); null — пока идти дальше
    /// как есть. Чем больше расхождение, тем меньше требуется сходства; на границе (<see cref="_seek"/>) берётся лучшее.
    /// </summary>
    private (long Start, bool Alike)? BestStart(double rate)
    {
        var nominal = (long)Math.Round(_nominal);
        // Расхождение к концу шага: на границу надо попасть склейкой, а не перейти её.
        var off = Math.Max(Math.Abs(_read - _nominal), Math.Abs(_read + _hop - (_nominal + _hop * rate)));
        if (off <= _close * 2) return null;
        var forced = off >= _seek;
        var lo = Math.Max(nominal - _seek, _inBase);
        var hi = Math.Min(nominal + _seek, _inBase + _inCount - _hop);
        if (hi <= lo) return null;
        // Удар внутри плавной склейки прозвучал бы дважды.
        if (OnsetBetween(Math.Min(_read, lo), Math.Max(_read, hi) + _hop) && !forced) return null;
        var len = _hop;
        var reference = _reference;
        double power = 1e-9;
        for (var i = 0; i < len; i++) reference[i] = At(_voice, _read + i);
        for (var i = 0; i < len; i += 2) power += reference[i] * reference[i];
        var origin = lo;
        var span = (int)(hi - lo) + len;
        for (var i = 0; i < span; i++) _mono[i] = At(_voice, origin + i);
        double Likeness(long s)
        {
            var o = (int)(s - origin);
            double dot = 0, energy = 1e-9;
            for (var i = 0; i < len; i += 2)
            {
                var x = _mono[o + i];
                dot += x * reference[i];
                energy += x * x;
            }
            return dot / Math.Sqrt(energy * power);
        }
        double Score(long s) => Likeness(s) - 0.1 * Math.Abs(s - _nominal) / _seek;
        // Место должно быть заметно ближе к номинальному, чем нынешнее.
        var reach = Math.Max(_close, Math.Abs(_read - _nominal) - _close * 2);
        lo = Math.Max(lo, (long)Math.Ceiling(_nominal - reach));
        hi = Math.Min(hi, (long)Math.Floor(_nominal + reach));
        if (hi < lo) return null;
        var best = lo;
        var bestScore = double.NegativeInfinity;
        for (var s = lo; s <= hi; s += 8)
        {
            var v = Score(s);
            if (v > bestScore) { bestScore = v; best = s; }
        }
        var coarse = best;
        for (var s = Math.Max(lo, coarse - 8); s <= Math.Min(hi, coarse + 8); s++)
        {
            var v = Score(s);
            if (v > bestScore) { bestScore = v; best = s; }
        }
        var alike = Likeness(best);
        return forced || alike >= 0.95 - 0.2 * off / _seek ? (best, alike > 0.6) : null;
    }

    private float At(float[] band, long frame)
    {
        var at = frame - _inBase;
        return at < 0 || at >= _inCount ? 0f : band[at];
    }

    private float Sample(long frame, int channel)
    {
        var at = frame - _inBase;
        return at < 0 || at >= _inCount ? 0f : _in[at * _channels + channel];
    }

    /// <summary>Прочитать вход до кадра <paramref name="end"/> (не включая); false — вход кончился раньше.</summary>
    private bool Ensure(long end, Pull pull)
    {
        while (_inBase + _inCount < end && !_inputEnded)
        {
            var need = (int)(end - _inBase - _inCount);
            if ((_inCount + need) * _channels > _in.Length)
            {
                Array.Resize(ref _in, Math.Max(_in.Length * 2, (_inCount + need) * _channels));
                Array.Resize(ref _voice, _in.Length / _channels);
                Array.Resize(ref _bright, _voice.Length);
            }
            var got = pull(_in.AsSpan(_inCount * _channels, need * _channels), need);
            if (got <= 0) { _inputEnded = true; break; }
            Listen(_inCount, got);
            _inCount += got;
        }
        DetectOnsets();
        return _inBase + _inCount >= end;
    }

    /// <summary>Полосы для поиска сходства и ударов — по мере чтения входа.</summary>
    private void Listen(int from, int count)
    {
        for (var i = from; i < from + count; i++)
        {
            var x = _channels == 1 ? _in[i] : (_in[i * _channels] + _in[i * _channels + 1]) * 0.5f;
            _low1 += _lowCut * (x - _low1);
            var high = x - _low1;
            _low2 += _lowCut * (high - _low2);
            _voice[i] = (float)(high - _low2);
            _bright1 += _brightCut * (x - _bright1);
            var top = x - _bright1;
            _bright2 += _brightCut * (top - _bright2);
            _bright[i] = (float)(top - _bright2);
        }
    }

    /// <summary>Выбросить вход до кадра <paramref name="keepFrom"/>.</summary>
    private void Trim(long keepFrom)
    {
        var drop = (int)Math.Clamp(keepFrom - _inBase, 0, _inCount);
        if (drop < _hop * 4) return;
        Array.Copy(_in, drop * _channels, _in, 0, (_inCount - drop) * _channels);
        Array.Copy(_voice, drop, _voice, 0, _inCount - drop);
        Array.Copy(_bright, drop, _bright, 0, _inCount - drop);
        _inCount -= drop;
        _inBase += drop;
    }
}

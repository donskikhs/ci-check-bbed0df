namespace Donskikh.Audio;

/// <summary>Откуда пересчёт частоты берёт кадры (на деке — <see cref="PrefetchSource"/>).</summary>
public interface IFrameReader
{
    /// <summary>Читает кадры; 0 — сейчас нет (конец файла или ещё не готовы).</summary>
    int Read(Span<float> destination);
}

/// <summary>
/// Пересчёт частоты окном sinc (32 точки, при понижении частоты — больше, окно Блэкмана — Харриса, 256 фаз с интерполяцией).
/// Шаг (кадров источника на кадр вывода) можно менять на ходу — позже им же меняется темп
/// «как на виниле». При шаге ровно 1 кадры копируются без изменений (бит в бит).
/// Ошибка на синусе 1 кГц 44,1 → 48 кГц — ниже −90 дБ (см. тесты).
/// </summary>
public sealed class SincResampler
{
    private const int BaseHalf = 16;          // точек с каждой стороны при шаге ≤ 1
    private const int MaxHalf = 64;           // запас истории: шаг до ×4
    private const int Phases = 256;
    private int _half = BaseHalf;
    private int _taps = BaseHalf * 2;

    private readonly int _channels;
    private float[] _buf;
    private int _bufFrames;        // заполнено кадров в _buf
    private double _pos;           // позиция текущего кадра вывода в _buf (в кадрах)
    private long _bufStartFrame;   // номер кадра источника, лежащего в _buf[0]
    private int _realEnd = int.MaxValue; // где в _buf кончились настоящие кадры (после конца файла)
    private double _step = 1.0;
    private double _cutoff = 1.0;
    private float[] _table = [];

    public SincResampler(int channels)
    {
        _channels = channels;
        _buf = new float[8192 * channels];
        BuildTable(1.0);
        Reset(0);
    }

    /// <summary>Кадров источника на один кадр вывода (частота источника / частота вывода × темп).</summary>
    public double Step
    {
        get => _step;
        set
        {
            if (value <= 0 || double.IsNaN(value)) throw new ArgumentOutOfRangeException(nameof(value));
            _step = value;
            // При понижении частоты срезаем всё выше новой половины частоты — иначе будет наложение (алиасинг).
            // Фильтр растягивается вместе с шагом, чтобы подавление не ухудшалось.
            var cutoff = value > 1.0 ? 0.97 / value : 1.0;
            if (Math.Abs(cutoff - _cutoff) > 1e-6) BuildTable(cutoff);
        }
    }

    /// <summary>Номер кадра источника, который звучит в текущем кадре вывода (с дробной частью).</summary>
    public double SourcePosition => _bufStartFrame + _pos;

    /// <summary>Источник кончился и всё, что было, уже выведено.</summary>
    public bool Drained => _realEnd != int.MaxValue && _pos >= _realEnd;

    /// <summary>Сбросить историю (после перехода): следующий кадр источника — <paramref name="sourceFrame"/>.</summary>
    public void Reset(long sourceFrame)
    {
        Array.Clear(_buf, 0, (MaxHalf - 1) * _channels);
        _bufFrames = MaxHalf - 1;
        _pos = MaxHalf - 1;
        _bufStartFrame = sourceFrame - (MaxHalf - 1);
        _realEnd = int.MaxValue;
    }

    /// <summary>
    /// Выдаёт до <paramref name="frames"/> кадров в <paramref name="output"/> (каналы источника).
    /// <paramref name="sourceEnded"/> — источник кончился: недостающие кадры считаются тишиной,
    /// чтобы «хвост» фильтра доиграл. Возвращает число выданных кадров (меньше — нет данных или конец).
    /// </summary>
    public int Render(Span<float> output, int frames, IFrameReader reader, bool sourceEnded)
    {
        var ch = _channels;
        var produced = 0;
        while (produced < frames)
        {
            if (Drained) break;
            if (_bufFrames < (int)_pos + _half + 1 && !Fill((int)_pos + _half + 1, reader, sourceEnded)) break;
            var center = (int)_pos; // после Fill буфер мог сдвинуться

            var frac = _pos - center;
            var outSpan = output.Slice(produced * ch, ch);
            if (frac == 0 && _cutoff == 1.0)
            {
                _buf.AsSpan(center * ch, ch).CopyTo(outSpan);
            }
            else
            {
                var phase = frac * Phases;
                var p = (int)phase;
                var t = (float)(phase - p);
                var taps = _taps;
                var w0 = p * taps;
                var w1 = w0 + taps;
                var start = (center - (_half - 1)) * ch;
                for (var c = 0; c < ch; c++)
                {
                    float a = 0, b = 0;
                    var idx = start + c;
                    for (var j = 0; j < taps; j++, idx += ch)
                    {
                        var s = _buf[idx];
                        a += s * _table[w0 + j];
                        b += s * _table[w1 + j];
                    }
                    outSpan[c] = a + (b - a) * t;
                }
            }
            produced++;
            _pos += _step;
        }
        return produced;
    }

    /// <summary>Дочитывает источник так, чтобы в буфере было не меньше <paramref name="need"/> кадров.</summary>
    private bool Fill(int need, IFrameReader reader, bool sourceEnded)
    {
        var ch = _channels;
        // Сдвигаем буфер: старые кадры, которые фильтру уже не нужны, выбрасываем.
        var keepFrom = Math.Max(0, (int)_pos - (MaxHalf - 1));
        if (keepFrom > 0)
        {
            Array.Copy(_buf, keepFrom * ch, _buf, 0, (_bufFrames - keepFrom) * ch);
            _bufFrames -= keepFrom;
            _pos -= keepFrom;
            _bufStartFrame += keepFrom;
            if (_realEnd != int.MaxValue) _realEnd -= keepFrom;
            need -= keepFrom;
        }
        if (_buf.Length < (need + 4096) * ch) Array.Resize(ref _buf, (need + 4096) * 2 * ch);

        while (_bufFrames < need)
        {
            if (_realEnd != int.MaxValue)
            {
                // После конца файла — тишина для хвоста фильтра.
                _buf.AsSpan(_bufFrames * ch, (need - _bufFrames) * ch).Clear();
                _bufFrames = need;
                break;
            }
            // Читаем не больше нужного (+256 кадров): дека точно знает, какое место файла уже взято, —
            // петля и переход к метке срабатывают в нужный кадр, а не через сотни миллисекунд забранного наперёд.
            var room = Math.Min(_buf.Length / ch - _bufFrames, need - _bufFrames + 256);
            var got = reader.Read(_buf.AsSpan(_bufFrames * ch, room * ch));
            if (got > 0) { _bufFrames += got; continue; }
            if (!sourceEnded) return false; // данных пока нет — пробуем в следующий раз
            _realEnd = _bufFrames;
        }
        return true;
    }

    private void BuildTable(double cutoff)
    {
        _cutoff = cutoff;
        var half = Math.Min(MaxHalf, (int)Math.Ceiling(BaseHalf / cutoff));
        var taps = half * 2;
        var table = new float[(Phases + 1) * taps];
        for (var p = 0; p <= Phases; p++)
        {
            var frac = (double)p / Phases;
            double sum = 0;
            for (var j = 0; j < taps; j++)
            {
                var x = j - (half - 1) - frac;
                var v = cutoff * Sinc(cutoff * x) * Window(x / half);
                table[p * taps + j] = (float)v;
                sum += v;
            }
            // Единичное усиление на постоянном сигнале для каждой фазы.
            for (var j = 0; j < taps; j++) table[p * taps + j] = (float)(table[p * taps + j] / sum);
        }
        _table = table;
        _half = half;
        _taps = taps;
    }

    private static double Sinc(double x) => Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);

    private static double Window(double t)
    {
        if (t <= -1 || t >= 1) return 0;
        // Блэкман — Харрис, растянутый на [−1, 1].
        var a = Math.PI * t;
        return 0.35875 + 0.48829 * Math.Cos(a) + 0.14128 * Math.Cos(2 * a) + 0.01168 * Math.Cos(3 * a);
    }
}

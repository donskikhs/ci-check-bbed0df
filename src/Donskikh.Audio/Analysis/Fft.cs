namespace Donskikh.Audio.Analysis;

/// <summary>
/// Амплитудный спектр кадра с окном Ханна — как <c>FFTHelper</c> на Mac (vDSP): окно
/// <c>0,5·(1 − cos 2πn/N)</c>, и масштаб тот же, что у <c>vDSP_fft_zrip</c> (результат вдвое больше
/// математического ДПФ) — от масштаба зависит логарифм в огибающей атак, без этого темп и доли разошлись бы с Mac.
/// </summary>
public sealed class Fft
{
    private readonly int _n;
    private readonly double[] _window;
    private readonly double[] _re, _im;
    private readonly double[] _cos, _sin;
    private readonly int[] _bitReverse;

    public Fft(int size)
    {
        if (size < 4 || (size & (size - 1)) != 0) throw new ArgumentException("Размер — степень двойки", nameof(size));
        _n = size;
        _window = new double[size];
        for (var i = 0; i < size; i++) _window[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / size));
        _re = new double[size];
        _im = new double[size];
        _cos = new double[size / 2];
        _sin = new double[size / 2];
        for (var i = 0; i < size / 2; i++)
        {
            _cos[i] = Math.Cos(2 * Math.PI * i / size);
            _sin[i] = -Math.Sin(2 * Math.PI * i / size);
        }
        _bitReverse = new int[size];
        var bits = (int)Math.Log2(size);
        for (var i = 0; i < size; i++)
        {
            var r = 0;
            for (var b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
            _bitReverse[i] = r;
        }
    }

    public int Size => _n;

    /// <summary>Спектр <paramref name="input"/>[0..N) в <paramref name="output"/>[0..N/2) (2·|X[k]|, как у Accelerate).</summary>
    public void Magnitudes(ReadOnlySpan<float> input, Span<float> output)
    {
        for (var i = 0; i < _n; i++)
        {
            var j = _bitReverse[i];
            _re[j] = (float)(input[i] * _window[i]); // окно в float, как vDSP_vmul
            _im[j] = 0;
        }
        for (var size = 2; size <= _n; size <<= 1)
        {
            var half = size >> 1;
            var step = _n / size;
            for (var start = 0; start < _n; start += size)
            {
                for (var k = 0; k < half; k++)
                {
                    var wr = _cos[k * step];
                    var wi = _sin[k * step];
                    var a = start + k;
                    var b = a + half;
                    var tr = wr * _re[b] - wi * _im[b];
                    var ti = wr * _im[b] + wi * _re[b];
                    _re[b] = _re[a] - tr;
                    _im[b] = _im[a] - ti;
                    _re[a] += tr;
                    _im[a] += ti;
                }
            }
        }
        // Бин 0 у vDSP хранит постоянную составляющую и частоту Найквиста вместе.
        output[0] = (float)(2 * Math.Sqrt(_re[0] * _re[0] + _re[_n / 2] * _re[_n / 2]));
        for (var k = 1; k < _n / 2; k++) output[k] = (float)(2 * Math.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]));
    }
}

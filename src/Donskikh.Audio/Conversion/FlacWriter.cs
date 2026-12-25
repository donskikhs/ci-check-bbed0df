namespace Donskikh.Audio.Conversion;

/// <summary>
/// Кодировщик FLAC (16 или 24 бита — по исходному, как Mac 1.1.14; без потерь): блоки по 4096 кадров, для каждого канала — лучший из фиксированных
/// предсказателей 0…4 (или «как есть»), остатки — кодом Райса с разбиением. Свой, чтобы конвертер работал одинаково
/// на любой системе; проверяется чтением обратно бит в бит.
/// </summary>
public sealed class FlacWriter : IDisposable
{
    private const int BlockSize = 4096;
    private readonly Stream _stream;
    private readonly int _channels, _rate, _bits;
    private readonly int[][] _block;
    private int _filled;
    private long _frameNumber;
    private long _totalSamples;
    private int _minFrame = int.MaxValue, _maxFrame;

    public FlacWriter(Stream stream, int sampleRate, int channels, int bits = 16)
    {
        if (channels is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(channels));
        if (bits is not (16 or 24)) throw new ArgumentOutOfRangeException(nameof(bits));
        _stream = stream;
        _rate = sampleRate;
        _channels = channels;
        _bits = bits;
        _block = Enumerable.Range(0, channels).Select(_ => new int[BlockSize]).ToArray();
        _stream.Write("fLaC"u8);
        WriteStreamInfo();
    }

    /// <summary>Кадры float (перемежающиеся каналы) → 16 или 24 бита с ограничением.</summary>
    public void Write(ReadOnlySpan<float> interleaved)
    {
        var frames = interleaved.Length / _channels;
        var scale = 1 << (_bits - 1);
        for (var i = 0; i < frames; i++)
        {
            for (var c = 0; c < _channels; c++)
                _block[c][_filled] = (int)Math.Clamp(Math.Round(interleaved[i * _channels + c] * (double)scale), -scale, scale - 1);
            if (++_filled == BlockSize) Flush();
        }
    }

    private void Flush()
    {
        if (_filled == 0) return;
        var bits = new BitWriter();
        // Заголовок кадра: синхро 0xFFF8 (фиксированный размер блока), размер блока и частота — в конце заголовка.
        bits.Write(0xFFF8, 16);
        bits.Write(7, 4);          // размер блока: 16-битное число − 1 в конце заголовка
        bits.Write(0, 4);          // частота — из STREAMINFO
        bits.Write(_channels - 1, 4); // независимые каналы
        bits.Write(_bits == 24 ? 6 : 4, 3); // 16 или 24 бита
        bits.Write(0, 1);
        WriteUtf8(bits, _frameNumber);
        bits.Write(_filled - 1, 16);
        bits.Write(Crc8(bits.Bytes()), 8);
        for (var c = 0; c < _channels; c++) WriteSubframe(bits, _block[c], _filled, _bits);
        bits.AlignToByte();
        var bytes = bits.Bytes();
        var crc = Crc16(bytes);
        _stream.Write(bytes);
        _stream.WriteByte((byte)(crc >> 8));
        _stream.WriteByte((byte)crc);
        _minFrame = Math.Min(_minFrame, bytes.Length + 2);
        _maxFrame = Math.Max(_maxFrame, bytes.Length + 2);
        _totalSamples += _filled;
        _frameNumber++;
        _filled = 0;
    }

    private static void WriteSubframe(BitWriter bits, int[] x, int n, int width)
    {
        // Выбираем порядок фиксированного предсказателя с наименьшей суммой |остатков|.
        var bestOrder = 0;
        long bestSum = long.MaxValue;
        var residual = new int[n];
        for (var order = 0; order <= Math.Min(4, n - 1); order++)
        {
            long sum = 0;
            for (var i = order; i < n; i++) sum += Math.Abs(Residual(x, i, order));
            if (sum < bestSum) { bestSum = sum; bestOrder = order; }
        }
        for (var i = bestOrder; i < n; i++) residual[i] = Residual(x, i, bestOrder);
        // Тишина — постоянный подкадр.
        if (x.AsSpan(0, n).IndexOfAnyExcept(x[0]) < 0)
        {
            bits.Write(0, 1); bits.Write(0, 6); bits.Write(0, 1);
            bits.WriteSigned(x[0], width);
            return;
        }
        bits.Write(0, 1);
        bits.Write(0b001000 | bestOrder, 6); // FIXED
        bits.Write(0, 1);
        for (var i = 0; i < bestOrder; i++) bits.WriteSigned(x[i], width);
        WriteResidual(bits, residual, bestOrder, n);
    }

    private static int Residual(int[] x, int i, int order) => order switch
    {
        0 => x[i],
        1 => x[i] - x[i - 1],
        2 => x[i] - 2 * x[i - 1] + x[i - 2],
        3 => x[i] - 3 * x[i - 1] + 3 * x[i - 2] - x[i - 3],
        _ => x[i] - 4 * x[i - 1] + 6 * x[i - 2] - 4 * x[i - 3] + x[i - 4],
    };

    private static void WriteResidual(BitWriter bits, int[] residual, int order, int n)
    {
        // Порядок разбиения: блок делится на 2^p частей (у каждой свой параметр Райса); выбираем по оценке размера.
        var bestP = 0;
        long bestBits = long.MaxValue;
        for (var p = 0; p <= 6; p++)
        {
            if (n % (1 << p) != 0 || n >> p <= order) break;
            long total = 0;
            for (var part = 0; part < 1 << p; part++)
            {
                var (from, to) = Partition(part, p, n, order);
                total += 4 + RiceBits(residual, from, to, RiceParameter(residual, from, to));
            }
            if (total < bestBits) { bestBits = total; bestP = p; }
        }
        var wide = false;
        for (var part = 0; part < 1 << bestP && !wide; part++)
        {
            var (from, to) = Partition(part, bestP, n, order);
            wide = RiceParameter(residual, from, to) > 14;
        }
        bits.Write(wide ? 1 : 0, 2); // RICE или RICE2
        bits.Write(bestP, 4);
        for (var part = 0; part < 1 << bestP; part++)
        {
            var (from, to) = Partition(part, bestP, n, order);
            var k = RiceParameter(residual, from, to);
            bits.Write(k, wide ? 5 : 4);
            for (var i = from; i < to; i++)
            {
                var v = residual[i];
                var u = (uint)(v >= 0 ? v << 1 : (-v << 1) - 1);
                bits.WriteUnary(u >> k);
                if (k > 0) bits.Write((int)(u & ((1u << k) - 1)), k);
            }
        }
    }

    private static (int From, int To) Partition(int part, int p, int n, int order)
    {
        var size = n >> p;
        return (part == 0 ? order : part * size, (part + 1) * size);
    }

    private static int RiceParameter(int[] r, int from, int to)
    {
        if (to <= from) return 0;
        long sum = 0;
        for (var i = from; i < to; i++) sum += r[i] >= 0 ? (long)r[i] << 1 : ((long)-r[i] << 1) - 1;
        var mean = sum / (to - from);
        var k = 0;
        while (k < 30 && mean >> (k + 1) > 0) k++;
        return k;
    }

    private static long RiceBits(int[] r, int from, int to, int k)
    {
        long bits = 0;
        for (var i = from; i < to; i++)
        {
            var u = r[i] >= 0 ? (long)r[i] << 1 : ((long)-r[i] << 1) - 1;
            bits += (u >> k) + 1 + k;
        }
        return bits;
    }

    private static void WriteUtf8(BitWriter bits, long value)
    {
        if (value < 0x80) { bits.Write((int)value, 8); return; }
        var bytes = new List<byte>();
        var v = value;
        var count = value < 0x800 ? 2 : value < 0x10000 ? 3 : value < 0x200000 ? 4 : value < 0x4000000 ? 5 : 6;
        for (var i = 1; i < count; i++) { bytes.Insert(0, (byte)(0x80 | (v & 0x3F))); v >>= 6; }
        bytes.Insert(0, (byte)((0xFF00 >> count) & 0xFF | (int)v));
        foreach (var b in bytes) bits.Write(b, 8);
    }

    private void WriteStreamInfo()
    {
        var info = new BitWriter();
        info.Write(1 << 7 | 0, 8); // последний блок метаданных, STREAMINFO
        info.Write(34, 24);
        info.Write(BlockSize, 16);
        info.Write(BlockSize, 16);
        info.Write(_minFrame == int.MaxValue ? 0 : _minFrame, 24);
        info.Write(_maxFrame, 24);
        info.Write(_rate, 20);
        info.Write(_channels - 1, 3);
        info.Write(_bits - 1, 5);
        info.Write((int)(_totalSamples >> 32), 4);
        info.Write((int)(_totalSamples & 0xFFFFFFFF), 32);
        for (var i = 0; i < 16; i++) info.Write(0, 8); // MD5 не вычисляется (допускается стандартом)
        _stream.Write(info.Bytes());
    }

    public void Dispose()
    {
        Flush();
        // Длина и размеры кадров — в STREAMINFO (поток должен уметь переходить назад).
        if (_stream.CanSeek)
        {
            var end = _stream.Position;
            _stream.Position = 4;
            WriteStreamInfo();
            _stream.Position = end;
        }
        _stream.Flush();
    }

    private static byte Crc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
        }
        return crc;
    }

    private static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var i = 0; i < 8; i++) crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x8005 : crc << 1);
        }
        return crc;
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private ulong _acc;
        private int _count;

        public void Write(int value, int bits) => WriteBits((ulong)(uint)value & (bits == 32 ? 0xFFFFFFFFUL : (1UL << bits) - 1), bits);
        public void WriteSigned(int value, int bits) => WriteBits((ulong)value & ((1UL << bits) - 1), bits);

        public void WriteUnary(uint zeros)
        {
            while (zeros >= 32) { WriteBits(0, 32); zeros -= 32; }
            WriteBits(1, (int)zeros + 1);
        }

        private void WriteBits(ulong value, int bits)
        {
            if (bits == 0) return;
            _acc = (_acc << bits) | value;
            _count += bits;
            while (_count >= 8)
            {
                _count -= 8;
                _bytes.Add((byte)(_acc >> _count));
            }
            _acc &= (1UL << _count) - 1;
        }

        public void AlignToByte() { if (_count > 0) WriteBits(0, 8 - _count); }

        public byte[] Bytes()
        {
            if (_count == 0) return [.. _bytes];
            var copy = new List<byte>(_bytes) { (byte)(_acc << (8 - _count)) };
            return [.. copy];
        }
    }
}

using System.Buffers.Binary;

namespace Donskikh.Audio;

/// <summary>
/// AIFF / AIFC — несжатый звук, читается напрямую: перемотка точная и мгновенная.
/// Поддерживаются 8/16/24/32-битные целые (big-endian, AIFC «NONE»/«twos»; little-endian «sowt»)
/// и float 32/64 (AIFC «fl32»/«fl64»). Остальное (сжатые AIFC) — <see cref="InvalidDataException"/>, читает FFmpeg.
/// </summary>
public sealed class AiffSource : IFrameSource
{
    private readonly FileStream _stream;
    private readonly long _dataStart;
    private readonly int _bytesPerSample;
    private readonly bool _littleEndian;
    private readonly bool _float;
    private readonly int _frameBytes;
    private byte[] _buffer = [];
    private long _position;

    public AiffSource(string path)
    {
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        try
        {
            Span<byte> head = stackalloc byte[12];
            ReadExactly(head);
            if (!head[..4].SequenceEqual("FORM"u8)) throw new InvalidDataException("Не AIFF");
            var isAifc = head[8..12].SequenceEqual("AIFC"u8);
            if (!isAifc && !head[8..12].SequenceEqual("AIFF"u8)) throw new InvalidDataException("Не AIFF");

            int bits = 0;
            string compression = "NONE";
            long? dataStart = null;
            Span<byte> chunk = stackalloc byte[8];
            Span<byte> ssnd = stackalloc byte[8];
            while (_stream.Position + 8 <= _stream.Length && (Channels == 0 || dataStart == null))
            {
                ReadExactly(chunk);
                var id = System.Text.Encoding.ASCII.GetString(chunk[..4]);
                var size = BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]);
                var next = _stream.Position + size + (size & 1);
                if (id == "COMM")
                {
                    var comm = new byte[Math.Min(size, 64u)];
                    ReadExactly(comm);
                    Channels = BinaryPrimitives.ReadInt16BigEndian(comm);
                    LengthFrames = BinaryPrimitives.ReadUInt32BigEndian(comm.AsSpan(2));
                    bits = BinaryPrimitives.ReadInt16BigEndian(comm.AsSpan(6));
                    SampleRate = (int)Math.Round(Extended80(comm.AsSpan(8, 10)));
                    if (isAifc && comm.Length >= 22) compression = System.Text.Encoding.ASCII.GetString(comm, 18, 4);
                }
                else if (id == "SSND")
                {
                    ReadExactly(ssnd);
                    dataStart = _stream.Position + BinaryPrimitives.ReadUInt32BigEndian(ssnd);
                }
                _stream.Position = next;
            }
            if (Channels <= 0 || SampleRate <= 0 || dataStart == null) throw new InvalidDataException("AIFF без COMM или SSND");
            switch (compression)
            {
                case "NONE" or "twos": break;
                case "sowt": _littleEndian = true; break;
                case "fl32" or "FL32": _float = true; bits = 32; break;
                case "fl64" or "FL64": _float = true; bits = 64; break;
                default: throw new InvalidDataException($"Сжатый AIFC «{compression}»");
            }
            if (bits is not (8 or 16 or 24 or 32 or 64) || (bits == 64 && !_float)) throw new InvalidDataException($"AIFF {bits} бит");
            _bytesPerSample = bits / 8;
            _frameBytes = _bytesPerSample * Channels;
            _dataStart = dataStart.Value;
            // Длина по заголовку, но не больше, чем есть в файле (обрезанные файлы).
            LengthFrames = Math.Min(LengthFrames, Math.Max(0, (_stream.Length - _dataStart) / _frameBytes));
            _stream.Position = _dataStart;
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    public int Channels { get; }
    public int SampleRate { get; }
    public long LengthFrames { get; }

    public int Read(Span<float> destination)
    {
        var frames = (int)Math.Min(destination.Length / Channels, LengthFrames - _position);
        if (frames <= 0) return 0;
        var bytes = frames * _frameBytes;
        if (_buffer.Length < bytes) _buffer = new byte[bytes];
        var got = 0;
        while (got < bytes)
        {
            var n = _stream.Read(_buffer, got, bytes - got);
            if (n <= 0) break;
            got += n;
        }
        frames = got / _frameBytes;
        var span = _buffer.AsSpan();
        for (var i = 0; i < frames * Channels; i++)
            destination[i] = Sample(span.Slice(i * _bytesPerSample, _bytesPerSample));
        _position += frames;
        return frames;
    }

    private float Sample(ReadOnlySpan<byte> b)
    {
        if (_float)
            return _bytesPerSample == 4 ? BinaryPrimitives.ReadSingleBigEndian(b) : (float)BinaryPrimitives.ReadDoubleBigEndian(b);
        switch (_bytesPerSample)
        {
            case 1: return (sbyte)b[0] / 128f; // AIFF 8 бит — со знаком
            case 2: return (_littleEndian ? BinaryPrimitives.ReadInt16LittleEndian(b) : BinaryPrimitives.ReadInt16BigEndian(b)) / 32768f;
            case 3:
            {
                var v = _littleEndian ? b[0] | (b[1] << 8) | ((sbyte)b[2] << 16) : ((sbyte)b[0] << 16) | (b[1] << 8) | b[2];
                return v / 8388608f;
            }
            default: return (_littleEndian ? BinaryPrimitives.ReadInt32LittleEndian(b) : BinaryPrimitives.ReadInt32BigEndian(b)) / 2147483648f;
        }
    }

    public void Seek(long frame)
    {
        _position = Math.Clamp(frame, 0, LengthFrames);
        _stream.Position = _dataStart + _position * _frameBytes;
    }

    public void Dispose() => _stream.Dispose();

    private void ReadExactly(Span<byte> buffer)
    {
        var got = 0;
        while (got < buffer.Length)
        {
            var n = _stream.Read(buffer[got..]);
            if (n <= 0) throw new InvalidDataException("Файл AIFF обрывается");
            got += n;
        }
    }

    /// <summary>80-битное число с плавающей точкой (частота в COMM).</summary>
    private static double Extended80(ReadOnlySpan<byte> b)
    {
        var exponent = ((b[0] & 0x7F) << 8) | b[1];
        var mantissa = BinaryPrimitives.ReadUInt64BigEndian(b[2..]);
        if (exponent == 0 && mantissa == 0) return 0;
        var value = mantissa * Math.Pow(2, exponent - 16383 - 63);
        return (b[0] & 0x80) != 0 ? -value : value;
    }
}

namespace Donskikh.Audio;

/// <summary>
/// Длинный MP3 без записи о длине (нет Xing/Info/VBRI): декодер узнаёт длину чтением всего файла, и у микса на несколько
/// часов окно это время стояло (Mac, чат 29.12: полторы минуты; здесь 3 ч — больше секунды с быстрого диска, с обычного
/// или с флешки — намного дольше). У файла с постоянным битрейтом длина следует из размера: она кладётся перед звуком
/// служебным кадром Info, и декодер файл не перечитывает. Битрейт хоть где-то другой — всё остаётся как было.
/// </summary>
internal static class Mp3ConstantLength
{
    /// <summary>Меньшие файлы читаются целиком за доли секунды — их длина остаётся посчитанной по кадрам.</summary>
    internal const long MinBytes = 24L * 1024 * 1024;
    private const int Spots = 64, Chain = 4, SpotBytes = 8192;

    /// <summary>Поток со служебным кадром впереди; null — файл короткий, длина в нём уже записана или битрейт переменный.</summary>
    internal static Stream? Wrap(Stream file, long minBytes = MinBytes)
    {
        if (file.Length < minBytes) return null;
        try
        {
            var bytes = new Mp3Seeker.FileBytes(file);
            if (Mp3Seeker.FirstFrame(bytes) is not (>= 0 and var start)) return null; // служебный кадр уже есть
            var head = new[] { bytes[start], bytes[start + 1], bytes[start + 2], bytes[start + 3] };
            var end = file.Length;
            if (end - start < 4 * SpotBytes) return null;
            if (bytes[end - 128] == 'T' && bytes[end - 127] == 'A' && bytes[end - 126] == 'G') end -= 128;
            if (!IsConstant(file, head, start, end)) return null;
            var (bytesPerFrame, samples) = Mp3Seeker.ExactFrameSize(head);
            var frames = (long)Math.Ceiling((end - start) / bytesPerFrame);
            if (frames is <= 0 or > uint.MaxValue || samples <= 0) return null;
            file.Position = 0;
            return new PrefixedStream(InfoFrame(head, (uint)frames), new Mp3Seeker.SubStream(file, start));
        }
        finally { file.Position = 0; }
    }

    /// <summary>В местах по всему файлу — цепочки кадров того же битрейта.</summary>
    private static bool IsConstant(Stream file, byte[] head, long start, long end)
    {
        var buffer = new byte[SpotBytes];
        for (var spot = 0; spot < Spots; spot++)
        {
            file.Position = start + (long)((end - start - SpotBytes) * (spot / (double)(Spots - 1)));
            var n = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (!HasChain(buffer.AsSpan(0, n), head)) return false;
        }
        return true;
    }

    private static bool HasChain(ReadOnlySpan<byte> b, byte[] head)
    {
        // Сравнивается всё, кроме бита выравнивания и режима стерео: они у соседних кадров бывают разными.
        bool Same(ReadOnlySpan<byte> at) => at[0] == 0xFF && at[1] == head[1] && (at[2] & 0xFC) == (head[2] & 0xFC);
        var size = (int)Mp3Seeker.ExactFrameSize(head).Bytes;
        for (var i = 0; i + 4 <= b.Length; i++)
        {
            var at = i;
            var found = 0;
            while (at + 4 <= b.Length && Same(b[at..]))
            {
                if (++found == Chain) return true;
                at += size + ((b[at + 2] >> 1) & 1);
            }
        }
        return false;
    }

    private static byte[] InfoFrame(byte[] head, uint frames)
    {
        var size = (int)Mp3Seeker.ExactFrameSize(head).Bytes;
        var mpeg1 = ((head[1] >> 3) & 3) == 3;
        var mono = head[3] >> 6 == 3;
        var frame = new byte[size];
        frame[0] = head[0];
        frame[1] = (byte)(head[1] | 1);      // без контрольной суммы
        frame[2] = (byte)(head[2] & ~2);     // без выравнивания
        frame[3] = head[3];
        var at = 4 + (mpeg1 ? mono ? 17 : 32 : mono ? 9 : 17);
        "Info"u8.CopyTo(frame.AsSpan(at));
        frame[at + 7] = 1;                   // записано только число кадров
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(at + 8), frames);
        return frame;
    }

    /// <summary>Несколько байт впереди и за ними сам поток.</summary>
    private sealed class PrefixedStream(byte[] prefix, Stream inner) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => prefix.Length + inner.Length;
        public override long Position { get => _position; set => _position = Math.Max(0, value); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> destination)
        {
            if (_position < prefix.Length)
            {
                var n = (int)Math.Min(destination.Length, prefix.Length - _position);
                prefix.AsSpan((int)_position, n).CopyTo(destination);
                _position += n;
                return n;
            }
            var at = _position - prefix.Length;
            if (inner.Position != at) inner.Position = at;
            var read = inner.Read(destination);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            Position = offset + origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => _position, _ => Length };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

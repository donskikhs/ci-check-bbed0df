namespace Donskikh.Audio;

/// <summary>
/// Быстрая и точная перемотка MP3. Раньше переход назад читал файл с начала (до ~1 с на длинном треке).
/// Теперь заранее (без декодирования) собирается указатель кадров MP3, декодер открывается за 10 кадров до
/// нужного места (этого хватает, чтобы его состояние — резервуар битов, наложение окон, фильтр синтеза — стало
/// тем же, что при чтении с начала), и звук после этого бит в бит совпадает с чтением подряд.
/// Соответствие номеров отсчётов один раз сверяется по самому файлу (<see cref="Calibrate"/>); не сошлось —
/// быстрая перемотка для файла выключается и работает прежняя.
/// </summary>
internal sealed class Mp3Seeker
{
    private const int WarmFrames = 10;

    private readonly string _path;
    private readonly long[] _offsets;
    private readonly int _spf;
    private readonly int _rate, _channels;
    private long? _shift;   // номер отсчёта полного чтения, соответствующий первому отсчёту кадра j0: j0 × spf + shift
    private bool _failed;

    private Mp3Seeker(string path, long[] offsets, int spf, int rate, int channels)
    {
        _path = path;
        _offsets = offsets;
        _spf = spf;
        _rate = rate;
        _channels = channels;
    }

    public static Mp3Seeker? Create(string path, int rate, int channels)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            var (offsets, spf) = Index(new FileBytes(stream));
            return offsets.Length > 2 * WarmFrames + 20 ? new Mp3Seeker(path, offsets, spf, rate, channels) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Байты файла по номеру: в памяти — одно окно, а не весь файл (микс на несколько часов — сотни мегабайт).</summary>
    internal sealed class FileBytes(Stream stream)
    {
        private const int Window = 1 << 18, Behind = 4096; // назад смотрят не дальше одного кадра (2881 байт)
        private readonly byte[] _window = new byte[Window];
        private long _from;
        private int _count;

        public long Length { get; } = stream.Length;
        /// <summary>Сколько байт прочитано с диска (проверки).</summary>
        public long BytesRead { get; private set; }

        public byte this[long i]
        {
            get
            {
                var at = i - _from;
                if ((ulong)at < (ulong)_count) return _window[at];
                _from = Math.Max(0, i - Behind);
                stream.Position = _from;
                _count = stream.ReadAtLeast(_window, Window, throwOnEndOfStream: false);
                BytesRead += _count;
                at = i - _from;
                return at < _count ? _window[at] : (byte)0; // файл укоротили во время чтения
            }
        }
    }

    internal static (long[] Offsets, int SamplesPerFrame) Index(byte[] bytes) => Index(new FileBytes(new MemoryStream(bytes)));

    /// <summary>Смещения звуковых кадров MP3 Layer III (служебный кадр Xing/Info/VBRI пропускается).</summary>
    internal static (long[] Offsets, int SamplesPerFrame) Index(FileBytes b)
    {
        var offsets = new List<long>();
        var spf = 1152;
        foreach (var (at, samples) in Frames(b, AfterTag(b), b.Length)) { offsets.Add(at); spf = samples; }
        return ([.. offsets], spf);
    }

    /// <summary>Первый байт за тегом ID3v2 (по размеру, записанному в теге); тега нет — 0.</summary>
    private static long AfterTag(FileBytes b) =>
        b.Length > 10 && b[0] == 'I' && b[1] == 'D' && b[2] == '3'
            ? 10 + ((b[6] & 0x7F) << 21 | (b[7] & 0x7F) << 14 | (b[8] & 0x7F) << 7 | (b[9] & 0x7F)) + ((b[5] & 0x10) != 0 ? 10 : 0) : 0;

    /// <summary>Кадры по порядку: заголовок ищется с байта <paramref name="i"/> и до <paramref name="until"/>.</summary>
    private static IEnumerable<(long Offset, int SamplesPerFrame)> Frames(FileBytes b, long i, long until)
    {
        int[] kbps1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        int[] kbps2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        int[][] rates = [[11025, 12000, 8000], [], [22050, 24000, 16000], [44100, 48000, 32000]];
        var first = true;
        while (i + 4 <= b.Length && i < until)
        {
            if (b[i] != 0xFF || (b[i + 1] & 0xE0) != 0xE0) { i++; continue; }
            var version = (b[i + 1] >> 3) & 3;  // 3 — MPEG-1, 2 — MPEG-2, 0 — MPEG-2.5
            var layer = (b[i + 1] >> 1) & 3;
            var bitrate = b[i + 2] >> 4;
            var rateIndex = (b[i + 2] >> 2) & 3;
            if (version == 1 || layer != 1 || bitrate is 0 or 15 || rateIndex == 3) { i++; continue; }
            var mpeg1 = version == 3;
            var size = (mpeg1 ? 144 : 72) * (mpeg1 ? kbps1 : kbps2)[bitrate] * 1000 / rates[version][rateIndex] + ((b[i + 2] >> 1) & 1);
            if (size < 24) { i++; continue; }
            // Сверка: за кадром — следующий заголовок (или конец файла), иначе это случайные байты.
            var next = i + size;
            if (next + 1 < b.Length && !(b[next] == 0xFF && (b[next + 1] & 0xE0) == 0xE0) && b.Length - next > 128) { i++; continue; }
            if (first)
            {
                first = false;
                var side = mpeg1 ? ((b[i + 3] >> 6) == 3 ? 17 : 32) : ((b[i + 3] >> 6) == 3 ? 9 : 17);
                var tag = i + 4 + side;
                bool Is(long at, string text) => at + 4 <= b.Length && b[at] == text[0] && b[at + 1] == text[1] && b[at + 2] == text[2] && b[at + 3] == text[3];
                if (Is(tag, "Xing") || Is(tag, "Info") || Is(i + 36, "VBRI")) { i = next; continue; }
            }
            yield return (i, mpeg1 ? 1152 : 576);
            i = next;
        }
    }

    /// <summary>Где искать начало звука у испорченного файла: дальше этого от начала (или от конца тега) мусор не разбирается.</summary>
    internal const long RunSearchLimit = 16L * 1024 * 1024;

    /// <summary>
    /// Начало первой цепочки из <paramref name="count"/> кадров вплотную друг к другу (одинаковые версия и частота); −1 — нет.
    /// Поиск останавливается на первой найденной цепочке и не идёт дальше <see cref="RunSearchLimit"/>: файл целиком не читается.
    /// </summary>
    internal static long FirstRun(FileBytes b, int count)
    {
        // Тег с правдоподобным размером (в нём бывает большая обложка) — сначала за ним; размер испорчен — с начала файла.
        var tag = AfterTag(b);
        if (tag > 0 && tag < b.Length && RunFrom(b, tag, count) is >= 0 and var afterTag) return afterTag;
        return RunFrom(b, 0, count);
    }

    private static long RunFrom(FileBytes b, long from, int count)
    {
        long start = -1, prev = -1;
        var run = 0;
        foreach (var (at, _) in Frames(b, from, from + RunSearchLimit))
        {
            var same = prev >= 0 && at - prev <= 2881 && (b[at + 1] & 0x1E) == (b[prev + 1] & 0x1E) && (b[at + 2] & 0x0C) == (b[prev + 2] & 0x0C);
            if (!same) { start = at; run = 0; }
            if (++run == count) return start;
            prev = at;
        }
        return -1;
    }

    /// <summary>
    /// Первый звуковой кадр за тегом; −1 — кадров нет, служебный кадр (Xing/Info/VBRI) перед ними уже стоит или звук
    /// начинается не сразу за тегом (мусор в начале: такой файл пусть разбирает декодер).
    /// </summary>
    internal static long FirstFrame(FileBytes b)
    {
        var tag = AfterTag(b);
        foreach (var (at, _) in Frames(b, tag, tag + 4096)) return at - tag < 4 || OnlyZeros(b, tag, at) ? at : -1;
        return -1;
    }

    private static bool OnlyZeros(FileBytes b, long from, long to)
    {
        for (var i = from; i < to; i++) if (b[i] != 0) return false;
        return true;
    }

    /// <summary>Размер кадра без выравнивания — дробный (у 44,1 кГц кадры чередуются на байт) — и отсчётов в кадре.</summary>
    internal static (double Bytes, int Samples) ExactFrameSize(byte[] head)
    {
        int[] kbps1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        int[] kbps2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        int[] rates = ((head[1] >> 3) & 3) switch { 3 => [44100, 48000, 32000], 2 => [22050, 24000, 16000], _ => [11025, 12000, 8000] };
        var mpeg1 = ((head[1] >> 3) & 3) == 3;
        return ((mpeg1 ? 144_000.0 * kbps1[head[2] >> 4] : 72_000.0 * kbps2[head[2] >> 4]) / rates[(head[2] >> 2) & 3], mpeg1 ? 1152 : 576);
    }

    /// <summary>Частота и число каналов кадра.</summary>
    internal static (int Rate, int Channels) FormatAt(FileBytes b, long at)
    {
        int[] rates = ((b[at + 1] >> 3) & 3) switch { 3 => [44100, 48000, 32000], 2 => [22050, 24000, 16000], _ => [11025, 12000, 8000] };
        return (rates[(b[at + 2] >> 2) & 3], (b[at + 3] >> 6) == 3 ? 1 : 2);
    }

    /// <summary>
    /// Открыть источник, стоящий не дальше места <paramref name="frame"/> (номер отсчёта полного чтения).
    /// Возвращает источник и его место; null — быстро нельзя (начало файла, сверка не сошлась).
    /// </summary>
    public (IFrameSource Source, long Position)? Open(long frame, Func<IFrameSource?> openFull)
    {
        if (_failed) return null;
        _shift ??= Calibrate(openFull);
        if (_shift is not { } shift) { _failed = true; return null; }
        var j = (frame - shift) / _spf;
        var j0 = j - WarmFrames;
        if (j0 <= 0 || j0 >= _offsets.Length) return null;
        // Первые кадры, которым не хватило резервуара битов, декодер пропускает — звук начинается позже.
        if (Dropped(j0) is not { } dropped) return null;
        var position = (j0 + dropped) * _spf + shift;
        if (OpenAt(j0) is not { } source) return null;
        return (source, position);
    }

    /// <summary>
    /// Сверка один раз на файл: читаем подряд с начала и с кадра k, ищем, где звук с кадра k (после разогрева)
    /// совпадает бит в бит. Отсюда — соответствие номеров: кадр j начинается с отсчёта j × spf + shift.
    /// </summary>
    private long? Calibrate(Func<IFrameSource?> openFull)
    {
        var k = Math.Min(40, _offsets.Length - WarmFrames - 12);
        if (k <= WarmFrames) return null;
        using var full = openFull();
        if (full == null) return null;
        var reference = new float[(k + WarmFrames + 8) * _spf * _channels];
        var got = ReadFully(full, reference);
        using var part = OpenAt(k);
        // (выход part начинается с кадра k + dk)
        if (part == null) return null;
        var sample = new float[(WarmFrames + 4) * _spf * _channels];
        var partGot = ReadFully(part, sample);
        var probe = WarmFrames * _spf;          // кусок после разогрева
        var probeLength = 2 * _spf;
        if (partGot < probe + probeLength) return null;
        if (Dropped(k) is not { } dk) return null;
        var expected = (k + dk) * _spf;
        // Ближайшее к ожидаемому совпадение: у периодичного звука (чистый тон) бывают и совпадения через период.
        for (var step = 0L; step <= 4L * _spf; step++)
        {
            foreach (var delta in step == 0 ? new[] { 0L } : new[] { -step, step })
            {
                var at = expected + delta + probe;
                if (at < 0 || at + probeLength > got) continue;
                var same = true;
                for (var i = 0; i < probeLength * _channels && same; i++)
                    same = reference[(at * _channels) + i] == sample[probe * _channels + i];
                if (same) return delta;
            }
        }
        return null;
    }

    /// <summary>Сколько первых кадров декодер пропустит, если начать с кадра <paramref name="frameIndex"/>: декодируем 14 кадров и считаем вышедшие.</summary>
    private long? Dropped(long frameIndex)
    {
        // У конца файла кадров для пробы меньше — пробуем сколько есть (до конца файла).
        var probeFrames = (int)Math.Min(14, _offsets.Length - frameIndex);
        if (probeFrames < 6) return null;
        using var source = OpenAt(frameIndex, frameIndex + probeFrames < _offsets.Length ? _offsets[frameIndex + probeFrames] : null);
        if (source == null) return null;
        var buffer = new float[(probeFrames + 2) * _spf * _channels];
        var got = ReadFully(source, buffer);
        if (got % _spf != 0) return null;
        var dropped = probeFrames - got / _spf;
        return dropped is >= 0 and <= 4 ? dropped : null;
    }

    private IFrameSource? OpenAt(long frameIndex, long? endOffset = null)
    {
        var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        try
        {
            var sub = new SubStream(stream, _offsets[frameIndex], endOffset);
            var decoder = Mp3Decoder.Create(sub, _channels, _rate);
            if (decoder == null || decoder.SampleRate != _rate || decoder.Channels != _channels) { decoder?.Dispose(); sub.Dispose(); return null; }
            return new RawDecoderSource(decoder, sub);
        }
        catch (Exception)
        {
            stream.Dispose();
            return null;
        }
    }

    private static int ReadFully(IFrameSource source, float[] buffer)
    {
        var done = 0;
        while (done < buffer.Length / source.Channels)
        {
            var n = source.Read(buffer.AsSpan(done * source.Channels));
            if (n <= 0) break;
            done += n;
        }
        return done;
    }

    private sealed class RawDecoderSource(SoundFlow.Interfaces.ISoundDecoder decoder, Stream stream) : IFrameSource
    {
        public int Channels => decoder.Channels;
        public int SampleRate => decoder.SampleRate;
        public long LengthFrames => decoder.Channels > 0 ? (long)decoder.Length / decoder.Channels : 0;
        public int Read(Span<float> destination)
        {
            var whole = destination.Length - destination.Length % Channels;
            if (whole <= 0) return 0;
            var samples = decoder.Decode(destination[..whole]);
            return samples <= 0 ? 0 : samples / Channels;
        }
        public void Seek(long frame) => throw new NotSupportedException();
        public void Dispose()
        {
            decoder.Dispose();
            stream.Dispose();
        }
    }

    /// <summary>Часть файла с заданного байта — для декодера это «файл», начинающийся с кадра.</summary>
    internal sealed class SubStream(Stream inner, long offset, long? end = null) : Stream
    {
        private readonly long _end = end ?? inner.Length;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _end - offset;
        public override long Position { get => inner.Position - offset; set => inner.Position = value + offset; }
        public override int Read(byte[] buffer, int index, int count)
        {
            if (inner.Position < offset) inner.Position = offset;
            var left = _end - inner.Position;
            if (left <= 0) return 0;
            return inner.Read(buffer, index, (int)Math.Min(count, left));
        }
        public override long Seek(long position, SeekOrigin origin) => origin switch
        {
            SeekOrigin.Begin => inner.Seek(position + offset, SeekOrigin.Begin) - offset,
            SeekOrigin.Current => inner.Seek(position, SeekOrigin.Current) - offset,
            _ => inner.Seek(_end + position, SeekOrigin.Begin) - offset,
        };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int index, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

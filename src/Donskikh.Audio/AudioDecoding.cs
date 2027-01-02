using Donskikh.Core;
using SoundFlow.Abstracts;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Codecs.FFMpeg;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Structs;

namespace Donskikh.Audio;

/// <summary>
/// Открытие файлов — одинаково на Windows и Mac, кадры float в частоте файла (частоту вывода
/// пересчитывает <see cref="SincResampler"/>). Перемотка — точно до кадра (метки, петли, сведение):
/// <list type="bullet">
/// <item>FLAC, WAV — декодеры miniaudio (точная перемотка);</item>
/// <item>MP3 — miniaudio (без тишины кодировщика по заголовку LAME; без заголовка — минус 529 отсчётов задержки декодера, как у Apple, <see cref="Mp3Header"/>), переход — чтением с начала (<see cref="AccurateSeekSource"/>);</item>
/// <item>AIFF/AIFC — свой читатель (несжатый звук, <see cref="AiffSource"/>);</item>
/// <item>остальное (M4A/AAC/ALAC, OGG, Opus, WMA, APE…) — FFmpeg. Его перемотка в SoundFlow встаёт на начало
/// блока и выбрасывает ещё один блок (место неизвестно), поэтому переход делается заново с начала файла
/// с пропуском кадров (<see cref="AccurateSeekSource"/>): медленнее, но точно.</item>
/// </list>
/// </summary>
public static class AudioDecoding
{
    private static readonly FFmpegCodecFactory Factory = new();
    private static readonly MiniAudioCodecFactory MiniAudio = new();

    /// <summary>Расширения, которые понимает FFmpeg-декодер (без точки).</summary>
    public static IReadOnlyCollection<string> SupportedFormatIds => Factory.SupportedFormatIds;

    /// <summary>
    /// Открыть файл; <paramref name="start"/>/<paramref name="end"/> (секунды) — отрезок образа (трек CUE).
    /// Отрезки соседних треков стыкуются кадр в кадр, поэтому образ звучит без пауз.
    /// </summary>
    /// <param name="ct">Останавливает переход к началу отрезка: у образа в M4A или OGG это чтение всего, что до него.</param>
    public static IFrameSource Open(string path, double? start, double? end, CancellationToken ct = default)
    {
        var source = Open(path);
        if (start is not > 0 && end == null) return source;
        var from = (long)Math.Round(Math.Max(0, start ?? 0) * source.SampleRate);
        long? to = end is { } e ? (long)Math.Round(e * source.SampleRate) : null;
        try { return new SegmentSource(source, from, to, ct); }
        catch { source.Dispose(); throw; }
    }

    /// <summary>Длина, частота и каналы звука по декодеру (для файлов, которых не знает TagLibSharp); null — не открылся.</summary>
    public static (double Duration, int SampleRate, int Channels)? Probe(string path)
    {
        try
        {
            using var source = Open(path);
            return (source.SampleRate > 0 ? (double)source.LengthFrames / source.SampleRate : 0, source.SampleRate, source.Channels);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    public static IFrameSource Open(string path)
    {
        try
        {
            var opened = OpenAny(path);
            if (opened is AiffSource) return opened; // свой разбор заголовка: угадывать начало звука не приходится
            var source = new PeekedSource(opened);
            // Декодер открылся, а звука почти нет (принял мусор или тег за кадр): в файле с настоящей серией кадров его больше.
            // Короткий честный файл сюда тоже приходит, но серии длиннее отданного звука в нём нет — он остаётся как есть.
            if (!source.IsShort || RescueMp3(path, source.Peeked) is not { } better) return source;
            source.Dispose();
            return better;
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            if (RescueMp3(path, 0) is { } rescued) return rescued;
            throw new InvalidDataException(WhyUnreadable(path), ex);
        }
    }

    /// <summary>Кадров подряд, чтобы считать их звуком MP3, а не случайными байтами (~0,5 с).</summary>
    private const int RescueRun = 20;

    /// <summary>
    /// MP3, который не открылся ни одним декодером или открылся без звука (испорченный тег, мусор перед звуком, чужое
    /// расширение): ищутся подряд идущие звуковые кадры, и чтение начинается с первого (отчёт 5241f0: один MP3 играл в других
    /// программах). Звук читается из файла, в память он не берётся. null — кадров нет или их не больше, чем уже отдал
    /// декодер (<paramref name="had"/>).
    /// </summary>
    private static IFrameSource? RescueMp3(string path, int had)
    {
        try
        {
            if (Core.Library.AudioFormats.IsVideo(path)) return null;
            long start;
            int rate, channels;
            using (var stream = OpenStream(path))
            {
                var bytes = new Mp3Seeker.FileBytes(stream);
                start = Mp3Seeker.FirstRun(bytes, RescueRun);
                if (start < 0) return null;
                (rate, channels) = Mp3Seeker.FormatAt(bytes, start);
            }
            IFrameSource? OpenRun()
            {
                var stream = new Mp3Seeker.SubStream(OpenStream(path), start);
                try
                {
                    var decoder = Mp3Decoder.Create(stream, channels, rate);
                    if (decoder != null && decoder.SampleRate == rate && decoder.Channels == channels) return new DecoderFrameSource(decoder, stream);
                    decoder?.Dispose();
                }
                catch (Exception) { stream.Dispose(); throw; }
                stream.Dispose();
                return null;
            }
            if (OpenRun() is not { } first) return null;
            var source = new PeekedSource(new AccurateSeekSource(() => OpenRun() ?? throw new InvalidDataException(Localizer.T("звук файла не декодируется.")), first));
            if (source.Peeked <= had) { source.Dispose(); return null; }
            AppLog.Warn($"MP3 с испорченным началом — читаю с {start}-го байта: {Path.GetFileName(path)}");
            return source;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>
    /// Источник, у которого первый кусок звука (~0,1 с) уже прочитан: видно, что декодер действительно даёт звук. Прочитанное
    /// отдаётся первым, поэтому файл второй раз не открывается и ни один кадр не теряется.
    /// </summary>
    private sealed class PeekedSource : IFrameSource
    {
        private const int PeekFrames = 4608; // четыре кадра MP3
        private readonly IFrameSource _inner;
        private float[]? _head;
        private int _at;

        public PeekedSource(IFrameSource inner)
        {
            _inner = inner;
            try
            {
                _head = new float[PeekFrames * Math.Max(inner.Channels, 1)];
                while (Peeked < PeekFrames)
                {
                    var n = inner.Read(_head.AsSpan(Peeked * Channels));
                    if (n <= 0) { IsShort = true; break; }
                    Peeked += n;
                }
            }
            catch { inner.Dispose(); throw; }
        }

        /// <summary>Сколько кадров прочитано сразу; <see cref="IsShort"/> — больше их в источнике и нет.</summary>
        public int Peeked { get; }
        public bool IsShort { get; }
        public int Channels => _inner.Channels;
        public int SampleRate => _inner.SampleRate;
        public long LengthFrames => _inner.LengthFrames;

        public int Read(Span<float> destination)
        {
            if (_head == null) return _inner.Read(destination);
            var n = Math.Min(destination.Length / Channels, Peeked - _at);
            _head.AsSpan(_at * Channels, n * Channels).CopyTo(destination);
            _at += n;
            if (_at >= Peeked) _head = null; // дальше — из самого источника, он стоит сразу за этим куском
            return n > 0 || destination.Length < Channels ? n : _inner.Read(destination);
        }

        public void Seek(long frame) => Seek(frame, CancellationToken.None);

        public void Seek(long frame, CancellationToken ct)
        {
            if (_head != null && frame >= 0 && frame < Peeked) { _at = (int)frame; return; }
            _head = null;
            _inner.Seek(frame, ct);
        }

        public void Dispose() => _inner.Dispose();
    }

    /// <summary>Почему файл не открылся — словами, а не кодом декодера; начало файла — в журнал.</summary>
    private static string WhyUnreadable(string path)
    {
        var head = new byte[16];
        int n;
        using (var s = OpenStream(path)) n = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        AppLog.Warn($"Файл не читается: {Path.GetFileName(path)}, {new FileInfo(path).Length} байт, начало {Convert.ToHexString(head, 0, n)}");
        if (n == 0) return Localizer.T("файл пустой");
        if (head.AsSpan(0, n).IndexOfAnyExcept((byte)0) < 0) return Localizer.T("файл повреждён: вместо звука в нём нули — скачайте или скопируйте его заново");
        if (Mp4Contents.Look(path) is { } mp4)
        {
            AppLog.Warn($"MP4: {mp4}");
            if (!mp4.HasIndex) return Localizer.T("файл записан или скачан не до конца — скачайте или скопируйте его заново");
            if (mp4.Sound == null) return Localizer.T("в этом видео нет звука");
            if (mp4.Sound is "enca" or "drms") return Localizer.T("файл защищён от копирования — его играет только магазин, где он куплен");
        }
        var text = System.Text.Encoding.ASCII.GetString(head, 0, n).TrimStart('?', ' ', '\r', '\n', '\t');
        return text.StartsWith('<') ? Localizer.T("это не музыка, а страница сайта — скачайте файл заново") : Localizer.T("файл повреждён или записан в неизвестном формате");
    }

    private static IFrameSource OpenAny(string path)
    {
        var formatId = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        switch (formatId)
        {
            case "flac" or "wav" or "wave":
                if (OpenMiniAudio(path, formatId == "wave" ? "wav" : formatId) is { } exact) return exact;
                break;
            case "mp3":
                // Перемотка MP3 в обёртке SoundFlow неточная (тест SeekLandsOnTheExactFrame) — переход чтением с начала.
                if (OpenMiniAudio(path, "mp3") is { } mp3)
                {
                    Func<IFrameSource?> full = () => OpenMiniAudio(path, "mp3");
                    // Указатель кадров — перемотка открывает декодер у нужного места (Mp3Seeker), а не с начала файла.
                    Mp3Seeker? seeker = null;
                    var seekerBuilt = false;
                    IFrameSource accurate = new AccurateSeekSource(() => full() ?? OpenFfmpeg(path, "mp3"), mp3, frame =>
                    {
                        if (!seekerBuilt) { seekerBuilt = true; seeker = Mp3Seeker.Create(path, mp3.SampleRate, mp3.Channels); }
                        return seeker?.Open(frame, full);
                    });
                    // Задержка декодера у MP3 без заголовка LAME — как на Mac (Mp3Header).
                    var lead = Mp3Header.ExtraLeadingFrames(path);
                    return lead > 0 ? new SegmentSource(accurate, lead, null) : accurate;
                }
                break;
            case "aif" or "aiff" or "aifc":
                try { return new AiffSource(path); }
                catch (InvalidDataException) { /* необычный AIFF — пусть читает FFmpeg */ }
                break;
        }
        // FFmpeg сам распознаёт содержимое, но фабрика SoundFlow принимает только известные ей имена — подсказка
        // родственным (MP4/MOV/3GP/M4B — ISO, как M4A); остальным, кого она не знает (видео, W64, OGA, ADTS), — любым.
        var hint = formatId is "mp4" or "m4v" or "mov" or "3gp" or "3g2" or "m4b" ? "m4a"
            : Factory.SupportedFormatIds.Contains(formatId) ? formatId : "mka";
        return new AccurateSeekSource(() => OpenFfmpeg(path, hint));
    }

    /// <summary>miniaudio в родной частоте и каналах файла (иначе он пересчитывает частоту сам — грубее нашего фильтра).</summary>
    private static IFrameSource? OpenMiniAudio(string path, string formatId)
    {
        int rate, channels;
        try
        {
            using var tags = TagLib.File.Create(path);
            rate = tags.Properties.AudioSampleRate;
            channels = tags.Properties.AudioChannels;
        }
        catch (Exception ex) when (Core.Library.Tagging.IsReadFailure(ex))
        {
            return null;
        }
        if (rate <= 0 || channels <= 0) return null;
        Stream stream = OpenStream(path);
        try
        {
            if (formatId == "mp3" && Mp3ConstantLength.Wrap(stream, LongMp3Bytes) is { } known) stream = known;
            var decoder = formatId == "mp3" ? Mp3Decoder.Create(stream, channels, rate)
                : MiniAudio.CreateDecoder(stream, formatId, new AudioFormat { Format = SampleFormat.F32, Channels = channels, SampleRate = rate });
            if (decoder == null || decoder.SampleRate != rate || decoder.Channels != channels) { decoder?.Dispose(); stream.Dispose(); return null; }
            return new DecoderFrameSource(decoder, stream);
        }
        catch (Exception)
        {
            stream.Dispose();
            return null; // повреждённый файл — попробует FFmpeg, он терпимее
        }
    }

    /// <summary>С какого размера длина MP3 берётся по битрейту, а не чтением всего файла (тесты подменяют).</summary>
    internal static long LongMp3Bytes { get; set; } = Mp3ConstantLength.MinBytes;

    private static FileStream OpenStream(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1 << 16, FileOptions.RandomAccess);

    private static IFrameSource OpenFfmpeg(string path, string formatId)
    {
        var stream = OpenStream(path);
        try
        {
            var hint = new AudioFormat { Format = SampleFormat.F32, Channels = 2, SampleRate = 48000 };
            var decoder = Factory.CreateDecoder(stream, formatId, hint)
                          ?? throw new InvalidDataException($"Формат не поддерживается: {Path.GetFileName(path)}");
            IFrameSource source = new DecoderFrameSource(decoder, stream);
            if (VideoLength.RealFrames(path, source.LengthFrames, source.SampleRate) is { } real) source = new LimitedSource(source, real);
            if (ContainerFrames(path, formatId, source.SampleRate) is { } exact && (source.LengthFrames == 0 || exact <= source.LengthFrames))
                source = new LimitedSource(source, exact);
            return source;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Точная перемотка для FFmpeg: файл открывается заново и нужное число кадров читается и выбрасывается.
    /// Перемотка назад и далеко вперёд стоит чтения от начала (FLAC/MP3 здесь не бывают — они у miniaudio),
    /// вперёд от текущего места — только чтения до цели.
    /// </summary>
    internal sealed class AccurateSeekSource : IFrameSource
    {
        private readonly Func<IFrameSource> _open;
        private readonly Func<long, (IFrameSource Source, long Position)?>? _openNear;
        private IFrameSource _inner;
        private long _position;
        private float[]? _skip;

        /// <param name="openNear">Быстро открыть источник, стоящий не дальше нужного места (MP3 — по указателю кадров).</param>
        public AccurateSeekSource(Func<IFrameSource> open, IFrameSource? first = null, Func<long, (IFrameSource, long)?>? openNear = null)
        {
            _open = open;
            _openNear = openNear;
            _inner = first ?? open();
            Channels = _inner.Channels;
            SampleRate = _inner.SampleRate;
            LengthFrames = _inner.LengthFrames;
        }

        public int Channels { get; }
        public int SampleRate { get; }
        public long LengthFrames { get; }

        public int Read(Span<float> destination)
        {
            // Источник, открытый с середины, не знает настоящего конца — читаем не дальше длины файла.
            if (LengthFrames > 0)
            {
                var left = LengthFrames - _position;
                if (left <= 0) return 0;
                destination = destination[..(int)Math.Min(destination.Length, left * Channels)];
            }
            var n = _inner.Read(destination);
            _position += Math.Max(0, n);
            return n;
        }

        public void Seek(long frame) => Seek(frame, CancellationToken.None);

        public void Seek(long frame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            frame = Math.Max(0, frame);
            if (frame == _position) return;
            if (frame < _position || frame - _position > 2L * SampleRate)
            {
                if (_openNear?.Invoke(frame) is { } near && near.Position <= frame && near.Position >= 0)
                {
                    _inner.Dispose();
                    _inner = near.Source;
                    _position = near.Position;
                }
                else if (frame < _position)
                {
                    _inner.Dispose();
                    _inner = _open();
                    _position = 0;
                }
            }
            _skip ??= new float[16384 * Channels];
            while (_position < frame)
            {
                // Пропуск часа звука — секунды чтения: остановка проверяется на каждом куске (~0,3 с звука).
                ct.ThrowIfCancellationRequested();
                var want = (int)Math.Min(_skip.Length / Channels, frame - _position);
                var n = _inner.Read(_skip.AsSpan(0, want * Channels));
                if (n <= 0) break;
                _position += n;
            }
        }

        public void Dispose() => _inner.Dispose();
    }

    /// <summary>
    /// Точная длина звука по контейнеру MP4 (M4A/M4B): FFmpeg убирает тишину кодировщика в начале,
    /// но оставляет хвост (у тестового файла — 956 кадров), и между треками альбома была бы пауза.
    /// TagLibSharp берёт длину из заголовка дорожки (без тишины кодировщика) — по ней и обрезаем.
    /// </summary>
    private static long? ContainerFrames(string path, string formatId, int sampleRate)
    {
        if (formatId is not ("m4a" or "m4b" or "mp4") || sampleRate <= 0) return null;
        try
        {
            using var file = Core.Library.MetadataReader.OpenTags(path);
            var seconds = file.Properties.Duration.TotalSeconds;
            return seconds > 0 ? (long)Math.Round(seconds * sampleRate) : null;
        }
        catch (Exception ex) when (Core.Library.Tagging.IsReadFailure(ex))
        {
            return null;
        }
    }

    /// <summary>Отрезок файла [from, to): позиция и длина — внутри отрезка.</summary>
    private sealed class SegmentSource : IFrameSource
    {
        private readonly IFrameSource _inner;
        private readonly long _from;
        private long _position;

        public SegmentSource(IFrameSource inner, long from, long? to, CancellationToken ct = default)
        {
            _inner = inner;
            var total = inner.LengthFrames > 0 ? inner.LengthFrames : long.MaxValue;
            _from = Math.Min(from, total);
            LengthFrames = Math.Max(0, Math.Min(to ?? total, total) - _from);
            if (LengthFrames == long.MaxValue - _from) LengthFrames = 0;
            _inner.Seek(_from, ct);
        }

        public int Channels => _inner.Channels;
        public int SampleRate => _inner.SampleRate;
        public long LengthFrames { get; }

        public int Read(Span<float> destination)
        {
            var left = LengthFrames > 0 ? LengthFrames - _position : long.MaxValue;
            if (left <= 0) return 0;
            var max = (int)Math.Min(destination.Length / Channels, left);
            var n = _inner.Read(destination[..(max * Channels)]);
            _position += Math.Max(0, n);
            return n;
        }

        public void Seek(long frame) => Seek(frame, CancellationToken.None);

        public void Seek(long frame, CancellationToken ct)
        {
            _position = Math.Clamp(frame, 0, LengthFrames > 0 ? LengthFrames : long.MaxValue);
            _inner.Seek(_from + _position, ct);
        }

        public void Dispose() => _inner.Dispose();
    }

    /// <summary>Источник, обрезанный до заданного числа кадров (хвост тишины кодировщика).</summary>
    private sealed class LimitedSource(IFrameSource inner, long limit) : IFrameSource
    {
        private long _position;
        public int Channels => inner.Channels;
        public int SampleRate => inner.SampleRate;
        public long LengthFrames => inner.LengthFrames > 0 ? Math.Min(limit, inner.LengthFrames) : limit;

        public int Read(Span<float> destination)
        {
            var left = LengthFrames - _position;
            if (left <= 0) return 0;
            var max = (int)Math.Min(destination.Length / Channels, left);
            var n = inner.Read(destination[..(max * Channels)]);
            _position += Math.Max(0, n);
            return n;
        }

        public void Seek(long frame) => Seek(frame, CancellationToken.None);

        public void Seek(long frame, CancellationToken ct)
        {
            inner.Seek(frame, ct);
            _position = Math.Clamp(frame, 0, LengthFrames);
        }

        public void Dispose() => inner.Dispose();
    }

    private sealed class DecoderFrameSource(ISoundDecoder decoder, Stream stream) : IFrameSource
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

        public void Seek(long frame)
        {
            var sample = Math.Clamp(frame * Channels, 0, int.MaxValue);
            decoder.Seek((int)sample);
        }

        public void Dispose()
        {
            decoder.Dispose();
            stream.Dispose();
        }
    }
}

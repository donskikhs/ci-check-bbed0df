using Donskikh.Core;
using System.Buffers.Binary;

namespace Donskikh.Audio.Conversion;

/// <summary>Формат конвертации — как <c>ConversionFormat</c> на Mac.</summary>
public enum ConversionFormat { Mp3_320, Aac256, Alac, Flac, Wav16, Wav24, Aiff16 }

public static class ConversionFormats
{
    public static readonly ConversionFormat[] All = Enum.GetValues<ConversionFormat>();

    public static string Title(this ConversionFormat f) => f switch
    {
        ConversionFormat.Mp3_320 => Localizer.T("MP3 · 320 кбит/с"),
        ConversionFormat.Aac256 => Localizer.T("AAC (M4A) · 256 кбит/с"),
        ConversionFormat.Alac => Localizer.T("ALAC (M4A) · без потерь"),
        ConversionFormat.Flac => Localizer.T("FLAC · без потерь"),
        ConversionFormat.Wav16 => Localizer.T("WAV · 16 бит"),
        ConversionFormat.Wav24 => Localizer.T("WAV · 24 бит"),
        _ => Localizer.T("AIFF · 16 бит"),
    };

    public static string Extension(this ConversionFormat f) => f switch
    {
        ConversionFormat.Mp3_320 => "mp3",
        ConversionFormat.Aac256 or ConversionFormat.Alac => "m4a",
        ConversionFormat.Flac => "flac",
        ConversionFormat.Wav16 or ConversionFormat.Wav24 => "wav",
        _ => "aiff",
    };

    /// <summary>Можно ли записать теги в такой файл (WAV/AIFF — только звук).</summary>
    public static bool KeepsTags(this ConversionFormat f) => f is not (ConversionFormat.Wav16 or ConversionFormat.Wav24 or ConversionFormat.Aiff16);

    /// <summary>Нужен кодировщик Windows (Media Foundation).</summary>
    public static bool NeedsWindowsEncoder(this ConversionFormat f) => f is ConversionFormat.Mp3_320 or ConversionFormat.Aac256 or ConversionFormat.Alac;
}

/// <summary>
/// Перекодирование одного источника (файл или трек CUE) — как <c>AudioConverter</c> на Mac: звук читается
/// в float, при другой частоте пересчитывается нашим фильтром (<see cref="SincResampler"/>), пишется кодировщиком:
/// WAV/AIFF/FLAC — свои (одинаково на любой системе), MP3/AAC/ALAC — Media Foundation Windows.
/// Больше двух каналов сводится в стерео. Теги и обложка переносятся (кроме WAV/AIFF).
/// </summary>
public static class AudioConverter
{
    public static bool IsAvailable(ConversionFormat format) => !format.NeedsWindowsEncoder() || MediaFoundationEncoder.Supports(format);

    /// <param name="sampleRate">Частота результата; null — как у исходного (MP3 — 32/44,1/48 кГц, AAC — не выше 48 кГц).</param>
    public static void Convert(string path, double? start, double? end, string destination, ConversionFormat format, int? sampleRate = null,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        using var source = AudioDecoding.Open(path, start, end, ct);
        var channels = Math.Min(source.Channels, 2);
        var target = sampleRate ?? source.SampleRate;
        if (format == ConversionFormat.Aac256) target = Math.Min(target, 48000);
        if (format == ConversionFormat.Mp3_320 && target is not (32000 or 44100 or 48000)) target = 44100;
        // Временный файл с тем же расширением: кодировщик Windows выбирает контейнер (MP3/M4A) по расширению.
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, Path.GetFileNameWithoutExtension(destination) + ".part" + Path.GetExtension(destination));
        // Разрядность исходника: 24-битный (и float) — FLAC и ALAC тоже 24 бита, иначе 16 (аудит Mac 01.12, `117163e`).
        var bits = SourceBits(path) > 16 ? 24 : 16;
        try
        {
            var frames = Frames(source, channels, target, progress, ct);
            switch (format)
            {
                case ConversionFormat.Flac:
                    using (var stream = File.Create(temp))
                    using (var writer = new FlacWriter(stream, target, channels, bits))
                        foreach (var block in frames) writer.Write(block);
                    break;
                case ConversionFormat.Wav16 or ConversionFormat.Wav24 or ConversionFormat.Aiff16:
                    using (var stream = File.Create(temp))
                    using (var writer = new PcmWriter(stream, target, channels, format == ConversionFormat.Wav24 ? 24 : 16, aiff: format == ConversionFormat.Aiff16))
                        foreach (var block in frames) writer.Write(block);
                    break;
                default:
                    MediaFoundationEncoder.Encode(frames, temp, format, target, channels, bits);
                    break;
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
            if (format.KeepsTags()) CopyTags(path, destination, start != null || end != null);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>Разрядность исходного файла по тегам (FLAC, WAV, AIFF, ALAC); 0 — неизвестно (MP3, AAC — сжатые).</summary>
    public static int SourceBits(string path)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            return file.Properties.BitsPerSample;
        }
        catch (Exception ex) when (Core.Library.Tagging.IsReadFailure(ex)) { return 0; }
    }

    /// <summary>Звук блоками (float, перемежающиеся каналы) в нужной частоте; больше двух каналов — в стерео.</summary>
    private static IEnumerable<float[]> Frames(IFrameSource source, int channels, int target, IProgress<double>? progress, CancellationToken ct)
    {
        var srcCh = source.Channels;
        var raw = new float[16384 * srcCh];
        var total = Math.Max(1, source.LengthFrames);
        long read = 0;
        var reader = new FuncReader(dst =>
        {
            ct.ThrowIfCancellationRequested();
            var want = dst.Length / channels;
            var n = source.Read(raw.AsSpan(0, Math.Min(raw.Length, want * srcCh)));
            if (n <= 0) return 0;
            for (var i = 0; i < n; i++)
            {
                if (srcCh == channels) { raw.AsSpan(i * srcCh, channels).CopyTo(dst[(i * channels)..]); continue; }
                if (channels == 1) { dst[i] = raw[i * srcCh]; continue; }
                // Больше двух каналов: левые нечётные, правые чётные — простое сведение в стерео.
                float l = 0, r = 0;
                for (var c = 0; c < srcCh; c++) { if (c % 2 == 0) l += raw[i * srcCh + c]; else r += raw[i * srcCh + c]; }
                dst[i * 2] = l / ((srcCh + 1) / 2);
                dst[i * 2 + 1] = r / (srcCh / 2);
            }
            read += n;
            progress?.Report(Math.Min(1, read / (double)total));
            return n;
        });
        var resampler = new SincResampler(channels) { Step = source.SampleRate / (double)target };
        var output = new float[8192 * channels];
        while (true)
        {
            var got = resampler.Render(output, 8192, reader, reader.Ended);
            if (got > 0) { yield return output[..(got * channels)]; continue; }
            if (resampler.Drained) break;
            // Источник кончился — следующий проход доигрывает хвост фильтра.
        }
        progress?.Report(1);
    }

    private sealed class FuncReader(Func<Span<float>, int> read) : IFrameReader
    {
        public bool Ended { get; private set; }
        public int Read(Span<float> destination)
        {
            if (Ended) return 0;
            var n = read(destination);
            if (n <= 0) Ended = true;
            return Math.Max(0, n);
        }
    }

    /// <summary>Теги и обложка исходного файла — в результат (трек CUE — только общие теги образа не переносятся).</summary>
    private static void CopyTags(string source, string destination, bool isSegment)
    {
        try
        {
            using var from = TagLib.File.Create(source);
            using var to = TagLib.File.Create(destination);
            if (!isSegment) from.Tag.CopyTo(to.Tag, overwrite: true);
            else to.Tag.Pictures = from.Tag.Pictures;
            to.Save();
        }
        catch (Exception ex) when (Core.Library.Tagging.IsReadFailure(ex))
        {
            // Теги не перенеслись — звук всё равно сконвертирован.
        }
    }
}

/// <summary>WAV (16/24 бит, little-endian) и AIFF (16 бит, big-endian); размеры дописываются в конце.</summary>
public sealed class PcmWriter : IDisposable
{
    private readonly Stream _stream;
    private readonly int _rate, _channels, _bits;
    private readonly bool _aiff;
    private long _frames;

    public PcmWriter(Stream stream, int rate, int channels, int bits, bool aiff)
    {
        _stream = stream;
        _rate = rate;
        _channels = channels;
        _bits = bits;
        _aiff = aiff;
        WriteHeader();
    }

    public void Write(ReadOnlySpan<float> interleaved)
    {
        var bytes = _bits / 8;
        var buffer = new byte[interleaved.Length * bytes];
        for (var i = 0; i < interleaved.Length; i++)
        {
            var v = interleaved[i];
            if (_bits == 16)
            {
                var s = (short)Math.Clamp((int)Math.Round(v * 32768f), short.MinValue, short.MaxValue);
                if (_aiff) BinaryPrimitives.WriteInt16BigEndian(buffer.AsSpan(i * 2), s);
                else BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * 2), s);
            }
            else
            {
                var s = Math.Clamp((int)Math.Round(v * 8388608.0), -8388608, 8388607);
                buffer[i * 3] = (byte)s;
                buffer[i * 3 + 1] = (byte)(s >> 8);
                buffer[i * 3 + 2] = (byte)(s >> 16);
            }
        }
        _stream.Write(buffer);
        _frames += interleaved.Length / _channels;
    }

    private void WriteHeader()
    {
        var data = _frames * _channels * (_bits / 8);
        var h = new List<byte>();
        if (!_aiff)
        {
            void Str(string s) => h.AddRange(System.Text.Encoding.ASCII.GetBytes(s));
            void U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); h.AddRange(b); }
            void U16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); h.AddRange(b); }
            Str("RIFF"); U32((uint)(36 + data)); Str("WAVE"); Str("fmt "); U32(16); U16(1); U16((ushort)_channels);
            U32((uint)_rate); U32((uint)(_rate * _channels * _bits / 8)); U16((ushort)(_channels * _bits / 8)); U16((ushort)_bits);
            Str("data"); U32((uint)data);
        }
        else
        {
            void Str(string s) => h.AddRange(System.Text.Encoding.ASCII.GetBytes(s));
            void U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); h.AddRange(b); }
            void U16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); h.AddRange(b); }
            Str("FORM"); U32((uint)(4 + 26 + 16 + data)); Str("AIFF");
            Str("COMM"); U32(18); U16((ushort)_channels); U32((uint)_frames); U16(16); h.AddRange(Extended(_rate));
            Str("SSND"); U32((uint)(8 + data)); U32(0); U32(0);
        }
        _stream.Write(h.ToArray());
    }

    /// <summary>Частота в 80-битном формате IEEE (поле AIFF).</summary>
    private static byte[] Extended(double value)
    {
        var exponent = 16383 + (int)Math.Floor(Math.Log2(value));
        var mantissa = (ulong)(value / Math.Pow(2, exponent - 16383 - 63));
        var b = new byte[10];
        b[0] = (byte)(exponent >> 8);
        b[1] = (byte)exponent;
        for (var i = 0; i < 8; i++) b[2 + i] = (byte)(mantissa >> (56 - 8 * i));
        return b;
    }

    public void Dispose()
    {
        if (_stream.CanSeek)
        {
            var end = _stream.Position;
            _stream.Position = 0;
            WriteHeader();
            _stream.Position = end;
        }
        _stream.Flush();
    }
}

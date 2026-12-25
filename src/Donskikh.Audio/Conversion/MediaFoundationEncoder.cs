using NAudio.MediaFoundation;
using NAudio.Wave;

namespace Donskikh.Audio.Conversion;

/// <summary>
/// MP3 320, AAC 256 и ALAC — системными кодировщиками Windows (Media Foundation, через NAudio). На других системах
/// недоступно: конвертер предлагает FLAC/WAV/AIFF.
/// </summary>
public static class MediaFoundationEncoder
{
    /// <summary>ALAC в Media Foundation (Windows 10+).</summary>
    private static readonly Guid Alac = new("63616C61-0000-0010-8000-00AA00389B71");
    private static bool? _available;

    public static bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            if (_available is { } known) return known;
            try
            {
                MediaFoundationApi.Startup();
                _available = NAudio.Wave.MediaFoundationEncoder.SelectMediaType(AudioSubtypes.MFAudioFormat_MP3, new WaveFormat(44100, 16, 2), 320000) != null;
            }
            catch (Exception) { _available = false; }
            return _available.Value;
        }
    }

    private static readonly Dictionary<ConversionFormat, bool> Supported = [];

    /// <summary>
    /// Формат работает в этой Windows: пробное кодирование 0,1 с тишины (ALAC есть не во всех сборках Windows,
    /// и без пробы ошибка была бы видна только на настоящем файле).
    /// </summary>
    public static bool Supports(ConversionFormat format)
    {
        if (!IsAvailable) return false;
        lock (Supported)
        {
            if (Supported.TryGetValue(format, out var known)) return known;
            var dir = Directory.CreateTempSubdirectory("donskikh-mf-").FullName;
            var ok = false;
            try
            {
                Encode([new float[4410 * 2]], Path.Combine(dir, "probe." + format.Extension()), format, 44100, 2);
                ok = new FileInfo(Path.Combine(dir, "probe." + format.Extension())).Length > 0;
            }
            catch (Exception) { ok = false; }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
            Supported[format] = ok;
            return ok;
        }
    }

    /// <param name="bits">Разрядность для ALAC: 24 — из 24-битного исходника (Mac 1.1.14: «ALAC из 24 бит — 24 бита»).
    /// MP3 и AAC — всегда 16.</param>
    public static void Encode(IEnumerable<float[]> blocks, string destination, ConversionFormat format, int rate, int channels, int bits = 16)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Кодировщик MP3/AAC/ALAC есть только в Windows");
        MediaFoundationApi.Startup();
        if (format != ConversionFormat.Alac) bits = 16;
        // Кодировщик ALAC этой Windows не принимает 24 бита — тогда 16 (как раньше), а не ошибка.
        if (bits == 24 && NAudio.Wave.MediaFoundationEncoder.SelectMediaType(Alac, new WaveFormat(rate, 24, channels), 0) == null) bits = 16;
        var input = new BlockProvider(blocks, new WaveFormat(rate, bits, channels));
        var (subtype, bitrate) = format switch
        {
            ConversionFormat.Mp3_320 => (AudioSubtypes.MFAudioFormat_MP3, 320000),
            ConversionFormat.Aac256 => (AudioSubtypes.MFAudioFormat_AAC, channels == 1 ? 128000 : 256000),
            _ => (Alac, 0),
        };
        var mediaType = NAudio.Wave.MediaFoundationEncoder.SelectMediaType(subtype, input.WaveFormat, bitrate)
                        ?? throw new NotSupportedException($"В этой Windows нет кодировщика «{format.Title()}»");
        using var encoder = new NAudio.Wave.MediaFoundationEncoder(mediaType);
        encoder.Encode(destination, input);
    }

    /// <summary>Блоки float → 16 или 24 бита PCM для кодировщика.</summary>
    private sealed class BlockProvider(IEnumerable<float[]> blocks, WaveFormat format) : IWaveProvider
    {
        private readonly IEnumerator<float[]> _blocks = blocks.GetEnumerator();
        private byte[] _pending = [];
        private int _offset;
        public WaveFormat WaveFormat { get; } = format;

        public int Read(Span<byte> buffer)
        {
            var count = buffer.Length;
            var done = 0;
            while (done < count)
            {
                if (_offset >= _pending.Length)
                {
                    if (!_blocks.MoveNext()) break;
                    var block = _blocks.Current;
                    var width = WaveFormat.BitsPerSample / 8;
                    var scale = 1 << (WaveFormat.BitsPerSample - 1);
                    _pending = new byte[block.Length * width];
                    for (var i = 0; i < block.Length; i++)
                    {
                        var s = (int)Math.Clamp(Math.Round(block[i] * (double)scale), -scale, scale - 1);
                        for (var b = 0; b < width; b++) _pending[i * width + b] = (byte)(s >> (8 * b));
                    }
                    _offset = 0;
                }
                var n = Math.Min(count - done, _pending.Length - _offset);
                _pending.AsSpan(_offset, n).CopyTo(buffer[done..]);
                _offset += n;
                done += n;
            }
            return done;
        }
    }
}

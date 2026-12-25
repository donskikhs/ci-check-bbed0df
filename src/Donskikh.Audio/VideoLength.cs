using Donskikh.Core.Library;

namespace Donskikh.Audio;

/// <summary>
/// Настоящая длина звука в видео. Если длина записана только в контейнере (MKV, WebM, FLV, AVI с PCM), обёртка SoundFlow
/// пересчитывает микросекунды в кадры с перепутанными множителями: длина выходит больше в 10¹²/частота² раз
/// (44,1 кГц — в 514 раз: двухсекундный MKV «длился» 17 минут). Какая из двух длин верна, видно по заголовку файла.
/// </summary>
internal static class VideoLength
{
    /// <summary>Исправленная длина в кадрах; null — длина декодера верна или проверить её нечем.</summary>
    public static long? RealFrames(string path, long decoderFrames, int sampleRate)
    {
        if (sampleRate <= 0 || Path.GetExtension(path).ToLowerInvariant() is not (".mkv" or ".mka" or ".webm" or ".avi" or ".flv")) return null;
        if (ContainerSeconds(path) is not { } seconds) return null;
        return Choose(decoderFrames, seconds, sampleRate);
    }

    internal static long? Choose(long decoderFrames, double containerSeconds, int sampleRate)
    {
        if (!double.IsFinite(containerSeconds) || containerSeconds <= 0) return null;
        var raw = decoderFrames / (double)sampleRate;
        var unswapped = raw * sampleRate * (double)sampleRate / 1e12;
        // Заголовок говорит о видео или округлён — он только выбирает между двумя длинами, точнее сама длина декодера.
        bool Near(double s) => s > 0 && Math.Abs(s - containerSeconds) <= Math.Max(1, containerSeconds * 0.2);
        if (Near(raw)) return null;
        if (Near(unswapped)) return (long)Math.Round(unswapped * sampleRate);
        // Не подошла ни одна: заголовку верим, только если у декодера длины нет или она невозможная, — иначе обрезался бы конец.
        return raw <= 0 || raw > containerSeconds * 20 ? (long)Math.Round(containerSeconds * sampleRate) : null;
    }

    private static double? ContainerSeconds(string path)
    {
        try
        {
            if (Path.GetExtension(path).Equals(".flv", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return FlvSeconds(stream);
            }
            using var file = MetadataReader.OpenTags(path);
            return file.Properties?.Duration.TotalSeconds;
        }
        catch (Exception ex) when (Tagging.IsReadFailure(ex)) { return null; }
    }

    /// <summary>
    /// Длина FLV по времени первого и последнего кадров: в заголовке её может не быть (запись эфира). Последний кадр
    /// находится с конца — за каждым записан его размер. Недописанный файл (конец не сходится) — null.
    /// </summary>
    internal static double? FlvSeconds(Stream stream)
    {
        var head = new byte[9];
        if (stream.ReadAtLeast(head, 9, throwOnEndOfStream: false) < 9 || head[0] != 'F' || head[1] != 'L' || head[2] != 'V') return null;
        var first = (long)(head[5] << 24 | head[6] << 16 | head[7] << 8 | head[8]) + 4;
        long? start = null, end = null;
        for (var at = first; start == null && Tag(at) is { } tag; at = tag.Next)
            if (tag.IsMedia) start = tag.Milliseconds;
        var size = new byte[4];
        for (var tail = stream.Length; end == null && tail - 4 > first;)
        {
            stream.Position = tail - 4;
            stream.ReadExactly(size);
            var length = (long)(uint)(size[0] << 24 | size[1] << 16 | size[2] << 8 | size[3]);
            var at = tail - 4 - length;
            if (length < 11 || at < first || Tag(at) is not { } tag || tag.Next != tail) return null;
            if (tag.IsMedia) end = tag.Milliseconds;
            tail = at;
        }
        return end > start ? (end - start) / 1000.0 : null;

        (bool IsMedia, long Milliseconds, long Next)? Tag(long at)
        {
            var b = new byte[11];
            if (at < 0 || at + 11 > stream.Length) return null;
            stream.Position = at;
            stream.ReadExactly(b);
            return (b[0] is 8 or 9, (uint)(b[7] << 24 | b[4] << 16 | b[5] << 8 | b[6]), at + 11 + (b[1] << 16 | b[2] << 8 | b[3]) + 4);
        }
    }
}

namespace Donskikh.Core.DJ;

/// <summary>
/// Разница шкал времени Serato и плеера у MP3 (как <c>SeratoTimeline</c> Mac 1.1.18). Первый кадр у файлов LAME/Lavc — служебный
/// (Info/Xing): наш декодер его пропускает и отрезает задержку кодировщика, а Serato играет его как тишину. То же место трека в
/// Serato позже на кадр плюс задержку — 39 мс при 44,1 кГц.
/// <para>Замер 23.12.2026 нашим декодером (miniaudio), щелчки в известных местах: с полем LAME отрезаются задержка и 529 отсчётов
/// декодера, без поля LAME — ничего, поэтому там сдвиг меньше на 529. У файлов без служебного кадра шкалы совпадают.</para>
/// </summary>
public static class SeratoTimeline
{
    private const int DecoderDelay = 529;

    /// <summary>Отметка плеера (и Mac 1.1.18): метки в этом файле — в шкале Serato.</summary>
    public const string MarkDescription = "DONSKIKH Serato Timeline";
    /// <summary>Кадр, который рядом с «Markers2» всегда пишет Serato и никогда не писал плеер.</summary>
    public const string LegacyDescription = "Serato Markers_";

    /// <summary>На сколько секунд время Serato больше времени плеера. Не MP3 — 0. Файл не читается — исключение.</summary>
    public static double Shift(string path)
    {
        if (!Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return 0;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long start = 0;
        var head = new byte[10];
        while (true) // тегов ID3 в начале бывает несколько подряд
        {
            stream.Position = start;
            if (stream.ReadAtLeast(head, 10, throwOnEndOfStream: false) < 10 || head[0] != 'I' || head[1] != 'D' || head[2] != '3') break;
            start += 10 + ((head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14 | (head[8] & 0x7F) << 7 | (head[9] & 0x7F)) + (head[3] == 4 && (head[5] & 0x10) != 0 ? 10 : 0);
        }
        stream.Position = start;
        var buffer = new byte[64 * 1024];
        return Shift(buffer.AsSpan(0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)));
    }

    /// <summary>То же по началу звука (после тегов ID3).</summary>
    internal static double Shift(ReadOnlySpan<byte> b)
    {
        for (var i = 0; i + 4 <= b.Length; i++)
        {
            if (b[i] != 0xFF || (b[i + 1] & 0xE0) != 0xE0) continue;
            int version = b[i + 1] >> 3 & 3, layer = b[i + 1] >> 1 & 3, bitrate = b[i + 2] >> 4, rate = b[i + 2] >> 2 & 3;
            if (version == 1 || layer != 1 || bitrate is 0 or 15 || rate == 3) continue;
            bool mono = b[i + 3] >> 6 == 3, mpeg1 = version == 3;
            var tag = i + 4 + (mpeg1 ? (mono ? 17 : 32) : mono ? 9 : 17);
            if (tag + 8 > b.Length || !(b.Slice(tag, 4).SequenceEqual("Info"u8) || b.Slice(tag, 4).SequenceEqual("Xing"u8))) return 0;
            var flags = b[tag + 7];
            var lame = tag + 8 + ((flags & 1) != 0 ? 4 : 0) + ((flags & 2) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
            var delay = lame + 24 <= b.Length && b[lame] != 0 ? b[lame + 21] << 4 | b[lame + 22] >> 4 : -DecoderDelay;
            var sampleRate = new[] { 44_100.0, 48_000, 32_000 }[rate] / (mpeg1 ? 1 : version == 2 ? 2 : 4);
            return ((mpeg1 ? 1152 : 576) + delay) / sampleRate;
        }
        return 0;
    }
}

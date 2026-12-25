namespace Donskikh.Audio;

/// <summary>
/// Задержка декодера MP3 (529 отсчётов). Декодер miniaudio отрезает её сам, только если в первом кадре
/// есть заголовок Xing/Info (LAME). Apple (Mac-версия) отрезает её всегда — без этой поправки у MP3 без
/// заголовка сетка долей, метки и время сдвигались на 12 мс относительно Mac (сверка на треках автора, этап 5).
/// </summary>
public static class Mp3Header
{
    public const int DecoderDelay = 529;

    /// <summary>Сколько кадров отрезать в начале файла сверх того, что отрезает miniaudio.</summary>
    public static int ExtraLeadingFrames(string path)
    {
        try { return HasInfoFrame(path) ? 0 : DecoderDelay; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    /// <summary>Первый кадр — служебный Xing/Info (или VBRI): по нему декодер знает задержку и длину.</summary>
    public static bool HasInfoFrame(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var head = new byte[10];
        if (stream.Read(head) < 10) return false;
        long start = 0;
        if (head[0] == 'I' && head[1] == 'D' && head[2] == '3')
        {
            start = 10 + ((head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14 | (head[8] & 0x7F) << 7 | (head[9] & 0x7F));
            if ((head[5] & 0x10) != 0) start += 10; // нижний колонтитул ID3v2.4
        }
        stream.Position = start;
        var buffer = new byte[64 * 1024];
        var length = stream.Read(buffer);
        for (var i = 0; i + 4 <= length; i++)
        {
            if (buffer[i] != 0xFF || (buffer[i + 1] & 0xE0) != 0xE0) continue;
            var version = (buffer[i + 1] >> 3) & 3;       // 3 — MPEG-1, 2 — MPEG-2, 0 — MPEG-2.5
            var layer = (buffer[i + 1] >> 1) & 3;         // 1 — Layer III
            var bitrate = buffer[i + 2] >> 4;
            var rate = (buffer[i + 2] >> 2) & 3;
            if (version == 1 || layer != 1 || bitrate is 0 or 15 || rate == 3) continue;
            var mono = (buffer[i + 3] >> 6) == 3;
            var side = version == 3 ? (mono ? 17 : 32) : (mono ? 9 : 17);
            var tag = i + 4 + side;
            if (tag + 4 <= length && (Is(buffer, tag, "Xing") || Is(buffer, tag, "Info"))) return true;
            return i + 40 <= length && Is(buffer, i + 36, "VBRI");
        }
        return false;
    }

    private static bool Is(byte[] b, int at, string text)
    {
        for (var k = 0; k < text.Length; k++) if (b[at + k] != text[k]) return false;
        return true;
    }
}

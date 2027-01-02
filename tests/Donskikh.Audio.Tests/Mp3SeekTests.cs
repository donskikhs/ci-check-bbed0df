using System.Diagnostics;

namespace Donskikh.Audio.Tests;

/// <summary>Быстрая перемотка MP3 по указателю кадров — бит в бит как чтение подряд.</summary>
public class Mp3SeekTests
{
    /// <summary>Длинный MP3: звуковые кадры tone.mp3 подряд <paramref name="copies"/> раз (с заголовком Info или без).</summary>
    internal static string LongMp3(int copies, bool keepInfo)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"));
        var i = 0;
        if (bytes[0] == 'I' && bytes[1] == 'D' && bytes[2] == '3')
            i = 10 + ((bytes[6] & 0x7F) << 21 | (bytes[7] & 0x7F) << 14 | (bytes[8] & 0x7F) << 7 | (bytes[9] & 0x7F));
        while (!(bytes[i] == 0xFF && (bytes[i + 1] & 0xE0) == 0xE0)) i++;
        int[] kbps = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        int[] rates = [44100, 48000, 32000];
        var infoSize = 144000 * kbps[bytes[i + 2] >> 4] / rates[(bytes[i + 2] >> 2) & 3] + ((bytes[i + 2] >> 1) & 1);
        var frames = bytes[(i + infoSize)..];
        // Хвост ID3v1 (если есть) не повторяем.
        if (frames.Length > 128 && frames[^128] == 'T' && frames[^127] == 'A' && frames[^126] == 'G') frames = frames[..^128];
        var path = Path.Combine(Path.GetTempPath(), $"long-{Guid.NewGuid():N}.mp3");
        using (var f = File.Create(path))
        {
            if (keepInfo) f.Write(bytes, 0, i + infoSize);
            for (var c = 0; c < copies; c++) f.Write(frames);
        }
        return path;
    }

    private static float[] ReadAll(IFrameSource s)
    {
        var list = new List<float>();
        var buf = new float[8192 * s.Channels];
        int n;
        while ((n = s.Read(buf)) > 0) list.AddRange(buf.AsSpan(0, n * s.Channels).ToArray());
        return [.. list];
    }

    [Fact]
    public void SeekMatchesSequentialReadingBitExact()
    {
        // Без заголовка Info: в склеенном файле он сообщал бы длину исходной секунды.
        var path = LongMp3(40, keepInfo: false);
        try
        {
            using var whole = AudioDecoding.Open(path);
            var ch = whole.Channels;
            var reference = ReadAll(whole);
            var length = reference.Length / ch;
            Assert.True(length > 30 * whole.SampleRate, $"длина {length}");
            using var s = AudioDecoding.Open(path);
            var targets = new long[] { length - 5000, 12345, length / 2, 70000, length / 3 + 17, 5, length - 1200 };
            foreach (var target in targets)
            {
                var watch = Stopwatch.StartNew();
                s.Seek(target);
                var got = new float[1000 * ch];
                var n = s.Read(got);
                Assert.True(n > 0, $"после перехода на {target} ничего не прочитано");
                for (var i = 0; i < n * ch; i++)
                    Assert.True(got[i] == reference[target * ch + i], $"переход на {target}: отсчёт {i} = {got[i]}, ожидалось {reference[target * ch + i]}");
                Assert.True(watch.ElapsedMilliseconds < 400, $"переход на {target}: {watch.ElapsedMilliseconds} мс");
            }
            // Конец файла не «проскакивает» (у декодера с середины нет настоящей длины).
            s.Seek(length - 100);
            var tail = ReadAll(s);
            Assert.Equal(100 * ch, tail.Length);
        }
        finally { File.Delete(path); }
    }
}

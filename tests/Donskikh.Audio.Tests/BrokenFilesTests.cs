using Donskikh.Core.Library;

namespace Donskikh.Audio.Tests;

/// <summary>
/// Битые и странные файлы: пустые, обрезанные, мусор с «музыкальным» расширением, чужое содержимое под расширением,
/// огромный тег. Медиатека их принимает без падения, а открытие звука — понятная ошибка, а не сбой программы.
/// </summary>
public sealed class BrokenFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-broken-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private string Make(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, "music", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private Dictionary<string, string> MakeAll()
    {
        var rnd = new Random(7);
        byte[] Junk(int n) { var b = new byte[n]; rnd.NextBytes(b); return b; }
        var mp3 = File.ReadAllBytes(Fixture("tone.mp3"));
        var flac = File.ReadAllBytes(Fixture("tone.flac"));
        var wav = File.ReadAllBytes(Fixture("tone.wav"));
        var bigTag = new byte[10 + 3_000_000]; // ID3v2 на 3 МБ из нулей, потом настоящий MP3
        "ID3"u8.CopyTo(bigTag); bigTag[3] = 3;
        var size = bigTag.Length - 10;
        bigTag[6] = (byte)((size >> 21) & 0x7F); bigTag[7] = (byte)((size >> 14) & 0x7F); bigTag[8] = (byte)((size >> 7) & 0x7F); bigTag[9] = (byte)(size & 0x7F);
        return new()
        {
            ["пустой"] = Make("пустой.flac", []),
            ["мусор"] = Make("мусор.mp3", Junk(50_000)),
            ["обрезанный mp3"] = Make("обрезанный.mp3", mp3[..(mp3.Length / 3)]),
            ["обрезанный flac"] = Make("обрезанный.flac", flac[..(flac.Length / 2)]),
            ["заголовок wav"] = Make("заголовок.wav", wav[..44]),
            ["wav под видом mp3"] = Make("на самом деле wav.mp3", wav),
            ["мусор m4a"] = Make("мусор.m4a", Junk(4096)),
            ["мусор ogg"] = Make("мусор.ogg", [.. "OggS"u8, .. Junk(3000)]),
            ["огромный тег"] = Make("огромный тег.mp3", [.. bigTag, .. mp3]),
        };
    }

    [Fact]
    public void LibraryImportsWithoutCrashing()
    {
        MakeAll();
        using var db = new Donskikh.Core.Database.LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var result = new LibraryImporter(db).ImportFolder(Path.Combine(_dir, "music"));
        var tracks = new Donskikh.Core.Database.LibraryRepository(db).AllTracks();
        // Все файлы — в медиатеке (как на Mac: плохой файл виден и его можно убрать), ничего не упало.
        Assert.Equal(9, tracks.Count);
        Assert.All(tracks, t => Assert.False(string.IsNullOrWhiteSpace(t.Title)));
        Assert.True(result.Added == 9, $"добавлено {result.Added}");
    }

    [Fact]
    public void DecodingFailsCleanlyOrPlays()
    {
        foreach (var (name, path) in MakeAll())
        {
            try
            {
                using var source = AudioDecoding.Open(path);
                var buffer = new float[4096 * Math.Max(source.Channels, 1)];
                var total = 0L;
                for (var i = 0; i < 2000; i++)
                {
                    var read = source.Read(buffer);
                    if (read <= 0) break;
                    total += read;
                    Assert.All(buffer.AsSpan(0, read).ToArray(), v => Assert.True(float.IsFinite(v), $"{name}: не число в звуке"));
                }
                if (name is "огромный тег" or "wav под видом mp3") Assert.True(total > 1000, $"{name}: звука нет");
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or InvalidOperationException
                                        or ArgumentException or EndOfStreamException || ex.GetType().Namespace?.StartsWith("SoundFlow") == true)
            {
                Assert.DoesNotContain(name, new[] { "огромный тег" }); // настоящий MP3 за огромным тегом должен играть
            }
        }
    }

    /// <summary>Испорченный тег «больше файла» и мусор перед звуком: звук есть — он играет (отчёт 5241f0).</summary>
    [Fact]
    public void Mp3WithBrokenBeginningStillPlays()
    {
        var mp3 = File.ReadAllBytes(Fixture("tone.mp3"));
        byte[] badTag = [.. "ID3"u8, 3, 0, 0, 0x7F, 0x7F, 0x7F, 0x7F, .. new byte[40]];
        var audio = Mp3Seeker.Index(mp3).Offsets[0];
        using var source = AudioDecoding.Open(Make("плохой тег.mp3", [.. badTag, .. mp3[(int)audio..]]));
        var buffer = new float[source.SampleRate * source.Channels];
        var loud = 0f;
        for (int n; (n = source.Read(buffer)) > 0;) loud = Math.Max(loud, buffer.AsSpan(0, n * source.Channels).ToArray().Max(Math.Abs));
        Assert.True(loud > 0.05f, $"громкость {loud}");
        source.Seek(1000);
        Assert.True(source.Read(buffer) > 0);
    }

    private static long CountFrames(IFrameSource source)
    {
        var buffer = new float[8192 * source.Channels];
        long total = 0;
        for (int n; (n = source.Read(buffer)) > 0;) total += n;
        return total;
    }

    /// <summary>Ложный «кадр» в мусоре: декодер открывается на нём и тут же кончается — звук дальше в файле терялся (W10 №17).</summary>
    [Fact]
    public void DecoderThatOpensButGivesNoSoundIsRescued()
    {
        var mp3 = File.ReadAllBytes(Fixture("tone.mp3"));
        var audio = mp3[(int)Mp3Seeker.Index(mp3).Offsets[0]..];
        long clean;
        using (var source = AudioDecoding.Open(Make("целый.mp3", audio))) clean = CountFrames(source);
        // Заголовок WAV без звука, а за ним — MP3: читатель WAV открывается, кадров — ноль.
        var path = Make("пустой заголовок.wav", [.. Wav([]), .. audio]);
        using (var source = AudioDecoding.Open(path))
        {
            Assert.InRange(CountFrames(source), clean - 2 * 1152, clean + 2 * 1152);
            source.Seek(5000);
            Assert.True(source.Read(new float[1000 * source.Channels]) > 0);
        }
        Assert.InRange(AudioDecoding.Probe(path)!.Value.Duration, clean / 48_000.0 - 0.2, clean / 44_100.0 + 0.2);
        var quality = QualityReaderSamples(path);
        Assert.True(quality > clean / 2, $"проверка качества прочла {quality}");
    }

    /// <summary>WAV 16 бит, стерео, 44,1 кГц с заголовком ровно 44 байта.</summary>
    private static byte[] Wav(byte[] sound) =>
    [
        .. "RIFF"u8, .. BitConverter.GetBytes(36 + sound.Length), .. "WAVEfmt "u8, 16, 0, 0, 0, 1, 0, 2, 0, .. BitConverter.GetBytes(44_100),
        .. BitConverter.GetBytes(44_100 * 4), 4, 0, 16, 0, .. "data"u8, .. BitConverter.GetBytes(sound.Length), .. sound,
    ];

    private static int QualityReaderSamples(string path)
    {
        using var source = AudioDecoding.Open(path);
        return Donskikh.Audio.Analysis.QualityReader.ReadSegments(source).Length;
    }

    /// <summary>Начало звука ищется по кускам: у большого файла читается только начало, далёкое не ищется вовсе.</summary>
    [Fact]
    public void RunIsFoundWithoutReadingTheWholeFile()
    {
        var mp3 = File.ReadAllBytes(Fixture("tone.mp3"));
        var audio = mp3[(int)Mp3Seeker.Index(mp3).Offsets[0]..];
        var path = Make("большой.mp3", []);
        using (var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
        {
            file.Write(new byte[300_000]);
            file.Write(audio);
            file.SetLength(700L * 1024 * 1024); // разреженный: на диске места почти не занимает
            file.Position = 0;
            var bytes = new Mp3Seeker.FileBytes(file);
            Assert.Equal(300_000, Mp3Seeker.FirstRun(bytes, 20));
            Assert.True(bytes.BytesRead < 2_000_000, $"прочитано {bytes.BytesRead}");
        }
        using (var source = AudioDecoding.Open(path)) Assert.True(source.Read(new float[8192 * source.Channels]) > 0); // раньше файлы больше 512 МБ не спасались

        using var zeros = new FileStream(Make("нули.mp3", []), FileMode.Create, FileAccess.ReadWrite);
        zeros.SetLength(700L * 1024 * 1024);
        var empty = new Mp3Seeker.FileBytes(zeros);
        Assert.Equal(-1, Mp3Seeker.FirstRun(empty, 20));
        Assert.True(empty.BytesRead < Mp3Seeker.RunSearchLimit * 1.2, $"прочитано {empty.BytesRead}");
    }

    /// <summary>Короткий и тихий файл — законный: его звук не подменяется и не теряется, перемотка в начало точна.</summary>
    [Fact]
    public void ShortAndSilentFilesStayAsTheyAre()
    {
        byte[] Cut(int frames, bool silent)
        {
            var sound = new byte[frames * 4];
            for (var i = 0; !silent && i < frames * 2; i++) BitConverter.TryWriteBytes(sound.AsSpan(i * 2), (short)(i * 37 % 20_000));
            return Wav(sound);
        }
        foreach (var (frames, silent) in new[] { (100, false), (100, true), (4608, false), (20_000, true) })
        {
            using var source = AudioDecoding.Open(Make($"{frames}-{silent}.wav", Cut(frames, silent)));
            Assert.Equal(frames, source.LengthFrames);
            var first = new float[64 * source.Channels];
            Assert.Equal(64, source.Read(first));
            source.Seek(0);
            Assert.Equal(frames, CountFrames(source));
            source.Seek(0);
            var again = new float[64 * source.Channels];
            source.Read(again);
            Assert.Equal(first, again);
        }
        using var none = AudioDecoding.Open(Make("ноль кадров.wav", Cut(0, false)));
        Assert.Equal(0, CountFrames(none));
    }

    [Fact]
    public void UnreadableFileSaysWhy()
    {
        string Why(string name, byte[] bytes) => Assert.Throws<InvalidDataException>(() => AudioDecoding.Open(Make(name, bytes))).Message;
        Assert.Contains("пустой", Why("a.mp3", []));
        Assert.Contains("страница сайта", Why("b.mp3", [.. "<!DOCTYPE html><html>"u8, .. new byte[500]]));
        Assert.Contains("нули", Why("c.mp3", new byte[5000]));
    }
}

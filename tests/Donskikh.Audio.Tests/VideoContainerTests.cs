using Donskikh.Core.Library;

namespace Donskikh.Audio.Tests;

/// <summary>Видео в медиатеке — ради звука: MP4/M4V/MOV (тот же контейнер ISO, что у M4A) открываются FFmpeg.</summary>
public sealed class VideoContainerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-video-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Theory]
    [InlineData(".mp4")]
    [InlineData(".m4v")]
    [InlineData(".mov")]
    public void IsoVideoContainersPlayTheirSound(string extension)
    {
        var path = Path.Combine(_dir, "клип" + extension);
        File.Copy(Fixture("tone-aac.m4a"), path);
        Assert.True(AudioFormats.IsSupported(path));
        Assert.True(AudioFormats.IsVideo(path) || extension == ".mka");
        using var source = AudioDecoding.Open(path);
        var buffer = new float[4096 * source.Channels];
        long total = 0;
        double peak = 0;
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            total += read / source.Channels;
            for (var i = 0; i < read; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
        }
        Assert.True(total >= source.SampleRate * 0.4, $"кадров: {total}");
        Assert.True(peak > 0.05, $"тишина: {peak}");
        var track = MetadataReader.Read(path, null, 0);
        Assert.True(track.Duration > 0.4, $"длительность {track.Duration}");
    }

    private static (double Seconds, double Peak) ReadAll(IFrameSource source)
    {
        var buffer = new float[4096 * source.Channels];
        long total = 0;
        double peak = 0;
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            total += read;
            for (var i = 0; i < read * source.Channels; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
        }
        return ((double)total / source.SampleRate, peak);
    }

    /// <summary>
    /// Настоящие видео (1 с, картинка 32×32, тон 440 Гц; сделаны ffmpeg): звук читается целиком, длина — у декодера и
    /// в медиатеке — около секунды (обёртка SoundFlow для FLV, MKV и AVI с PCM отвечала в сотни раз больше).
    /// </summary>
    [Theory]
    [InlineData("aac.3gp", "3GP")]
    [InlineData("aac.3g2", "3G2")]
    [InlineData("mp3.avi", "AVI")]
    [InlineData("pcm.avi", "AVI")]
    [InlineData("wma.wmv", "WMV")]
    [InlineData("mp3.flv", "FLV")]
    [InlineData("aac.flv", "FLV")]
    [InlineData("aac.ts", "TS")]
    [InlineData("ac3.m2ts", "TS")]
    [InlineData("ac3.mts", "TS")]
    [InlineData("mp2.mpg", "MPG")]
    [InlineData("mp2.mpeg", "MPG")]
    [InlineData("aac.mkv", "MKV")]
    public void VideoFilesPlayWithRealLength(string name, string format)
    {
        var path = Fixture(Path.Combine("video", name));
        Assert.True(AudioFormats.IsSupported(path) && AudioFormats.IsVideo(path) && !AudioFormats.IsTypeScriptSource(path));
        using var source = AudioDecoding.Open(path);
        var length = (double)source.LengthFrames / source.SampleRate;
        Assert.InRange(length, 0.9, 1.1);
        var (seconds, peak) = ReadAll(source);
        Assert.InRange(seconds, 0.85, 1.1);
        Assert.InRange(peak, 0.05, 0.5);
        source.Seek(source.SampleRate / 2); // перемотка — от начала файла с пропуском
        Assert.InRange(ReadAll(source).Seconds, seconds - 0.51, seconds - 0.49);

        MetadataReader.SoundProbe = AudioDecoding.Probe;
        var track = MetadataReader.Read(path, null, 0);
        Assert.InRange(track.Duration, 0.9, 1.1);
        Assert.Equal((format, source.SampleRate, source.Channels), (track.Format, track.SampleRate, track.Channels));
    }

    [Fact]
    public void VideoWithoutSoundIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => AudioDecoding.Open(Fixture("video/silent.avi")));
        Assert.Null(AudioDecoding.Probe(Fixture("video/silent.avi")));
    }

    /// <summary>Расширения из медиатеки, имён которых фабрика SoundFlow не знает, тоже открываются.</summary>
    [Theory]
    [InlineData("tone-aac.m4a", ".m4b")]
    [InlineData("tone.aac", ".adts")]
    public void ExtensionsUnknownToFactoryOpen(string fixture, string extension)
    {
        var path = Path.Combine(_dir, "звук" + extension);
        File.Copy(Fixture(fixture), path);
        using var source = AudioDecoding.Open(path);
        Assert.True(ReadAll(source).Seconds > 0.4);
    }

    [Theory]
    [InlineData(44100, 2.0, 2.02)]
    [InlineData(48000, 2400.5, 2401.0)]
    public void SwappedLengthIsRestoredOnlyWhenHeaderSaysSo(int rate, double real, double header)
    {
        var swapped = (long)(real * 1e12 / rate); // микросекунды × 10⁶ / частота вместо микросекунды × частота / 10⁶
        Assert.Equal(real, VideoLength.Choose(swapped, header, rate)!.Value / (double)rate, 2);
        Assert.Null(VideoLength.Choose((long)(real * rate), header, rate)); // верную не трогаем
        Assert.Equal(header, VideoLength.Choose(0, header, rate)!.Value / (double)rate, 2); // длины нет — из заголовка
        Assert.Null(VideoLength.Choose(swapped, double.NaN, rate));
    }

    [Fact]
    public void FlvLengthSurvivesBrokenFiles()
    {
        var bytes = File.ReadAllBytes(Fixture("video/aac.flv"));
        Assert.InRange(VideoLength.FlvSeconds(new MemoryStream(bytes))!.Value, 0.9, 1.1);
        Assert.Null(VideoLength.FlvSeconds(new MemoryStream(bytes, 0, bytes.Length - 5)));
        Assert.Null(VideoLength.FlvSeconds(new MemoryStream(bytes, 0, 9)));
        Assert.Null(VideoLength.FlvSeconds(new MemoryStream(new byte[64])));
    }
}

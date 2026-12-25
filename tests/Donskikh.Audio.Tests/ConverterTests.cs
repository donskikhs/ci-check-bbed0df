using Donskikh.Audio.Conversion;

namespace Donskikh.Audio.Tests;

public class ConverterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-conv-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static float[] ReadAll(string path)
    {
        using var s = AudioDecoding.Open(path);
        var list = new List<float>();
        var buf = new float[8192 * s.Channels];
        int n;
        while ((n = s.Read(buf)) > 0) list.AddRange(buf.AsSpan(0, n * s.Channels).ToArray());
        return [.. list];
    }

    [Theory]
    [InlineData(ConversionFormat.Flac, 16)]
    [InlineData(ConversionFormat.Wav16, 16)]
    [InlineData(ConversionFormat.Wav24, 24)]
    [InlineData(ConversionFormat.Aiff16, 16)]
    public void LosslessFormatsReadBackExactly(ConversionFormat format, int bits)
    {
        var source = Fixture("tone.flac");
        var dest = Path.Combine(_dir, "out." + format.Extension());
        var progress = new List<double>();
        AudioConverter.Convert(source, null, null, dest, format, progress: new Progress<double>(progress.Add));
        var original = ReadAll(source);
        var result = ReadAll(dest);
        Assert.Equal(original.Length, result.Length);
        var step = 1.0 / (bits == 16 ? 32768 : 8388608);
        var worst = original.Zip(result, (a, b) => Math.Abs(a - b)).Max();
        Assert.True(worst <= step * 0.51 + 1e-9, $"{format}: расхождение {worst}");
        using var info = TagLib.File.Create(dest);
        Assert.Equal(TagLib.File.Create(source).Properties.AudioSampleRate, info.Properties.AudioSampleRate);
    }

    /// <summary>24-битный исходник с тихой подробностью (ниже шага 16 бит).</summary>
    private string Source24()
    {
        var path = Path.Combine(_dir, "src24.wav");
        var samples = new float[44100 * 2];
        for (var i = 0; i < 44100; i++)
        {
            var v = (float)(Math.Sin(i * 2 * Math.PI * 440 / 44100) * 0.4 + Math.Sin(i * 2 * Math.PI * 3000 / 44100) * 0.00002);
            samples[i * 2] = v;
            samples[i * 2 + 1] = -v;
        }
        using var stream = File.Create(path);
        using var writer = new PcmWriter(stream, 44100, 2, 24, aiff: false);
        writer.Write(samples);
        return path;
    }

    /// <summary>Mac 1.1.14 (аудит 01.12): из 24-битного исходника FLAC — 24 бита, бит в бит; из 16-битного — 16.</summary>
    [Fact]
    public void FlacKeeps24Bits()
    {
        var source = Source24();
        Assert.Equal(24, AudioConverter.SourceBits(source));
        var dest = Path.Combine(_dir, "out24.flac");
        AudioConverter.Convert(source, null, null, dest, ConversionFormat.Flac);
        using (var info = TagLib.File.Create(dest)) Assert.Equal(24, info.Properties.BitsPerSample);
        var original = ReadAll(source);
        var result = ReadAll(dest);
        Assert.Equal(original.Length, result.Length);
        Assert.True(original.Zip(result, (a, b) => Math.Abs(a - b)).Max() <= 1.0 / 8388608 * 0.51 + 1e-9);
        var dest16 = Path.Combine(_dir, "out16.flac");
        AudioConverter.Convert(Fixture("tone.flac"), null, null, dest16, ConversionFormat.Flac);
        using var info16 = TagLib.File.Create(dest16);
        Assert.Equal(16, info16.Properties.BitsPerSample);
    }

    [Fact]
    public void FlacCompressesAndKeepsTags()
    {
        var source = Path.Combine(_dir, "src.flac");
        File.Copy(Fixture("tone.flac"), source);
        using (var f = TagLib.File.Create(source)) { f.Tag.Title = "Тест"; f.Tag.Performers = ["Автор"]; f.Save(); }
        var dest = Path.Combine(_dir, "out.flac");
        AudioConverter.Convert(source, null, null, dest, ConversionFormat.Flac);
        using var result = TagLib.File.Create(dest);
        Assert.Equal("Тест", result.Tag.Title);
        Assert.Equal("Автор", result.Tag.FirstPerformer);
        var wav = Path.Combine(_dir, "out.wav");
        AudioConverter.Convert(source, null, null, wav, ConversionFormat.Wav16);
        Assert.True(new FileInfo(dest).Length < new FileInfo(wav).Length * 0.8, "FLAC меньше WAV");
    }

    [Fact]
    public void ResampleTo48kAndConvertMp3Source()
    {
        var dest = Path.Combine(_dir, "out48.wav");
        AudioConverter.Convert(Fixture("tone.mp3"), null, null, dest, ConversionFormat.Wav16, sampleRate: 48000);
        using var s = AudioDecoding.Open(dest);
        using var src = AudioDecoding.Open(Fixture("tone.mp3"));
        Assert.Equal(48000, s.SampleRate);
        Assert.InRange(s.LengthFrames, src.LengthFrames * 48000 / src.SampleRate - 50, src.LengthFrames * 48000 / src.SampleRate + 50);
    }

    /// <summary>Windows: ALAC из 24-битного исходника хранит подробность ниже шага 16 бит (Mac 1.1.14).</summary>
    [Fact]
    public void AlacKeeps24Bits()
    {
        if (!AudioConverter.IsAvailable(ConversionFormat.Alac))
        {
            Console.WriteLine("ALAC: кодировщика Windows нет — проверка пропущена");
            return;
        }
        var source = Source24();
        var dest = Path.Combine(_dir, "out24.m4a");
        AudioConverter.Convert(source, null, null, dest, ConversionFormat.Alac);
        var original = ReadAll(source);
        var result = ReadAll(dest);
        var n = Math.Min(original.Length, result.Length);
        var worst = 0.0;
        for (var i = 0; i < n; i++) worst = Math.Max(worst, Math.Abs(original[i] - result[i]));
        Assert.True(worst < 1.0 / 32768 * 0.4, $"ALAC: расхождение {worst} — похоже на 16 бит");
    }

    [Theory]
    [InlineData(ConversionFormat.Mp3_320)]
    [InlineData(ConversionFormat.Aac256)]
    [InlineData(ConversionFormat.Alac)]
    public void WindowsEncoders(ConversionFormat format)
    {
        if (!AudioConverter.IsAvailable(format))
        {
            Console.WriteLine($"{format}: кодировщика Windows нет (не Windows или нет Media Foundation) — проверка пропущена");
            return;
        }
        var dest = Path.Combine(_dir, "out." + format.Extension());
        AudioConverter.Convert(Fixture("tone.flac"), null, null, dest, format);
        using var s = AudioDecoding.Open(dest);
        using var src = AudioDecoding.Open(Fixture("tone.flac"));
        Assert.InRange(s.LengthFrames / (double)s.SampleRate, src.LengthFrames / (double)src.SampleRate - 0.1, src.LengthFrames / (double)src.SampleRate + 0.1);
    }
}

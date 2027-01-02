using System.Diagnostics;

namespace Donskikh.Audio.Tests;

/// <summary>
/// Микс на несколько часов без записи о длине (Mac, чат 29.12: «зависание примерно на полторы минуты»): декодер узнавал
/// длину чтением всего файла, а открывается трек в потоке окна.
/// </summary>
public class LongMp3Tests
{
    private static float[] ReadAll(IFrameSource s)
    {
        var all = new float[(s.LengthFrames + 8192) * s.Channels];
        int done = 0, n;
        while (done < all.Length && (n = s.Read(all.AsSpan(done))) > 0) done += n * s.Channels;
        return all[..done];
    }

    /// <summary>Читаются только пробы по файлу — сколько бы он ни весил.</summary>
    [Fact]
    public void LongFileIsOpenedWithoutReadingItWhole()
    {
        var path = Mp3SeekTests.LongMp3(3 * 3600, keepInfo: false);
        try
        {
            using var counted = new CountingStream(File.OpenRead(path));
            using var wrapped = Mp3ConstantLength.Wrap(counted);
            Assert.NotNull(wrapped);
            Assert.True(counted.Total < 2_000_000, $"прочитано {counted.Total} из {counted.Length}");

            AudioDecoding.Open(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3")).Dispose(); // первый вызов грузит библиотеки
            var watch = Stopwatch.StartNew();
            using var s = AudioDecoding.Open(path);
            Assert.True(watch.ElapsedMilliseconds < 300, $"открытие {watch.ElapsedMilliseconds} мс");
            Assert.InRange(s.LengthFrames / (double)s.SampleRate, 3 * 3600, 3 * 3600 * 1.06);
        }
        finally { File.Delete(path); }
    }

    /// <summary>Таблица перемотки библиотеки не строится: ради неё каждый MP3 дважды читался целиком, даже с записанной длиной.</summary>
    [Fact]
    public void DecoderDoesNotReadTheFileForItsSeekTable()
    {
        Assert.True(Mp3Decoder.SkipsSeekTable, "в этой версии SoundFlow параметр называется иначе");
        var path = Mp3SeekTests.LongMp3(200, keepInfo: true);
        try
        {
            using var counted = new CountingStream(File.OpenRead(path));
            using var decoder = Mp3Decoder.Create(counted, 2, 44100);
            Assert.NotNull(decoder);
            Assert.True(counted.Total < counted.Length / 2, $"прочитано {counted.Total} из {counted.Length}");
        }
        finally { File.Delete(path); }
    }

    /// <summary>Звук и место перехода — те же отсчёты, что при чтении всего файла; ничего не потеряно ни в начале, ни в конце.</summary>
    [Fact]
    public void SoundAndSeekingAreTheSameAsWithTheFullScan()
    {
        var path = Mp3SeekTests.LongMp3(40, keepInfo: false);
        var usual = AudioDecoding.LongMp3Bytes;
        try
        {
            AudioDecoding.LongMp3Bytes = long.MaxValue;
            float[] scanned;
            long length;
            using (var s = AudioDecoding.Open(path)) { length = s.LengthFrames; scanned = ReadAll(s); }

            AudioDecoding.LongMp3Bytes = 0;
            using (var s = File.OpenRead(path)) using (var w = Mp3ConstantLength.Wrap(s, 0)) Assert.NotNull(w);
            using var quick = AudioDecoding.Open(path);
            Assert.InRange(quick.LengthFrames - length, 0, 1152);
            Assert.Equal(scanned, ReadAll(quick));

            var at = length / 2 + 333;
            quick.Seek(at);
            var got = new float[2000 * quick.Channels];
            var n = quick.Read(got);
            Assert.True(n > 0);
            Assert.Equal(scanned.AsSpan((int)at * quick.Channels, n * quick.Channels).ToArray(), got[..(n * quick.Channels)]);
        }
        finally { AudioDecoding.LongMp3Bytes = usual; File.Delete(path); }
    }

    /// <summary>Битрейт в середине другой — длина по размеру была бы неверной: файл читается как раньше.</summary>
    [Fact]
    public void VariableBitrateAndRecordedLengthAreLeftToTheDecoder()
    {
        var path = Mp3SeekTests.LongMp3(40, keepInfo: false);
        var withInfo = Mp3SeekTests.LongMp3(40, keepInfo: true);
        try
        {
            using (var s = File.OpenRead(withInfo)) { Assert.Null(Mp3ConstantLength.Wrap(s, 0)); Assert.Equal(0, s.Position); }
            using (var s = File.OpenRead(path)) Assert.Null(Mp3ConstantLength.Wrap(s)); // короткий

            var bytes = File.ReadAllBytes(path);
            for (var i = bytes.Length / 3; i < bytes.Length / 2; i++) // кадры другого битрейта
                if (bytes[i] == 0xFF && bytes[i + 1] == bytes[1]) bytes[i + 2] ^= 0x10;
            File.WriteAllBytes(path, bytes);
            using (var s = File.OpenRead(path)) Assert.Null(Mp3ConstantLength.Wrap(s, 0));
        }
        finally { File.Delete(path); File.Delete(withInfo); }
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long Total { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, count); Total += n; return n; }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}

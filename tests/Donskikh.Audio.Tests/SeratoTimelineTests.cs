using Donskikh.Core.DJ;

namespace Donskikh.Audio.Tests;

/// <summary>
/// Разница шкал Serato и плеера — по самому декодеру, а не по формуле: щелчок стоит ровно в 1,000 с. Кодировщик сдвигает звук на 576
/// отсчётов, Serato играет ещё и служебный кадр — у него щелчок всегда на «1 с + 576 + кадр».
/// </summary>
public class SeratoTimelineTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-timeline-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData("lame44100", null, 1152)]
    [InlineData("lame22050", null, 576)]
    [InlineData("plain44100", null, 0)]
    [InlineData("lame44100", 1105, 1152)]
    [InlineData("lame44100", 0, 1152)]
    [InlineData("lame44100", -1, 1152)] // служебный кадр без поля LAME
    public void ShiftMatchesDecoder(string name, int? delay, int infoFrame)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "clicks", name + ".mp3"));
        if (delay is { } d)
        {
            var info = bytes.AsSpan().IndexOf("Info"u8);
            if (d < 0) bytes.AsSpan(info + 120, 36).Clear();
            else (bytes[info + 141], bytes[info + 142]) = ((byte)(d >> 4), (byte)((d & 15) << 4 | bytes[info + 142] & 15));
        }
        var path = Path.Combine(_dir, "a.mp3");
        File.WriteAllBytes(path, bytes);

        using var source = AudioDecoding.Open(path);
        var buffer = new float[source.Channels * 4096];
        int best = 0, position = 0, read;
        float top = 0;
        while ((read = source.Read(buffer)) > 0)
            for (var i = 0; i < read; i++, position++)
                if (Math.Abs(buffer[i * source.Channels]) is var v && v > top) (top, best) = (v, position);

        var inSerato = source.SampleRate + 576 + infoFrame;
        Assert.InRange(SeratoTimeline.Shift(path) * source.SampleRate - (inSerato - best), -2, 2);
    }
}

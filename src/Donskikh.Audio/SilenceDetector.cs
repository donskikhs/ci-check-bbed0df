namespace Donskikh.Audio;

/// <summary>
/// Где в треке начинается и кончается звук («По тишине» в границах воспроизведения, как на Mac):
/// окна по 10 мс, звук — окно громче порога (по умолчанию −48 dBFS RMS). Возвращает секунды от начала
/// файла (или отрезка CUE) либо null, если звука нет вовсе.
/// </summary>
public static class SilenceDetector
{
    public sealed record Bounds(double Start, double End, double Duration);

    public static Bounds? Find(string path, double? start = null, double? end = null, double thresholdDb = -48, CancellationToken ct = default)
    {
        using var source = AudioDecoding.Open(path, start, end, ct);
        return Find(source, thresholdDb, ct);
    }

    public static Bounds? Find(IFrameSource source, double thresholdDb = -48, CancellationToken ct = default)
    {
        var ch = source.Channels;
        var window = Math.Max(1, source.SampleRate / 100);
        var threshold = Math.Pow(10, thresholdDb / 20);
        var buffer = new float[window * 64 * ch];
        long frame = 0, first = -1, last = -1;
        double sum = 0;
        var inWindow = 0;
        long windowStart = 0;
        int n;
        while ((n = source.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < n; i++)
            {
                for (var c = 0; c < ch; c++) { var v = buffer[i * ch + c]; sum += v * v; }
                if (++inWindow == window)
                {
                    if (Math.Sqrt(sum / (window * ch)) >= threshold)
                    {
                        if (first < 0) first = windowStart;
                        last = windowStart + window;
                    }
                    sum = 0;
                    inWindow = 0;
                    windowStart = frame + i + 1;
                }
            }
            frame += n;
        }
        if (inWindow > 0 && Math.Sqrt(sum / (inWindow * ch)) >= threshold)
        {
            if (first < 0) first = windowStart;
            last = frame;
        }
        double rate = source.SampleRate;
        return first < 0 ? null : new Bounds(first / rate, Math.Min(last, frame) / rate, frame / rate);
    }
}

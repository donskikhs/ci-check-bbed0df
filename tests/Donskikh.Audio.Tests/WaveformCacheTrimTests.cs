namespace Donskikh.Audio.Tests;

/// <summary>Mac 1.1.15 «место на диске»: кэш волн не растёт бесконечно.</summary>
public sealed class WaveformCacheTrimTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-wf-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void WaveformCacheDropsOldAndOversized()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "Waveforms")).FullName;
        var now = DateTime.UtcNow;
        for (var i = 0; i < 6; i++)
        {
            var f = Path.Combine(dir, $"w{i}.wf");
            File.WriteAllBytes(f, new byte[1000]);
            File.SetLastWriteTimeUtc(f, now.AddDays(-i * 50)); // 0, 50, 100, 150, 200, 250 дней
        }
        Assert.Equal(3, Donskikh.Audio.WaveformCache.Trim(dir, maxBytes: 1_000_000, now: now)); // старше 120 дней
        Assert.Equal(1, Donskikh.Audio.WaveformCache.Trim(dir, maxBytes: 2500, now: now));      // больше лимита — самый давний
        Assert.Equal(["w0.wf", "w1.wf"], Directory.GetFiles(dir).Select(f => Path.GetFileName(f)!).Order().ToArray());
    }
}

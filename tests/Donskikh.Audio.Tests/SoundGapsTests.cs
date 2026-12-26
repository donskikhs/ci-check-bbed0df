using System.Diagnostics;
using Donskikh.Audio.Mixing;

namespace Donskikh.Audio.Tests;

/// <summary>0.19.10, отчёт fdbe48: обрывы звука видны в журнале, а карты не опрашиваются, пока играет музыка.</summary>
[Collection("audio-device")]
public sealed class SoundGapsTests
{
    private const int Rate = 48000;

    private static DeckMixer Mixer(bool playing)
    {
        var mixer = new DeckMixer(prefetch: false);
        mixer.Active.Load(new ArraySource(new float[Rate * 2 * 5], 2, Rate));
        mixer.SetPlaying(playing);
        return mixer;
    }

    private static long Ms(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    [Fact]
    public void LateAndSlowBlocksAreCounted()
    {
        var mixer = Mixer(playing: true);
        var gaps = new SoundGaps();
        var t = Ms(1000);
        void Block(double after, double work) { t += Ms(after); gaps.Filled(t, t + Ms(work), mixer); }
        for (var i = 0; i < 100; i++) Block(20, 1);
        Block(95, 1); // запас карты — 100 мс: ещё не слышно
        Assert.Null(gaps.Take(0));
        Block(140, 1);
        Block(110, 1);
        Block(20, 35);
        var text = gaps.Take(0)!;
        Assert.Contains("2 раз (до 140 мс)", text);
        Assert.Contains("1 раз (до 35 мс)", text);
        Assert.Null(gaps.Take(0)); // забрали — счёт с нуля
        Block(3_600_000, 1); // компьютер спал час — это не обрыв
        Assert.Null(gaps.Take(0));
        Assert.Contains("файл не успевал читаться — 40 мс", gaps.Take(40));
    }

    [Fact]
    public void SilenceOnPauseIsNotAGap()
    {
        var gaps = new SoundGaps();
        var mixer = Mixer(playing: false);
        gaps.Filled(Ms(1000), Ms(1001), mixer);
        gaps.Filled(Ms(1500), Ms(1501), mixer);
        Assert.Null(gaps.Take(0));
    }

    /// <summary>Файл на медленном диске: данных нет, конца тоже нет.</summary>
    private sealed class SlowDisk : IFrameSource, IDeckSource
    {
        public bool Stuck;
        public int Channels => 2;
        public int SampleRate => Rate;
        public long LengthFrames => Rate * 60;
        public bool EndOfStream => false;
        public Exception? Error => null;
        public int Read(Span<float> destination)
        {
            if (Stuck) return 0;
            destination.Fill(0.1f);
            return destination.Length / 2;
        }
        public void Seek(long frame) { }
        public void Dispose() { }
    }

    [Fact]
    public void UnreadFileCountsOnlyWhenItWasSounding()
    {
        var deck = new Deck(prefetch: false);
        var source = new SlowDisk { Stuck = true };
        deck.Load(source);
        deck.Play();
        var block = new float[960 * 2];
        for (var i = 0; i < 5; i++) deck.Render(block, 2, Rate);
        Assert.Equal(0, deck.TakeStarvedMs()); // трек ещё не зазвучал — это ожидание, а не обрыв
        source.Stuck = false;
        for (var i = 0; i < 20; i++) deck.Render(block, 2, Rate);
        Assert.Equal(0, deck.TakeStarvedMs());
        source.Stuck = true;
        for (var i = 0; i < 5; i++) deck.Render(block, 2, Rate);
        Assert.InRange(deck.TakeStarvedMs(), 60, 101);
        Assert.Equal(0, deck.TakeStarvedMs());
    }

    [Fact]
    public void CardsAreReadByEventAndRarelyOtherwise()
    {
        var scans = 0;
        using var service = new PlaybackService { WatchDevices = true, HasDeviceEvents = true };
        service.ScanDevices = () => { scans++; return [new("A", true, 2)]; };
        void Tick(long later = 0) => service.CheckDevicesOnce(service.NeedsScan(Environment.TickCount64 + later));
        Tick();
        Assert.Equal(1, scans); // списка ещё нет — читаем
        for (var i = 0; i < 20; i++) Tick();
        Assert.Equal(1, scans); // раньше — на каждой проверке, раз в 2 с
        service.NoteDevicesChanged();
        for (var i = 0; i < 20; i++) Tick();
        Assert.Equal(3, scans); // по событию — дважды
        Tick(later: 301_000);
        Assert.Equal(4, scans); // страховка

        service.HasDeviceEvents = false; // событий нет — по-старому
        for (var i = 0; i < 3; i++) Tick();
        Assert.Equal(7, scans);
    }

    [Fact]
    public void OneFailedReadDoesNotBringPollingBack()
    {
        var (scans, broken) = (0, false);
        using var service = new PlaybackService { WatchDevices = true, HasDeviceEvents = true };
        service.ScanDevices = () => { scans++; return broken ? throw new InvalidOperationException("служба звука") : [new("A", true, 2)]; };
        void Tick() => service.CheckDevicesOnce(service.NeedsScan(Environment.TickCount64));
        Tick();
        broken = true;
        service.NoteDevicesChanged();
        Tick();
        Tick();
        broken = false;
        Tick(); // прочитались — дальше снова по событиям
        var after = scans;
        for (var i = 0; i < 10; i++) Tick();
        Assert.Equal(after, scans);
    }

    [Fact]
    public void OnlyFormatAndNamePropertiesMatter()
    {
        var format = new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c");
        var name = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");
        Assert.True(DeviceEvents.Matters(format, 0));
        Assert.True(DeviceEvents.Matters(name, 14));
        Assert.False(DeviceEvents.Matters(format, 3));
        Assert.False(DeviceEvents.Matters(Guid.NewGuid(), 0));
    }

    /// <summary>Настоящая Windows: подписка на события ставится и снимается.</summary>
    [Fact]
    public void WindowsEventsCanBeListenedTo()
    {
        if (!OperatingSystem.IsWindows()) return;
        var events = DeviceEvents.Listen(() => { });
        Assert.NotNull(events);
        events.Dispose();
        events.Dispose();
    }
}

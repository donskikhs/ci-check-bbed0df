using Donskikh.Audio.Mixing;

namespace Donskikh.Audio.Tests;

/// <summary>Карта не открылась или отвечает медленно (отчёт 5241f0: M-Audio AIR 192|8, «Line 3/4»).</summary>
[Collection("audio-device")]
public sealed class DeviceFailureTests : IDisposable
{
    private readonly Func<string?, int, Action<Span<float>, int>, IDisposable>? _fallback = AudioOutput.Fallback;

    public void Dispose()
    {
        AudioOutput.Fallback = _fallback;
        AudioOutput.RefuseForTest = null;
        AudioOutput.DevicesForTest = null;
        PlaybackService.ExitWait = _exitWait;
    }

    private readonly TimeSpan _exitWait = PlaybackService.ExitWait;

    private sealed class Stub : IDisposable { public bool Closed; public void Dispose() => Closed = true; }

    [Fact]
    public void RefusedDeviceGoesThroughFallbackAndRendersSound()
    {
        var stub = new Stub();
        Action<Span<float>, int>? render = null;
        AudioOutput.Fallback = (_, _, r) => { render = r; return stub; };
        AudioOutput.RefuseForTest = "*";
        using var mixer = new DeckMixerOwner();
        using (var output = new AudioOutput(mixer.Mixer))
        {
            Assert.True(output.IsOpen);
            var buffer = new float[256];
            Array.Fill(buffer, 9f);
            render!(buffer, 2);
            Assert.All(buffer, x => Assert.Equal(0, x)); // дека пуста — тишина, а не мусор
        }
        Assert.True(stub.Closed);
    }

    [Fact]
    public void PreviewAfterRefusalIsTriedAgainInsteadOfPlayingNowhere()
    {
        AudioOutput.Fallback = null;
        AudioOutput.RefuseForTest = "*";
        using var preview = new PreviewEngine();
        Assert.ThrowsAny<Exception>(() => preview.Route(null, 0));
        Assert.ThrowsAny<Exception>(() => preview.Route(null, 0)); // раньше второй раз «открывался» молча
        var opened = 0;
        AudioOutput.Fallback = (_, _, _) => { opened++; return new Stub(); };
        preview.Route(null, 0);
        preview.Route(null, 0);
        Assert.Equal(1, opened);
    }

    [Fact]
    public void PreviewDoesNotLeakIntoTheMainSpeakersWhenItsDeviceIsGone()
    {
        AudioOutput.Fallback = (_, _, _) => new Stub();
        AudioOutput.RefuseForTest = "*";
        using var preview = new PreviewEngine();
        Assert.Throws<InvalidOperationException>(() => preview.Route("нет такой карты", 0));
    }

    [Fact]
    public void SlowDriverDoesNotHoldTheWindow()
    {
        using var service = new PlaybackService();
        using var release = new ManualResetEventSlim();
        service.ScanDevices = () => [new("A", true, 2), new("B", false, 4)];
        // Раньше первый запрос ждал список до 2 с прямо в окне; теперь список приходит следом.
        Assert.True(SpinWait.SpinUntil(() => service.Devices().Count == 2, 20_000));
        Assert.Equal(4, service.ChannelsOf("B"));
        service.ScanDevices = () => { release.Wait(); return []; };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(2, service.Devices().Count); // прошлый список
        _ = service.OutputDeviceName;
        Assert.InRange(watch.ElapsedMilliseconds, 0, 2000);
        release.Set();
    }

    /// <summary>Карту выдернули, других нет; появилась снова — звук возвращается сам, а не «играет» в пустоту.</summary>
    [Fact]
    public void ClosedOutputIsOpenedAgainWhenADeviceReturns()
    {
        AudioOutput.RefuseForTest = "*";
        var works = true;
        var opened = 0;
        AudioOutput.Fallback = (_, _, _) => works ? Opened() : throw new InvalidOperationException("нет карты");
        IDisposable Opened() { opened++; return new Stub(); }
        using var service = new PlaybackService();
        service.ScanDevices = () => [new("A", true, 2)];
        service.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.wav"));
        Assert.Equal(1, opened);
        works = false;
        Assert.ThrowsAny<Exception>(() => service.PreferredDevice = "B");
        Assert.Contains("вывод закрыт", service.DescribeSound());
        Assert.Throws<AudioDeviceUnavailableException>(() => service.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.wav")));
        works = true;
        service.CheckDevicesOnce();
        Assert.Contains("вывод открыт", service.DescribeSound());
    }

    [Fact]
    public void UnknownChannelCountIsNotTakenForStereo()
    {
        using var service = new PlaybackService();
        using var release = new ManualResetEventSlim();
        service.ScanDevices = () => { release.Wait(); return [new("Карта", false, 8)]; };
        Assert.Null(service.KnownChannels("Карта"));
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => service.KnownChannels("Карта") == 8, 5000));
    }

    [Fact]
    public void PreviewReopensAfterDevicesChanged()
    {
        AudioOutput.RefuseForTest = "*";
        var opened = 0;
        AudioOutput.Fallback = (_, _, _) => { opened++; return new Stub(); };
        using var preview = new PreviewEngine();
        preview.Route(null, 0, 1);
        preview.Route(null, 0, 1);
        preview.Route(null, 0, 2);
        Assert.Equal(2, opened);
    }

    // ── Окно не ждёт карту (W10 №11) ──────────────────────────────────────────
    // Карта здесь держит барьер до конца проверки: если бы вызов ждал её, тест не прошёл бы дальше, какой бы быстрой ни была машина.

    private static readonly string Tone = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.wav");

    /// <summary>Подменная карта: открытие и закрытие — с барьером по имени устройства.</summary>
    private sealed class Cards : IDisposable
    {
        public List<AudioOutput.DeviceEntry> List = [new("A", true, 2), new("B", false, 4), new("C", false, 8)];
        public readonly List<string> Log = [];
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, ManualResetEventSlim> HoldOpen = new(), HoldClose = new();
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Broken = new();

        public Cards()
        {
            AudioOutput.RefuseForTest = "*";
            AudioOutput.DevicesForTest = () => List;
            AudioOutput.Fallback = (name, channels, _) =>
            {
                var card = name ?? "система";
                Note($"открываю {card}");
                if (HoldOpen.TryGetValue(card, out var hold)) hold.Wait();
                if (Broken.ContainsKey(card)) throw new InvalidOperationException($"{card} не отвечает");
                Note($"открыто {card}/{channels}");
                return new Card(this, card);
            };
        }

        public void Note(string what) { lock (Log) Log.Add(what); }
        public bool Has(string what) { lock (Log) return Log.Contains(what); }
        public void WaitFor(string what) => Assert.True(SpinWait.SpinUntil(() => Has(what), 20_000), what);
        public ManualResetEventSlim Hold(System.Collections.Concurrent.ConcurrentDictionary<string, ManualResetEventSlim> where, string card) => where[card] = new();
        public void Dispose() { foreach (var h in HoldOpen.Values.Concat(HoldClose.Values)) h.Set(); }

        private sealed class Card(Cards owner, string name) : IDisposable
        {
            public void Dispose()
            {
                if (owner.HoldClose.TryGetValue(name, out var hold)) hold.Wait();
                owner.Note($"закрыто {name}");
            }
        }
    }

    private static PlaybackService Service(Cards cards) => new() { ScanDevices = () => cards.List.ToList() };

    private static void ReadEverything(PlaybackService service)
    {
        _ = (service.OutputDeviceName, service.OutputRoute, service.ChannelPair, service.PreferredDevice, service.IsPlaying, service.IsLoaded,
            service.Position, service.LivePosition, service.Duration, service.Levels, service.DescribeSound(), service.Devices(), service.ChannelsOf("B"),
            service.IsOutputOpen, service.IsSilent);
    }

    [Fact]
    public void SlowOpenDoesNotHoldLoadingPlayingOrReading()
    {
        using var cards = new Cards();
        using var service = Service(cards);
        var hold = cards.Hold(cards.HoldOpen, "система");
        service.Load(Tone, waitForOutput: false);
        service.Play();
        cards.WaitFor("открываю система");
        Assert.True(service.IsPlaying);
        ReadEverything(service);
        service.Load(Tone, "второй", waitForOutput: false); // другой трек, пока карта открывается
        service.Play();
        service.Pause();
        service.Play();
        Assert.Equal("второй", service.CurrentTag);
        hold.Set();
        Assert.True(SpinWait.SpinUntil(() => service.IsOutputOpen && !service.IsOutputBusy, 20_000));
        Assert.Single(cards.Log, x => x.StartsWith("открываю")); // одна карта — одно открытие, сколько бы раз её ни просили
        Assert.Equal("A", service.OutputDeviceName); // «по умолчанию» — настоящее имя
    }

    [Fact]
    public async Task SlowCloseDoesNotHoldTheWindowAndTheLastChoiceWins()
    {
        using var cards = new Cards();
        using var service = Service(cards);
        service.Load(Tone);
        var hold = cards.Hold(cards.HoldClose, "система");
        var b = service.SelectDeviceAsync("B");
        Assert.Equal("B", service.PreferredDevice); // выбор виден сразу
        ReadEverything(service);
        Assert.True(SpinWait.SpinUntil(() => !service.IsOutputOpen, 20_000)); // B уже выбирается, прежняя карта закрывается
        var c = service.SelectDeviceAsync("C");
        var pair = service.SelectPairAsync(2);
        Assert.False(b.IsCompleted);
        hold.Set();
        Assert.Equal(new PlaybackService.OutputChoice("B", 0), await b);
        Assert.Null(await c); // его сменила пара каналов — вместе с устройством C
        Assert.Equal(new PlaybackService.OutputChoice("C", 2), await pair);
        Assert.Equal(("C", 2), service.OutputRoute);
        Assert.True(cards.Has("открыто C/6"));
        Assert.Single(cards.Log, x => x == "открываю C");
    }

    [Fact]
    public async Task FailedChoiceReturnsToThePreviousOutput()
    {
        using var cards = new Cards();
        using var service = Service(cards);
        service.Load(Tone);
        Assert.NotNull(await service.SelectAsync(_ => new("B", 1)));
        cards.Broken["C"] = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectDeviceAsync("C"));
        Assert.Equal("B", service.PreferredDevice);
        Assert.Equal(("B", 1), service.OutputRoute);
        // Не открылось, но человек уже выбрал другое: ошибка прежнего выбора его не касается.
        var hold = cards.Hold(cards.HoldOpen, "C");
        var failed = service.SelectDeviceAsync("C");
        Assert.True(SpinWait.SpinUntil(() => !service.IsOutputOpen, 20_000));
        var system = service.SelectDeviceAsync(null);
        hold.Set();
        Assert.Null(await failed);
        Assert.NotNull(await system);
        Assert.Equal("A", service.OutputDeviceName);
    }

    [Fact]
    public void BackgroundFailureIsReportedAndPlayTriesAgain()
    {
        using var cards = new Cards();
        using var service = Service(cards);
        var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        service.OutputUnavailable += messages.Enqueue;
        cards.Broken["система"] = true;
        // Отказ — не раньше, чем нажали «Играть»: иначе «Играть» честно пробует ещё раз и сообщает второй раз.
        var hold = cards.Hold(cards.HoldOpen, "система");
        service.Load(Tone, waitForOutput: false);
        service.Play();
        hold.Set();
        Assert.True(SpinWait.SpinUntil(() => !messages.IsEmpty, 20_000));
        Assert.True(SpinWait.SpinUntil(() => !service.IsOutputBusy, 20_000));
        service.Pause();
        cards.Broken.Clear();
        service.Play();
        Assert.True(SpinWait.SpinUntil(() => service.IsOutputOpen, 20_000));
        Assert.Single(messages);
    }

    /// <summary>Выход, пока карта открывается: ждёт не дольше срока; карта, открывшись позже, тут же закрывается.</summary>
    [Fact]
    public void ExitDoesNotWaitForASilentDriver()
    {
        PlaybackService.ExitWait = TimeSpan.FromMilliseconds(50);
        using var cards = new Cards();
        var service = Service(cards);
        var hold = cards.Hold(cards.HoldOpen, "система");
        service.Load(Tone, waitForOutput: false);
        service.Play();
        cards.WaitFor("открываю система");
        var choice = service.SelectDeviceAsync("B");
        service.Dispose(); // барьер ещё закрыт
        Assert.False(service.IsLoaded);
        hold.Set();
        cards.WaitFor("закрыто система");
        Assert.ThrowsAny<OperationCanceledException>(() => choice.GetAwaiter().GetResult());
        Assert.False(cards.Has("открываю B"));
        Assert.Null(service.OutputDeviceName);
    }

    [Fact]
    public void FirstListComesByEventWithoutWaiting()
    {
        using var service = new PlaybackService();
        using var release = new ManualResetEventSlim();
        using var came = new ManualResetEventSlim();
        service.ScanDevices = () => { release.Wait(); return [new("A", true, 2)]; };
        service.DeviceListChanged += came.Set;
        Assert.Empty(service.Devices());
        Assert.False(service.DevicesKnown);
        release.Set();
        Assert.True(came.Wait(20_000));
        Assert.True(service.DevicesKnown);
        Assert.Equal("A", Assert.Single(service.Devices()).Name);
    }

    // ── Прослушка: настоящие выходы (W10 №10) ─────────────────────────────────

    [Fact]
    public void VersionGrowsWithChannelsFormatAndDefaultDevice()
    {
        using var service = new PlaybackService { WatchDevices = true };
        AudioOutput.DeviceEntry[] list = [new("A", true, 2), new("B", false, 4)];
        service.ScanDevices = () => list;
        int Check() { service.CheckDevicesOnce(); service.CheckDevicesOnce(); return service.DevicesVersion; }
        var start = Check();
        list = [new("A", true, 2), new("B", false, 2)];
        Assert.Equal(start + 1, Check());
        list = [new("A", false, 2), new("B", true, 2)];
        Assert.Equal(start + 2, Check());
        list = [new("A", false, 2), new("B", true, 2, "S16/2/44100")];
        Assert.Equal(start + 3, Check());
        list = [list[1], list[0]]; // другой порядок — те же устройства
        Assert.Equal(start + 3, Check());
    }

    [Fact]
    public async Task PreviewRefusesAPairTheCardDoesNotHave()
    {
        using var cards = new Cards();
        using var service = Service(cards);
        service.Load(Tone);
        using var preview = new PreviewEngine(service);
        Task<bool> Prepare(string? device, int pair) => preview.PrepareAsync(device, pair, Tone, null, null, 0, () => false);
        service.CheckDevicesOnce();
        Assert.True(await Prepare("C", 1));
        Assert.Equal(("C", 1), preview.OpenedRoute);
        Assert.False(preview.SharesMain);
        cards.List = [new("A", true, 2), new("B", false, 2), new("C", false, 8)];
        Assert.Equal(4, service.KnownChannels("B")); // драйвер отвечает уже «2 канала», а прошлый список ещё помнит 4
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare("B", 1));
        Assert.Contains("3–4", refused.Message);
        Assert.Null(preview.OpenedRoute);
    }

    [Fact]
    public async Task SharingIsDecidedByOpenedOutputs()
    {
        using var cards = new Cards();
        using var service = Service(cards);
        service.WatchDevices = true;
        service.CheckDevicesOnce();
        service.Load(Tone);
        using var preview = new PreviewEngine(service);
        Task<bool> Prepare(string? device, int pair) => preview.PrepareAsync(device, pair, Tone, null, null, 0, () => false);
        Assert.True(await Prepare("A", 0)); // прослушка — «A» по имени, основной — «по умолчанию», а это та же карта
        Assert.True(preview.SharesMain);
        Assert.True(await Prepare("B", 0));
        Assert.False(preview.SharesMain);
        preview.PlayPrepared(0);
        Assert.False(preview.RouteIsLost());
        await service.SelectDeviceAsync("B"); // основной перешёл на карту прослушки
        Assert.True(preview.RouteIsLost());
        await service.SelectPairAsync(1);
        Assert.True(await Prepare(null, 0)); // «как основной» — та же пара, что открыта у основного
        Assert.Equal(("B", 1), preview.OpenedRoute);
    }

    public static TheoryData<string> Losses => ["карты нет", "другие каналы", "другой формат", "другое системное"];

    [Theory]
    [MemberData(nameof(Losses))]
    public async Task PreviewNoticesThatItsCardIsDifferent(string what)
    {
        using var cards = new Cards();
        using var service = Service(cards);
        service.WatchDevices = true;
        service.CheckDevicesOnce();
        using var preview = new PreviewEngine(service); // основной вывод закрыт — сторож всё равно следит
        Assert.True(await preview.PrepareAsync(what == "другое системное" ? null : "B", 0, Tone, null, null, 0, () => false));
        preview.PlayPrepared(0);
        service.CheckDevicesOnce();
        Assert.False(preview.RouteIsLost());
        cards.List = what switch
        {
            "карты нет" => [new("A", true, 2), new("C", false, 8)],
            "другие каналы" => [new("A", true, 2), new("B", false, 2), new("C", false, 8)],
            "другой формат" => [new("A", true, 2), new("B", false, 4, "F32/4/96000"), new("C", false, 8)],
            _ => [new("A", false, 2), new("B", true, 4), new("C", false, 8)],
        };
        service.CheckDevicesOnce();
        Assert.True(preview.RouteIsLost());
        preview.Stop();
        Assert.False(preview.RouteIsLost());
    }

    private sealed class DeckMixerOwner : IDisposable
    {
        public DeckMixer Mixer { get; } = new();
        public void Dispose() { foreach (var d in Mixer.Decks) d.Dispose(); }
    }
}

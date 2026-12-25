namespace Donskikh.Audio.Tests;

/// <summary>
/// Карту выдернули на несколько секунд и вернули под тем же именем (отчёт c2255b, M-Audio AIR 192|8, 0.19.6): поток
/// карты мёртв, а плеер считал её открытой — тишина навсегда. Нужен настоящий вывод: без звукового устройства пропуск.
/// </summary>
[Collection("audio-device")]
public sealed class StalledOutputTests : IDisposable
{
    private readonly long _stall = AudioOutput.StallMilliseconds;

    public void Dispose()
    {
        AudioOutput.FreezeHeartbeatForTest = false;
        AudioOutput.StallMilliseconds = _stall;
    }

    private static string Tone => Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.wav");

    /// <summary>null — нет звукового устройства или вывод открыт запасным путём (облако без карты): проверять нечего.</summary>
    private static PlaybackService? Open(out string device)
    {
        device = "";
        var service = new PlaybackService();
        try { service.Load(Tone); }
        catch (AudioDeviceUnavailableException) { service.Dispose(); return null; }
        var output = service.OutputForTest!;
        if (output.FallbackDefault != null || !output.IsOpen) { service.Dispose(); return null; }
        Assert.True(SpinWait.SpinUntil(() => !output.IsStalled, 2000));
        device = service.OutputDeviceName!;
        var name = device;
        service.ScanDevices = () => [new(name, true, 2)];
        return service;
    }

    private static void Silence() { AudioOutput.FreezeHeartbeatForTest = true; Thread.Sleep(350); }

    [Fact]
    public void DeadStreamIsSeenAndTheSameCardOpensAgain()
    {
        AudioOutput.StallMilliseconds = 200;
        using var service = Open(out var device);
        if (service == null) return;
        var messages = new List<string>();
        service.DeviceChanged += (_, m) => { lock (messages) messages.Add(m); };
        Silence();
        Assert.True(service.OutputForTest!.IsStalled);
        Assert.False(service.IsOutputOpen); // раньше — «открыт», и плеер ничего не делал
        service.CheckDevicesOnce();
        Assert.Empty(messages); // одна проверка — ещё не обрыв (после сна поток карты просыпается не сразу)
        service.CheckDevicesOnce();
        AudioOutput.FreezeHeartbeatForTest = false;
        Assert.True(SpinWait.SpinUntil(() => service.IsOutputOpen, 3000));
        Assert.Equal(device, service.OutputDeviceName);
        lock (messages) Assert.Contains(messages, m => m.Contains("снова идёт", StringComparison.Ordinal));
    }

    [Fact]
    public void ChosenCardThatStaysSilentGivesWayToTheSystemDevice()
    {
        AudioOutput.StallMilliseconds = 200;
        using var service = Open(out var device);
        if (service == null) return;
        service.SelectDeviceAsync(device).Wait(10_000); // выбрана по имени, как карта диджея
        Assert.False(service.OutputForTest!.IsDefaultDevice);
        var reopened = 0;
        for (var i = 0; i < 8 && !service.OutputForTest!.IsDefaultDevice; i++)
        {
            Silence();
            service.CheckDevicesOnce();
            service.CheckDevicesOnce();
            reopened++;
        }
        Assert.InRange(reopened, 4, 4); // три переоткрытия той же карты, на четвёртом — системное
        // Три переоткрытия без звука — дальше системное устройство, а не переоткрытие каждые 2 с без конца.
        Assert.True(service.OutputForTest!.IsDefaultDevice);
    }

    [Fact]
    public void ChosenCardThatIsGoneGoesToTheSystemDeviceAtOnce()
    {
        AudioOutput.StallMilliseconds = 200;
        using var service = Open(out var device);
        if (service == null) return;
        service.SelectDeviceAsync(device).Wait(10_000);
        Assert.False(service.OutputForTest!.IsDefaultDevice);
        service.ScanDevices = () => [new("Другая карта", true, 2)];
        Silence();
        service.CheckDevicesOnce();
        service.CheckDevicesOnce();
        // Без трёх попыток и паузы 30 с: выбранной карты в системе нет — сразу системное устройство.
        Assert.True(service.OutputForTest!.IsDefaultDevice);
    }

    [Fact]
    public void PlayingOutputIsNotTakenForStalled()
    {
        AudioOutput.StallMilliseconds = 200;
        using var service = Open(out _);
        if (service == null) return;
        Thread.Sleep(500);
        Assert.False(service.OutputForTest!.IsStalled);
        Assert.True(service.IsOutputOpen);
    }
}

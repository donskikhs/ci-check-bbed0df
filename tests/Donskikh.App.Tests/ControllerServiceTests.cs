using System.Collections.Concurrent;
using System.Diagnostics;
using Donskikh.App;
using Donskikh.Core.DJ;
using Xunit;

namespace Donskikh.App.Tests;

/// <summary>MIDI не держит окно: драйвер выдернутой карты может не вернуться (отчёт e3e198, 0.19.7).</summary>
public class ControllerServiceTests
{
    private sealed class FakeDriver : IMidiDriver
    {
        public volatile string[] Names = [];
        public readonly ManualResetEventSlim Release = new(false);
        public volatile bool HangOnClose, HangOnList, OutputBusy, InputBusy;
        public readonly ConcurrentQueue<string> Log = new();
        public Action<MidiMessage>? Received;

        public IReadOnlyList<string> Inputs() { if (HangOnList) { Log.Enqueue("list hangs"); Release.Wait(); } return Names; }
        public IDisposable Listen(string name, Action<MidiMessage> received) { if (InputBusy) { Log.Enqueue("busy " + name); throw new InvalidOperationException("занят"); } Received = received; Log.Enqueue("open " + name); return new Handle(this, name); }
        public IMidiOutput? OpenOutput(string part) => OutputBusy ? throw new InvalidOperationException("занят") : new Output(this);

        private sealed class Handle(FakeDriver d, string name) : IDisposable
        {
            public void Dispose() { d.Log.Enqueue("closing " + name); if (d.HangOnClose) d.Release.Wait(); d.Log.Enqueue("closed " + name); }
        }

        private sealed class Output(FakeDriver d) : IMidiOutput
        {
            public void Send(IEnumerable<MidiMessage> messages) => d.Log.Enqueue($"send {messages.Count()}");
            public void Dispose() => d.Log.Enqueue("output closed");
        }
    }

    private static void Until(Func<bool> done, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!done()) { Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), what); Thread.Sleep(5); }
    }

    private static ControllerService Make(FakeDriver driver) => new(driver, "XP2", TimeSpan.FromMilliseconds(20));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StopDoesNotWaitForAStuckDriver(bool inClose)
    {
        var driver = new FakeDriver { Names = ["AIR 192 8"] };
        var service = Make(driver);
        service.Start();
        Until(() => service.Inputs.Count == 1, "вход не открыт");
        if (inClose) { driver.HangOnClose = true; driver.Names = []; Until(() => driver.Log.Contains("closing AIR 192 8"), "закрытие не началось"); }
        else { driver.HangOnList = true; Until(() => driver.Log.Contains("list hangs"), "список не запрошен"); }

        var watch = Stopwatch.StartNew();
        service.Send([new MidiMessage(0x90, 1, 1)]);
        _ = service.Inputs;
        _ = service.ConnectedName;
        Assert.True(watch.ElapsedMilliseconds < 300, $"окно ждало драйвер {watch.ElapsedMilliseconds} мс");
        service.Stop();
        Assert.True(watch.Elapsed < ControllerService.StopWait + TimeSpan.FromSeconds(1), $"выход ждал драйвер {watch.ElapsedMilliseconds} мс");
        driver.Release.Set();
    }

    [Fact]
    public void StopSendsLastLightsAndClosesInputs()
    {
        var driver = new FakeDriver { Names = ["DDJ-XP2"] };
        var service = Make(driver);
        string? connected = null;
        service.ConnectionChanged += n => connected = n;
        service.Start();
        Until(() => connected == "DDJ-XP2", "контроллер не подключён");
        service.Stop([new MidiMessage(0x90, 1, 0), new MidiMessage(0x90, 2, 0)]);
        var log = driver.Log.ToList();
        Assert.True(log.IndexOf("send 2") >= 0 && log.IndexOf("send 2") < log.IndexOf("output closed"), string.Join(", ", log));
        Assert.Contains("closed DDJ-XP2", log);
        Assert.False(service.IsRunning);
    }

    /// <summary>Подсветку держит другая программа: кнопки работают, а когда она освободится — подсветка появляется.</summary>
    [Fact]
    public void BusyLightsDoNotCloseInputs()
    {
        var driver = new FakeDriver { Names = ["DDJ-XP2", "AIR 192 8"], OutputBusy = true };
        var service = Make(driver);
        var connections = 0;
        service.ConnectionChanged += _ => Interlocked.Increment(ref connections);
        service.Start();
        Until(() => connections == 1, "контроллер не подключён");
        Thread.Sleep(100);
        Assert.Equal(2, service.Inputs.Count);
        Assert.DoesNotContain(driver.Log, l => l.StartsWith("closing"));
        driver.OutputBusy = false;
        Until(() => connections == 2, "подсветка не вернулась");
        service.Send([new MidiMessage(0x90, 1, 1)]);
        Until(() => driver.Log.Contains("send 1"), "подсветка не отправлена");
        service.Stop();
        Assert.Equal(2, connections);
    }

    [Fact]
    public void ReconnectedInputWorksAgainAndStoppedServiceIsSilent()
    {
        var driver = new FakeDriver { Names = ["AIR 192 8"] };
        var service = Make(driver);
        var received = 0;
        service.MessageReceived += (_, _) => Interlocked.Increment(ref received);
        service.Start();
        Until(() => service.Inputs.Count == 1, "вход не открыт");
        driver.Names = [];
        Until(() => service.Inputs.Count == 0, "вход не закрыт");
        driver.Names = ["AIR 192 8"];
        Until(() => service.Inputs.Count == 1, "вход не открыт снова");
        driver.Received!(new MidiMessage(0x90, 1, 1));
        Assert.Equal(1, received);
        service.Stop();
        driver.Received!(new MidiMessage(0x90, 1, 1));
        Assert.Equal(1, received);
    }

    /// <summary>Отчёт ad81d4: вход держит другая программа — пробуем реже и не пишем одно и то же; освободился — открывается сам.</summary>
    [Fact]
    public void BusyInputIsRetriedRarelyAndOpensWhenFree()
    {
        var driver = new FakeDriver { Names = ["DDJ-FLX10"], InputBusy = true };
        var service = Make(driver);
        service.Start();
        var watch = Stopwatch.StartNew();
        Until(() => driver.Log.Count(l => l.StartsWith("busy")) >= 8, "вход больше не пробуют");
        // Первые попытки — через 20, 40, 60, 80 мс, дальше каждые ~100: восемь — не раньше 0,4 с (без замедления — 0,15 с).
        Assert.True(watch.ElapsedMilliseconds > 400, $"8 попыток за {watch.ElapsedMilliseconds} мс");
        driver.InputBusy = false;
        Until(() => service.Inputs.Count == 1, "освободившийся вход не открылся");
        service.Stop();
    }
}

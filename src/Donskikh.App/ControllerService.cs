using Donskikh.Core;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>
/// MIDI-контроллеры (без драйверов: Windows — WinMM, Mac — CoreMIDI, библиотека DryWetMIDI): слушает все входы
/// MIDI (свои назначения работают на любом контроллере — Mac 1.1.13), в том числе подключённые на ходу (проверка
/// раз в 2 с); готовая раскладка и подсветка — у Pioneer DDJ-XP2 (поиск по имени). Как <c>MIDIControllerService</c> на Mac.
/// <para>Все вызовы системы MIDI — в одном своём потоке. Окно его не ждёт: звуковую карту с входом MIDI выдернули, её драйвер
/// не вернулся из закрытия, а окно при выходе ждало того же замка — плеер висел, пока его не сняли (отчёт e3e198, 0.19.7).</para>
/// </summary>
public sealed class ControllerService : IDisposable
{
    /// <summary>Сколько выход ждёт гашения подсветки и закрытия входов; дальше поток остаётся в драйвере один.</summary>
    internal static readonly TimeSpan StopWait = TimeSpan.FromMilliseconds(700);
    private const int MaxPending = 64;

    private readonly object _gate = new(); // только поля ниже: внутри никогда не зовётся система MIDI и чужой код
    private readonly Queue<List<MidiMessage>> _pending = [];
    private readonly AutoResetEvent _wake = new(false);
    private readonly string _deviceName;
    private readonly IMidiDriver _driver;
    private readonly TimeSpan _interval;
    private Thread? _thread;
    private volatile bool _stopped;
    private string? _connectedName;
    private List<string> _names = [];

    // Только поток MIDI.
    private readonly Dictionary<string, IDisposable> _inputs = [];
    private IMidiOutput? _output;
    /// <summary>Входы, которые не открылись (заняты другой программой): сколько раз и когда пробовать снова.</summary>
    private readonly Dictionary<string, (int Tries, long Next, string Why)> _refused = [];
    private const int SlowestRetry = 5; // проверок между попытками: 10 с

    public ControllerService(string deviceName = XP2Mapping.DeviceName) : this(new SystemMidiDriver(), deviceName) { }

    internal ControllerService(IMidiDriver driver, string deviceName = XP2Mapping.DeviceName, TimeSpan? interval = null)
    {
        _driver = driver;
        _deviceName = deviceName;
        _interval = interval ?? TimeSpan.FromSeconds(2);
    }

    /// <summary>Сообщение от контроллера (из потока MIDI): имя устройства и сообщение.</summary>
    public event Action<string, MidiMessage>? MessageReceived;
    /// <summary>Подключён XP2 (имя) или отключён (null). Из фонового потока.</summary>
    public event Action<string?>? ConnectionChanged;

    /// <summary>Подключённый XP2 (готовая раскладка и подсветка).</summary>
    public string? ConnectedName { get { lock (_gate) return _connectedName; } }
    /// <summary>Все подключённые входы MIDI.</summary>
    public IReadOnlyList<string> Inputs { get { lock (_gate) return _names; } }
    public bool IsRunning { get { lock (_gate) return _thread != null && !_stopped; } }

    /// <summary>Начать слушать. Остановленную службу заново не запускают — создаётся новая.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_thread != null || _stopped) return;
            _thread = new Thread(Work) { IsBackground = true, Name = "DONSKIKH midi" };
            _thread.Start();
        }
    }

    /// <summary>Остановить: погасить подсветку и закрыть входы в потоке MIDI. Ждёт не дольше <see cref="StopWait"/>.</summary>
    public void Stop(IEnumerable<MidiMessage>? last = null)
    {
        Thread? thread;
        lock (_gate)
        {
            if (_stopped) return;
            _pending.Clear();
            if (last != null) _pending.Enqueue(last.ToList());
            _stopped = true;
            thread = _thread;
        }
        _wake.Set();
        if (thread != null && thread != Thread.CurrentThread && !thread.Join(StopWait))
            AppLog.Warn($"MIDI: устройство не отвечает — закрываю без ожидания (входы: {string.Join(", ", Inputs)})");
    }

    /// <summary>Отправить сообщения (подсветка): ноты на вход контроллера. Не ждёт отправки.</summary>
    public void Send(IEnumerable<MidiMessage> messages)
    {
        lock (_gate)
        {
            if (_stopped || _connectedName == null) return;
            if (_pending.Count >= MaxPending) _pending.Dequeue(); // драйвер застрял — старая подсветка никому не нужна
            _pending.Enqueue(messages.ToList());
        }
        _wake.Set();
    }

    public void Dispose() => Stop();

    private void Work()
    {
        try
        {
            var next = 0L;
            while (!_stopped)
            {
                var now = Environment.TickCount64;
                if (now >= next)
                {
                    Refresh();
                    next = Environment.TickCount64 + (long)_interval.TotalMilliseconds;
                }
                SendPending();
                if (_stopped) break;
                _wake.WaitOne((int)Math.Clamp(next - Environment.TickCount64, 0, int.MaxValue));
            }
            SendPending();
        }
        catch (Exception ex) { AppLog.Error("MIDI: поток остановился", ex); }
        finally { CloseAll(); }
    }

    private void SendPending()
    {
        while (true)
        {
            List<MidiMessage> messages;
            lock (_gate) { if (!_pending.TryDequeue(out messages!)) return; }
            if (_output == null) continue;
            using var slow = SlowCall.Watch("MIDI: подсветка");
            try { _output.Send(messages); }
            catch (Exception ex) { AppLog.Warn($"MIDI: подсветка не отправлена: {ex.Message}"); }
        }
    }

    private void Refresh()
    {
        var before = ConnectedName;
        var lightsBack = false;
        try
        {
            IReadOnlyList<string> names;
            using (SlowCall.Watch("MIDI: список входов")) names = _driver.Inputs();
            foreach (var gone in _inputs.Keys.Where(n => !names.Contains(n)).ToList())
            {
                if (_stopped) return;
                // Строка — до закрытия: не вернётся драйвер — в журнале видно, на чём остановилось.
                AppLog.Info($"MIDI отключён: {gone}");
                Close(gone);
            }
            foreach (var gone in _refused.Keys.Where(n => !names.Contains(n)).ToList()) _refused.Remove(gone);
            foreach (var name in names.Where(n => !_inputs.ContainsKey(n)).ToList())
            {
                if (_stopped) return;
                var refused = _refused.GetValueOrDefault(name);
                if (Environment.TickCount64 < refused.Next) continue;
                try
                {
                    using (SlowCall.Watch($"MIDI: открытие «{name}»")) _inputs[name] = _driver.Listen(name, m => Received(name, m));
                    AppLog.Info($"MIDI подключён: {name}{(refused.Tries > 0 ? $" (с попытки {refused.Tries + 1})" : "")}");
                    _refused.Remove(name);
                }
                catch (Exception ex)
                {
                    // Отчёт ad81d4: вход занят — 554 одинаковые строки за 18 минут. Пишется один раз, пробуем всё реже.
                    if (refused.Why != ex.Message) AppLog.Warn($"MIDI: «{name}» не открыт (дальше пробую молча): {ex.Message}");
                    var tries = refused.Tries + 1;
                    _refused[name] = (tries, Environment.TickCount64 + (long)(_interval.TotalMilliseconds * (Math.Min(tries, SlowestRetry) - 0.5)), ex.Message);
                }
            }
            var xp2 = _inputs.Keys.FirstOrDefault(n => n.Contains(_deviceName, StringComparison.OrdinalIgnoreCase));
            if (xp2 != before)
            {
                CloseOutput();
                _outputRefused = false;
                AppLog.Info(xp2 != null ? $"Контроллер подключён: {xp2}" : "Контроллер отключён");
            }
            // Подсветка занята другой программой — кнопки всё равно работают, а выход пробуется снова.
            if (xp2 != null && _output == null) lightsBack = OpenOutput() && xp2 == before;
            Publish(xp2);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"MIDI: {ex.Message}");
            CloseAll();
        }
        if (!_stopped && ConnectedName is var after && (after != before || lightsBack)) ConnectionChanged?.Invoke(after);
    }

    private bool _outputRefused;

    private bool OpenOutput()
    {
        try
        {
            using (SlowCall.Watch("MIDI: открытие подсветки")) _output = _driver.OpenOutput(_deviceName);
            return _output != null;
        }
        catch (Exception ex)
        {
            if (!_outputRefused) AppLog.Warn($"MIDI: подсветка не открыта: {ex.Message}");
            _outputRefused = true;
            return false;
        }
    }

    private void Publish(string? connected)
    {
        lock (_gate)
        {
            _names = [.. _inputs.Keys];
            if (_connectedName != connected) _pending.Clear(); // подсветка прежнего подключения
            _connectedName = connected;
        }
    }

    private void Received(string device, MidiMessage message)
    {
        if (_stopped) return;
        try { MessageReceived?.Invoke(device, message); }
        catch (Exception ex) { AppLog.Warn($"Контроллер: {ex.Message}"); }
    }

    private void Close(string name)
    {
        if (!_inputs.Remove(name, out var input)) return;
        using var slow = SlowCall.Watch($"MIDI: закрытие «{name}»");
        try { input.Dispose(); }
        catch (Exception ex) { AppLog.Warn($"MIDI: «{name}» закрыт с ошибкой: {ex.Message}"); }
    }

    private void CloseOutput()
    {
        if (_output is not { } output) return;
        _output = null;
        using var slow = SlowCall.Watch("MIDI: закрытие подсветки");
        try { output.Dispose(); } catch (Exception) { }
    }

    private void CloseAll()
    {
        CloseOutput();
        foreach (var name in _inputs.Keys.ToList()) Close(name);
        Publish(null);
    }
}

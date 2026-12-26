using Donskikh.Core;
using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Backends.MiniAudio.Devices;
using SoundFlow.Enums;
using SoundFlow.Structs;

namespace Donskikh.Audio;

/// <summary>
/// Вывод звука через miniaudio (SoundFlow): Windows — WASAPI (общий режим), Mac — CoreAudio.
/// Звуковой поток вызывает <see cref="Mixing.DeckMixer.Render"/> (две деки и переход между ними); частота вывода — 48 кГц, файл любой частоты
/// пересчитывается на деке. Устройство можно сменить на ходу (<see cref="Open"/>).
/// </summary>
public sealed class AudioOutput : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    /// <summary>Запас звука у карты: 5 × 20 мс.</summary>
    internal const uint PeriodMs = 20, PeriodCount = 5;

    private readonly object _gate = new();
    private MiniAudioEngine _engine; // оборванная карта уходит со своим движком (Abandon), новая открывается на новом
    private readonly Mixing.DeckMixer _deck;
    private AudioPlaybackDevice? _device;
    private volatile DeckComponent? _component;
    private IDisposable? _fallback;

    /// <summary>
    /// Что открыто — снимком: открытие и закрытие медленной карты длятся секунды под <see cref="_gate"/>, а окно спрашивает
    /// имя, каналы и «открыт ли» постоянно и ждать карту не должно (W10 №11).
    /// </summary>
    private sealed record State(bool Open, string? Name, bool IsDefault, int Pair, int Channels, IDisposable? Fallback = null, string? FallbackDefault = null);
    private volatile State _state = new(false, null, true, 0, Channels);

    /// <summary>Открыть карту запасным путём (Windows); тесты подменяют.</summary>
    internal static Func<string?, int, Action<Span<float>, int>, IDisposable>? Fallback = WindowsFallback();

    private static Func<string?, int, Action<Span<float>, int>, IDisposable>? WindowsFallback()
    {
        if (OperatingSystem.IsWindows()) return WasapiFallback.Start;
        return null;
    }

    /// <summary>Основной путь нарочно отказывает для этого устройства (тесты и проверка запасного пути: DONSKIKH_AUDIO_REFUSE=имя или *).</summary>
    internal static string? RefuseForTest = Environment.GetEnvironmentVariable("DONSKIKH_AUDIO_REFUSE");

    /// <param name="deviceName">Имя устройства; null или не найдено — устройство по умолчанию.</param>
    public AudioOutput(Mixing.DeckMixer deck, string? deviceName = null, int channelPair = 0, Action<bool, int>? check = null)
    {
        _deck = deck;
        _engine = new MiniAudioEngine();
        try { Open(deviceName, channelPair, check); }
        catch { _engine.Dispose(); throw; }
    }

    /// <summary>Имя устройства, в которое сейчас идёт звук. Ни это, ни остальные свойства не ждут карту.</summary>
    public string DeviceName => _state.Name ?? Localizer.T("по умолчанию");

    /// <summary>Открыто устройство по умолчанию (а не выбранное по имени).</summary>
    public bool IsDefaultDevice => _state.IsDefault;

    /// <summary>Устройства вывода, которые видит система (список обновляется при каждом вызове).</summary>
    /// <remarks>Своим движком, не трогая играющий вывод: карта бывает отвечает секундами, и окно не должно её ждать.</remarks>
    internal static IReadOnlyList<DeviceEntry> Scan()
    {
        using var engine = new MiniAudioEngine();
        engine.UpdateAudioDevicesInfo();
        return engine.PlaybackDevices.Select(d => new DeviceEntry(d.Name, d.IsDefault, MaxChannels(d), Formats(d))).ToList();
    }

    /// <param name="Format">Форматы карты одной строкой: её формат сменили в настройках Windows — запись уже другая.</param>
    internal sealed record DeviceEntry(string Name, bool IsDefault, int Channels, string Format = "");

    /// <summary>Устройства вместо настоящих (тесты).</summary>
    internal static Func<IReadOnlyList<DeviceEntry>>? DevicesForTest;

    /// <summary>Пара каналов, в которую идёт звук (0 — 1–2, 1 — 3–4…), и число каналов открытого устройства.</summary>
    public int ChannelPair => _state.Pair;
    public int OpenedChannels => _state.Channels;

    /// <summary>Вывод открыт и звук в него идёт (после неудачного <see cref="Open"/> или когда поток карты оборвался — нет).</summary>
    public bool IsOpen => _state is { Open: true } s && s.Fallback is not IFallbackOutput { IsAlive: false } && !IsStalled;

    /// <summary>
    /// Карта открыта обычным путём, а звуковой поток давно не просил звука: её выдернули и вернули (или Windows оборвала
    /// поток). miniaudio об этом не сообщает, и раньше плеер считал карту открытой — тишина навсегда (отчёт c2255b, M-Audio).
    /// </summary>
    public bool IsStalled
    {
        get
        {
            if (_state is not { Open: true, Fallback: null } || _component is not { } c) return false;
            var last = Math.Max(Volatile.Read(ref c.LastFill), Volatile.Read(ref _startedAt));
            return Environment.TickCount64 - last > StallMilliseconds;
        }
    }

    /// <summary>Обрывы звука с прошлого вопроса, словами; null — не было.</summary>
    internal string? TakeGaps(double starvedMs) => (_component?.Gaps ?? new SoundGaps()).Take(starvedMs);

    /// <summary>Сколько звуковой поток может молчать, прежде чем вывод считается оборванным (период карты — 20 мс).</summary>
    internal static long StallMilliseconds = 1500;

    /// <summary>Тесты: звуковой поток будто бы замолчал (карту выдернули).</summary>
    internal static volatile bool FreezeHeartbeatForTest;
    private long _startedAt;

    /// <summary>Системное устройство, открытое запасным путём (сам он за сменой «по умолчанию» не следует); null — путь обычный.</summary>
    internal string? FallbackDefault => _state.FallbackDefault;

    private static string Formats(DeviceInfo d)
    {
        try { return string.Join(' ', (d.SupportedDataFormats ?? []).Select(f => $"{f.Format}/{f.Channels}/{f.SampleRate}").Order(StringComparer.Ordinal)); }
        catch (Exception) { return ""; }
    }

    private static int MaxChannels(DeviceInfo d)
    {
        try { return d.SupportedDataFormats is { Length: > 0 } f ? Math.Max(Channels, f.Max(x => (int)x.Channels)) : Channels; }
        catch (Exception) { return Channels; }
    }

    /// <summary>
    /// Открыть устройство по имени (null — по умолчанию). Звук продолжается с того же места. Пара каналов — только у
    /// выбранного многоканального устройства (как на Mac); у системного — всегда 1–2.
    /// </summary>
    /// <param name="check">
    /// Сверка перед самым открытием, по свежему ответу карты: открывается ли системное устройство и какая пара каналов.
    /// Исключение — не открывать (прослушке чужой выход не подходит).
    /// </param>
    public void Open(string? deviceName, int channelPair = 0, Action<bool, int>? check = null)
    {
        lock (_gate)
        {
            var stalled = IsStalled;
            _state = _state with { Open = false, Fallback = null };
            if (stalled) Abandon(); else Close();
            string? name = null, system;
            DeviceInfo? info = null;
            var available = Channels;
            if (DevicesForTest?.Invoke() is { } fake)
            {
                system = fake.FirstOrDefault(d => d.IsDefault)?.Name;
                if (fake.FirstOrDefault(d => d.Name == deviceName) is { } chosen) (name, available) = (chosen.Name, chosen.Channels);
            }
            else
            {
                _engine.UpdateAudioDevicesInfo();
                system = _engine.PlaybackDevices.FirstOrDefault(d => d.IsDefault).Name;
                if (!string.IsNullOrEmpty(deviceName) && _engine.PlaybackDevices.FirstOrDefault(d => d.Name == deviceName) is var found && found.Name == deviceName)
                {
                    info = found;
                    name = found.Name;
                    available = MaxChannels(found);
                }
            }
            var pair = Math.Clamp(channelPair, 0, Math.Max(available / 2 - 1, 0));
            var channels = pair > 0 ? 2 * (pair + 1) : Channels;
            _state = new State(false, system, name == null, pair, channels);
            check?.Invoke(name == null, pair);
            var format = new AudioFormat { Format = SampleFormat.F32, Channels = channels, SampleRate = SampleRate };
            // Запас против недобора звука на загруженном компьютере (облако, 2 ядра: провалы 10–20 мс при 3 × 10 мс, 26.11
            // и 01.12; ноутбук тестера: за вечер десятки по 61–100 мс при 3 × 20 мс, отчёт 1d7b35). Слышимое место учитывает
            // эту задержку (Deck.LivePosition).
            var config = new MiniAudioDeviceConfig { PeriodSizeInMilliseconds = PeriodMs, Periods = PeriodCount };
            Deck.OutputLatencySeconds = config.PeriodSizeInMilliseconds * config.Periods / 1000.0;
            var component = new DeckComponent(_engine, format, _deck, pair) { Name = "Deck A" };
            try
            {
                StartMain(info, name, format, config, component);
                _state = new State(true, _device?.Info?.Name ?? name ?? system, name == null, pair, channels);
            }
            catch (Exception ex) when (Fallback != null)
            {
                Close();
                AppLog.Warn($"Звук: «{name ?? "по умолчанию"}» не открылось обычным путём ({ex.Message}) — пробую запасной");
                _fallback = Fallback(name, channels, (buffer, count) => component.Fill(buffer, count));
                _state = new State(true, name ?? system, name == null, pair, channels, _fallback, name == null ? system : null);
                AppLog.Info("Звук: запасной путь открыт");
            }
        }
    }

    private void StartMain(DeviceInfo? info, string? name, AudioFormat format, MiniAudioDeviceConfig config, DeckComponent component)
    {
        if (RefuseForTest is { } refuse && (refuse == "*" || refuse == name)) throw new InvalidOperationException("отказ для проверки");
        try
        {
            _device = _engine.InitializePlaybackDevice(info, format, config);
            _component = component;
            _device.MasterMixer.AddComponent(_component);
            _device.Start();
            // После запуска: медленная карта запускается дольше порога и иначе сразу считалась бы оборванной (ревью 0.19.7).
            Volatile.Write(ref _startedAt, Environment.TickCount64);
        }
        catch { Close(); throw; }
    }

    /// <summary>
    /// Оборванную карту закрыть в фоне, не дожидаясь: драйвер выдернутой карты бывает не отвечает на остановку вовсе,
    /// а новая карта открывается сразу (отчёт c2255b).
    /// </summary>
    private void Abandon()
    {
        _fallback?.Dispose();
        _fallback = null;
        if (_device is not { } device) return;
        var component = _component;
        // Сразу: если поток старой карты всё же жив, он больше не трогает деку — два потока в одной деке ломают её (ревью 0.19.7).
        component?.Detach();
        // Старая карта закрывается вместе со своим движком: на общем движке её закрытие шло бы рядом с открытием новой.
        var engine = _engine;
        _engine = new MiniAudioEngine();
        _device = null;
        _component = null;
        Interlocked.Increment(ref _hangingCloses);
        var closing = Task.Run(() =>
        {
            try
            {
                try { device.Stop(); } catch (Exception) { /* устройство уже отключено */ }
                if (component != null) { device.MasterMixer.RemoveComponent(component); component.Dispose(); }
                device.Dispose();
                engine.Dispose();
            }
            catch (Exception ex) { AppLog.Warn($"Звук: оборванная карта закрылась с ошибкой: {ex.Message}"); }
            finally { Interlocked.Decrement(ref _hangingCloses); }
        });
        _ = closing.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(t =>
        {
            if (t.IsFaulted) AppLog.Warn("Звук: оборванная карта не закрылась за 5 с — драйвер не отвечает");
        }, TaskScheduler.Default);
    }

    private int _hangingCloses;

    /// <summary>Сколько оборванных карт ещё закрывается в фоне (драйвер не отвечает) — пока они есть, новых не бросаем.</summary>
    public int HangingCloses => Volatile.Read(ref _hangingCloses);

    private void Close()
    {
        _fallback?.Dispose();
        _fallback = null;
        if (_device == null) return;
        try { _device.Stop(); } catch (Exception) { /* устройство уже отключено */ }
        if (_component != null)
        {
            _device.MasterMixer.RemoveComponent(_component);
            _component.Dispose();
        }
        _device.Dispose();
        _device = null;
        _component = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _state = _state with { Open = false, Fallback = null };
            Close();
            _engine.Dispose();
        }
    }

    /// <summary>Запасной вывод, который знает, что его поток оборвался.</summary>
    internal interface IFallbackOutput : IDisposable { bool IsAlive { get; } }

    private sealed class DeckComponent(AudioEngine engine, AudioFormat format, Mixing.DeckMixer deck, int pair) : SoundComponent(engine, format)
    {
        private float[] _stereo = [];
        private SpanAction? _render;
        private bool _failed;

        /// <summary>Когда звуковой поток последний раз просил звук (<see cref="Environment.TickCount64"/>).</summary>
        public long LastFill;
        public readonly SoundGaps Gaps = new();

        private volatile bool _detached;

        private int _rendering;

        /// <summary>
        /// Карту бросили: её поток, если ещё жив, даёт тишину и деку не трогает. Если он как раз в деке — дождаться конца
        /// периода (≈20 мс, не дольше 100 мс), чтобы деку не вели два потока разом (ревью 0.19.7).
        /// </summary>
        public void Detach()
        {
            _detached = true;
            Interlocked.MemoryBarrier(); // запись флага — до чтения счётчика
            SpinWait.SpinUntil(() => Volatile.Read(ref _rendering) == 0, 100);
        }

        protected override void GenerateAudio(Span<float> buffer, int channels) => Fill(buffer, channels);

        public void Fill(Span<float> buffer, int channels)
        {
            Interlocked.Increment(ref _rendering);
            try { FillCore(buffer, channels); }
            finally { Interlocked.Decrement(ref _rendering); }
        }

        private void FillCore(Span<float> buffer, int channels)
        {
            if (_detached) { buffer.Clear(); return; }
            if (!FreezeHeartbeatForTest) Volatile.Write(ref LastFill, Environment.TickCount64);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (channels == Channels) deck.Render(buffer, channels, SampleRate);
                else
                {
                    // Делегат создаётся один раз: в звуковом потоке — без выделений памяти (аудит 01.12).
                    _render ??= stereo => deck.Render(stereo, Channels, SampleRate);
                    Route(buffer, channels, pair, ref _stereo, _render);
                }
                Gaps.Filled(started, System.Diagnostics.Stopwatch.GetTimestamp(), deck);
            }
            catch (Exception ex)
            {
                // Сбой в звуковом потоке не роняет программу: тишина, одна запись в журнал (аудит 01.12).
                buffer.Clear();
                if (!_failed) { _failed = true; AppLog.Error("Сбой в звуковом потоке", ex); }
            }
        }
    }

    /// <summary>Стерео — в пару каналов многоканального буфера, остальные каналы — тишина.</summary>
    public static void Route(Span<float> buffer, int channels, int pair, ref float[] scratch, SpanAction render)
    {
        var frames = buffer.Length / channels;
        if (scratch.Length < frames * Channels) scratch = new float[frames * Channels];
        var stereo = scratch.AsSpan(0, frames * Channels);
        render(stereo);
        buffer.Clear();
        var left = Math.Min(pair * 2, channels - 2);
        for (var f = 0; f < frames; f++)
        {
            buffer[f * channels + left] = stereo[f * 2];
            buffer[f * channels + left + 1] = stereo[f * 2 + 1];
        }
    }

    public delegate void SpanAction(Span<float> stereo);
}

using Donskikh.Core;

namespace Donskikh.Audio;

/// <summary>
/// Предпрослушка (Mac 1.1.14, <c>PreviewEngine</c>): свой звуковой движок — своя дека и свой выход на выбранную
/// звуковую карту и пару каналов. Наушники на отдельной карте или паре каналов — основной трек играет дальше.
/// Читает любой источник (файл, отрезок CUE, FFmpeg). Карта и файл открываются в фоне (<see cref="PrepareAsync"/>), окно
/// включает уже готовый звук (<see cref="PlayPrepared"/>).
/// </summary>
/// <param name="main">Основной плеер: очередь работ с картой у них общая, и его выход сверяется с выходом прослушки.</param>
public sealed class PreviewEngine : IDisposable
{
    private readonly object _routeGate = new(); // выход; держится, пока карта открывается, — не в потоке окна
    private readonly object _gate = new();      // файл прослушки
    private readonly Mixing.DeckMixer _mixer = new(prefetch: true);
    private readonly PlaybackService? _main;
    private readonly DeviceQueue _queue;
    private volatile AudioOutput? _output;
    private (string? Device, int Pair, int Version)? _route;
    private (IFrameSource Source, double GainDb, Func<IFrameSource> Reopen)? _prepared;
    private volatile bool _asMain;

    /// <summary>Доиграла (не из потока окна).</summary>
    public event Action? Finished;

    public PreviewEngine(PlaybackService? main = null)
    {
        _main = main;
        _queue = main?.DeviceWork ?? new DeviceQueue();
        _mixer.Active.Ended += () => Finished?.Invoke();
    }

    public bool IsPlaying => _mixer.Active.State == DeckState.Playing;

    /// <summary>Место прослушки, секунды трека (у трека CUE — от его начала, как у основного плеера).</summary>
    public double Position => _mixer.Active.LivePosition.TotalSeconds;

    public float Volume { get => _mixer.Active.Volume; set => _mixer.Active.Volume = value; }

    /// <summary>Куда прослушка звучит на самом деле: устройство (у «по умолчанию» — системное) и пара каналов; null — выход закрыт.</summary>
    public (string Name, int Pair)? OpenedRoute =>
        _output is { IsOpen: true } o ? (_main?.NameOf(o) ?? o.DeviceName, o.ChannelPair) : null;

    /// <summary>
    /// Прослушка звучит туда же, куда основной звук, — по открытым выходам обоих, а не по настройкам: «по умолчанию» может
    /// оказаться картой прослушки, а два трека разом в одном выходе не звучат.
    /// </summary>
    public bool SharesMain => _asMain || _main?.OutputRoute is { } main && OpenedRoute is { } own && main == own;

    /// <summary>Выход: устройство (null — по умолчанию) и пара каналов. Открывается при первой прослушке. Ждёт карту.</summary>
    /// <param name="version">Набор устройств (<see cref="PlaybackService.DevicesVersion"/>): карту переподключили — выход открывается заново.</param>
    /// <param name="exact">Нужна именно эта пара: у карты её не оказалось — отказ, а не первая.</param>
    public void Route(string? device, int pair, int version = 0, bool exact = true)
    {
        lock (_routeGate)
        {
            if (_route == (device, pair, version) && _output is { IsOpen: true }) return;
            // Сначала открыть, потом запомнить: после отказа карты повтор на тот же выход считался уже открытым,
            // и прослушка «шла» без звука, пока не выберешь другой выход.
            _route = null;
            try
            {
                if (_output == null) _output = new AudioOutput(_mixer, device, pair, Check);
                else _output.Open(device, pair, Check);
            }
            catch
            {
                _output?.Dispose();
                _output = null;
                throw;
            }
            _route = (device, pair, version);
        }

        void Check(bool isDefault, int opened)
        {
            // Выбранного устройства нет в системе — звук прослушки в колонки зала не уходит.
            if (device != null && isDefault) throw new InvalidOperationException(Localizer.F("Устройство «{0}» не подключено.", device));
            // Карта ответила, что каналов меньше: первая пара — обычно колонки зала, туда прослушке нельзя (W10 №10).
            if (exact && opened != pair)
                throw new InvalidOperationException(Localizer.F("У «{0}» сейчас нет каналов {1}–{2} — выберите другие каналы для предпрослушки.",
                    device ?? Localizer.T("по умолчанию"), 2 * pair + 1, 2 * pair + 2));
        }
    }

    /// <summary>
    /// Открыть в фоне выход и файл. <paramref name="device"/> null — туда же, куда основной звук. false — прослушку успели
    /// отменить или сменить (<paramref name="isStale"/>). Отрезок CUE — <paramref name="start"/>/<paramref name="end"/>.
    /// </summary>
    public Task<bool> PrepareAsync(string? device, int pair, string path, double? start, double? end, double gainDb, Func<bool> isStale) => _queue.Run(() =>
    {
        if (isStale()) return false;
        var version = _main?.DevicesVersion ?? 0;
        if (device == null && _main?.RouteForPreview() is { } same) Route(same.Device, same.Pair, version, same.Exact);
        else Route(device, pair, version);
        _asMain = device == null;
        lock (_gate)
        {
            if (isStale()) return false;
            DropPrepared();
            _prepared = (AudioDecoding.Open(path, start, end), gainDb, () => AudioDecoding.Open(path, start, end));
        }
        return true;
    });

    /// <summary>Играть подготовленное с <paramref name="from"/> (секунды трека; отрезок CUE начинается с нуля). Карту не ждёт.</summary>
    public void PlayPrepared(double from)
    {
        lock (_gate)
        {
            if (_prepared is not { } ready) return;
            _prepared = null;
            var deck = _mixer.Active;
            deck.Load(ready.Source, "preview", ready.GainDb, ready.Reopen);
            deck.Cue(TimeSpan.FromSeconds(Math.Max(0, from)));
            deck.PlayNow();
        }
        _started = Now();
    }

    /// <summary>С каким выходом прослушка началась.</summary>
    private sealed record Started((string Name, int Pair)? Own, AudioOutput.DeviceEntry? Card, string? System, (string Name, int Pair)? Main, bool Shares);
    private Started? _started;

    private Started Now()
    {
        var own = OpenedRoute;
        // Смена системного устройства важна, только если прослушка идёт в него (запасной путь сам за ней не следует).
        var system = _output is { IsDefaultDevice: true } ? _main?.KnownDefault : null;
        var card = own is { } o && _main?.KnownEntry(o.Name) is { } entry ? entry with { IsDefault = false } : null;
        return new(own, card, system, _main?.OutputRoute, SharesMain);
    }

    /// <summary>
    /// Выход прослушки уже не тот, с которым она началась: карта пропала, сменила каналы или формат, системное устройство
    /// стало другим — или основной звук теперь идёт туда же (либо ушёл оттуда). Вызывать из потока окна.
    /// </summary>
    public bool RouteIsLost()
    {
        if (_started is not { } was) return false;
        var now = Now();
        if (now.Own == null || now.Own != was.Own) return true;
        if (was.Card != null && now.Card != was.Card || was.System != null && now.System != was.System) return true;
        // Основной вывод закрыт (его сейчас открывают заново) — решит проверка после этого.
        if (now.Main != null && was.Main != null && (now.Shares != was.Shares || _asMain && now.Main != was.Main)) return true;
        _started = was with { Card = was.Card ?? now.Card, System = was.System ?? now.System, Main = was.Main ?? now.Main };
        return was.Main == null && now.Main != null && now.Shares != was.Shares;
    }

    /// <summary>Сразу: ни карту, ни файл не ждёт.</summary>
    public void Stop()
    {
        _started = null;
        _mixer.Active.Pause();
    }

    public bool HoldsFile { get { lock (_gate) return _prepared != null || _mixer.Active.State != DeckState.Empty; } }

    /// <summary>Закрыть файл прослушки (на паузе он остаётся открытым — Windows не даст его убрать).</summary>
    public void Release()
    {
        lock (_gate)
        {
            DropPrepared();
            _mixer.Active.Unload();
        }
    }

    private void DropPrepared()
    {
        _prepared?.Source.Dispose();
        _prepared = null;
    }

    /// <summary>Закрыть файл и выход — в очереди работ с картой, не ожидая её.</summary>
    public Task CloseAsync()
    {
        Stop();
        return _queue.RunAlways(() =>
        {
            lock (_routeGate)
            {
                _output?.Dispose();
                _output = null;
                _route = null;
            }
            Release(); // файл прослушки закрывается вместе с движком
        });
    }

    public void Dispose()
    {
        try { CloseAsync().Wait(PlaybackService.ExitWait); }
        catch (AggregateException ex) { AppLog.Warn($"Выход прослушки закрылся с ошибкой: {ex.InnerException?.Message}"); }
    }
}

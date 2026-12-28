using Donskikh.Core;
using Donskikh.Audio.Mixing;
using Donskikh.Core.Mixing;

namespace Donskikh.Audio;

/// <summary>
/// Воспроизведение для окна: дека + вывод. Устройство открывается при первом треке, чтобы программа
/// запускалась и без звуковой карты (облачная проверка). Следит за устройствами: выбранное отключили —
/// звук идёт в устройство по умолчанию; подключили снова — возвращается в него (как на Mac).
/// Карта открывается, меняется и закрывается только в очереди <see cref="DeviceQueue"/>; свойства читают снимок и её не ждут.
/// </summary>
public sealed class PlaybackService : IDisposable
{
    private readonly DeckMixer _mixer = new();
    private Deck _deck => _mixer.Active;
    private readonly Timer _watchdog;
    /// <summary>Меняется только в очереди устройств; читается откуда угодно.</summary>
    private volatile AudioOutput? _output;
    private int _disposed;

    /// <summary>Все работы с картой — основной и прослушки: вторая не открывается, пока первая меняет выход.</summary>
    internal DeviceQueue DeviceWork { get; } = new();

    /// <summary>Сколько выход из программы ждёт звуковую карту: дольше — процесс завершается без неё.</summary>
    internal static TimeSpan ExitWait { get; set; } = TimeSpan.FromSeconds(1.5);

    public PlaybackService()
    {
        foreach (var deck in _mixer.Decks)
        {
            var d = deck;
            // Конец трека важен только у звучащей деки и только без перехода (переход сам меняет трек).
            d.Ended += () => { if (d == _mixer.Active && !_mixer.HasTransition) TrackEnded?.Invoke(this, EventArgs.Empty); };
            d.TrackStarted += tag => { if (d == _mixer.Active) TrackStarted?.Invoke(this, tag); };
        }
        _mixer.TransitionStarted += tag => TransitionStarted?.Invoke(this, tag);
        _mixer.TransitionFinished += tag => TransitionFinished?.Invoke(this, tag);
        _mixer.FadeReached += () => FadeReached?.Invoke();
        _deviceEvents = DeviceEvents.Listen(NoteDevicesChanged);
        _watchdog = new Timer(_ => CheckDevices(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    /// <summary>Трек доиграл до конца, а следующего нет. Приходит не из потока окна.</summary>
    public event EventHandler? TrackEnded;

    /// <summary>Зазвучал заранее открытый следующий трек (без паузы); аргумент — его метка. Не из потока окна.</summary>
    public event EventHandler<object?>? TrackStarted;

    /// <summary>Автосведение: новый трек зазвучал (переход начался); аргумент — его метка. Не из потока окна.</summary>
    public event EventHandler<object?>? TransitionStarted;

    /// <summary>Автосведение: переход закончен, теперь звучит новый трек. Не из потока окна.</summary>
    public event EventHandler<object?>? TransitionFinished;

    /// <summary>Звук перешёл на другое устройство (отключили/подключили); аргумент — понятное сообщение.</summary>
    public event EventHandler<string>? DeviceChanged;

    public bool IsPlaying => _mixer.WantsToPlay;
    public bool IsLoaded => _deck.State != DeckState.Empty;
    public TimeSpan Duration => _deck.Duration;
    public string? OutputDeviceName => OutputRoute?.Name ?? _output?.DeviceName;
    public object? CurrentTag => _deck.CurrentTag;

    /// <summary>Слышимое место для курсора (плавно, с учётом задержки вывода).</summary>
    public TimeSpan LivePosition => _deck.LivePosition;

    public TimeSpan Position
    {
        get => _deck.Position;
        set
        {
            CancelPendingLoop(); // перемотка: готовящаяся петля не включится и не утянет звук назад (аудит 08.12)
            _deck.Seek(value);
        }
    }

    /// <summary>Громкость 0…1 по ползунку (в звук идёт квадрат, как на Mac).</summary>
    public float Volume
    {
        get => _deck.Volume;
        set { foreach (var d in _mixer.Decks) d.Volume = value; }
    }

    /// <summary>Баланс −1…1.</summary>
    public float Balance
    {
        get => _deck.Balance;
        set { foreach (var d in _mixer.Decks) d.Balance = value; }
    }

    /// <summary>Куда идёт звук: устройство (null — по умолчанию) и пара каналов (0 — 1–2, 1 — 3–4…).</summary>
    public sealed record OutputChoice(string? Device, int Pair);

    private readonly object _choiceGate = new();
    /// <summary>Последний выбор человека; пока карта открывается, он отличается от <see cref="_applied"/>.</summary>
    private volatile OutputChoice _wanted = new(null, 0);
    /// <summary>Выбор, с которым вывод открыт (или откроется). Меняется только в очереди устройств.</summary>
    private volatile OutputChoice _applied = new(null, 0);

    /// <summary>
    /// Выбрать устройство и пару. Возвращается сразу, карта открывается в фоне. Итог: применённый выбор; null — его сменил
    /// следующий (последний побеждает); исключение — не открылось, звук вернулся на прежний выход.
    /// </summary>
    public Task<OutputChoice?> SelectAsync(Func<OutputChoice, OutputChoice> change)
    {
        OutputChoice target;
        lock (_choiceGate)
        {
            target = change(_wanted);
            // Всегда новая запись: по ней самой видно, что выбор ещё последний.
            _wanted = target = new OutputChoice(string.IsNullOrEmpty(target.Device) ? null : target.Device, Math.Max(0, target.Pair));
        }
        return OnDevice(() =>
        {
            if (!ReferenceEquals(_wanted, target)) return null;
            _refused = null;
            return OpenOrReturn(target) ? target : null;
        });
    }

    public Task<OutputChoice?> SelectDeviceAsync(string? device) => SelectAsync(c => c with { Device = device });
    public Task<OutputChoice?> SelectPairAsync(int pair) => SelectAsync(c => c with { Pair = pair });

    /// <summary>Работа с картой в очереди; после неё маршрут мог стать другим.</summary>
    private Task<T> OnDevice<T>(Func<T> work) => DeviceWork.Run(() =>
    {
        try { return work(); }
        finally { RouteChanged?.Invoke(); }
    });

    /// <summary>Вывод открыли, сменили или не смогли открыть. Не из потока окна.</summary>
    public event Action? RouteChanged;

    /// <summary>Вывод для играющего трека не открылся; аргумент — понятное сообщение. Не из потока окна.</summary>
    public event Action<string>? OutputUnavailable;

    /// <summary>Выбранное устройство вывода (null — по умолчанию). Запись ждёт карту — окну нужен <see cref="SelectDeviceAsync"/>.</summary>
    public string? PreferredDevice
    {
        get => _wanted.Device;
        set => SelectDeviceAsync(value).GetAwaiter().GetResult();
    }

    /// <summary>Вывод открыт. Не ждёт карту, как и остальные свойства.</summary>
    public bool IsOutputOpen => _output is { IsOpen: true };

    internal AudioOutput? OutputForTest => _output;

    /// <summary>Карту открывают, меняют или закрывают прямо сейчас.</summary>
    public bool IsOutputBusy => DeviceWork.IsBusy;

    /// <summary>Настоящее устройство (у «по умолчанию» — которое сейчас системное) и пара каналов; null — вывод закрыт.</summary>
    public (string Name, int Pair)? OutputRoute =>
        _output is { IsOpen: true } o ? (NameOf(o), o.ChannelPair) : null;

    /// <summary>За системным устройством обычный путь следует сам — его имя знает список, а запасной остаётся на открытом.</summary>
    internal string NameOf(AudioOutput output) =>
        !output.IsDefaultDevice ? output.DeviceName : output.FallbackDefault ?? KnownDefault ?? output.DeviceName;

    /// <summary>Системное устройство по последнему чтению списка.</summary>
    internal string? KnownDefault => _known?.FirstOrDefault(d => d.IsDefault)?.Name;

    /// <summary>Выход «как основной» для прослушки (в очереди устройств): что открыто на самом деле, иначе — что выбрано.</summary>
    internal (string? Device, int Pair, bool Exact) RouteForPreview()
    {
        if (_output is not { } o)
        {
            // Основной вывод ещё не открывали, а выбранной карты нет — он пойдёт в системную, и прослушка туда же.
            if (_applied.Device is { } device && _known is { } known && known.All(d => d.Name != device)) return (null, 0, false);
            return (_applied.Device, _applied.Device == null ? 0 : _applied.Pair, false);
        }
        return o.IsDefaultDevice ? (null, 0, true) : (_applied.Device, o.ChannelPair, o.IsOpen);
    }

    /// <summary>Выбранное устройство, которое не открылось: сторож не пробует его каждые 2 с, пока его не переподключат или не выберут снова.</summary>
    private string? _refused;

    /// <summary>
    /// Открыть выбранное; не вышло — вернуть прежний выход (или системный): музыка не остаётся без звука.
    /// false — не открылось, но человек уже выбрал другое: откроется оно.
    /// </summary>
    private bool OpenOrReturn(OutputChoice target)
    {
        var old = _applied;
        _applied = target;
        if (_output == null) return true;
        try { _output.Open(target.Device, target.Pair); return true; }
        catch (Exception first)
        {
            _applied = old;
            lock (_choiceGate)
            {
                if (!ReferenceEquals(_wanted, target))
                {
                    AppLog.Warn($"«{target.Device ?? "по умолчанию"}» не открылось, уже выбрано другое: {first.Message}");
                    return false;
                }
                _wanted = old;
            }
            try { _output.Open(old.Device, old.Pair); }
            catch (Exception ex) when (old.Device != null)
            {
                AppLog.Error("Прежний выход тоже не открылся — звук на системный", ex);
                _refused = old.Device;
                _output.Open(null);
            }
            throw;
        }
    }

    /// <summary>Пара каналов выбранного многоканального устройства (0 — 1–2, 1 — 3–4…). Пока карта открывается — выбранная.</summary>
    public int ChannelPair => ReferenceEquals(_wanted, _applied) ? _output?.ChannelPair ?? _wanted.Pair : _wanted.Pair;

    /// <summary>Каналов у устройства, если список уже прочитан; null — ещё не известно. Не ждёт.</summary>
    public int? KnownChannels(string device)
    {
        if (_known == null) Refresh();
        return _known?.FirstOrDefault(d => d.Name == device)?.Channels;
    }

    /// <summary>
    /// Растёт, когда с устройствами что-то стало другим: набор, число каналов или формат карты, системное устройство.
    /// Прослушка открывает свой выход заново.
    /// </summary>
    public int DevicesVersion => Volatile.Read(ref _devicesVersion);
    private int _devicesVersion;

    /// <summary>Список устройств прочитан впервые или стал другим. Не из потока окна.</summary>
    public event Action? DeviceListChanged;

    /// <summary>Сторож перечитал устройства (каждые 2 с). Не из потока окна.</summary>
    public event Action? DevicesChecked;

    /// <summary>Сторож работает и без открытого вывода: идёт прослушка.</summary>
    public bool WatchDevices { get; set; }

    /// <summary>Каналов у устройства (неизвестно — 2).</summary>
    public int ChannelsOf(string device) => KnownChannels(device) ?? 2;

    /// <summary>Список устройств уже известен (или точно не читается).</summary>
    public bool DevicesKnown => _known != null || _scanFailed;
    private volatile bool _scanFailed;

    /// <summary>
    /// Устройства вывода (имя, «по умолчанию») по последнему чтению; новое чтение начинается в фоне, другой список придёт
    /// событием <see cref="DeviceListChanged"/>. Не ждёт: карта, которая отвечает секундами, подвешивала окно (отчёт 5241f0, 6,5 с).
    /// </summary>
    public IReadOnlyList<(string Name, bool IsDefault)> Devices()
    {
        Refresh();
        return (_known ?? []).Select(d => (d.Name, d.IsDefault)).ToList();
    }

    private volatile IReadOnlyList<AudioOutput.DeviceEntry>? _known;
    private readonly object _refreshGate = new();
    private Task? _refresh;

    /// <summary>Запись об устройстве по последнему чтению; null — нет или список не прочитан.</summary>
    internal AudioOutput.DeviceEntry? KnownEntry(string name) => _known?.FirstOrDefault(d => d.Name == name);

    /// <summary>Перечитать устройства (тесты подменяют).</summary>
    internal Func<IReadOnlyList<AudioOutput.DeviceEntry>> ScanDevices { get; set; } = AudioOutput.Scan;

    private Task Refresh()
    {
        lock (_refreshGate)
        {
            if (_refresh is not { IsCompleted: false })
                _refresh = Task.Run(() =>
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var news = false;
                    try
                    {
                        var before = _known;
                        var now = ScanDevices();
                        news = before == null || !before.ToHashSet().SetEquals(now);
                        _known = now;
                        _scanFailed = false;
                        if (before != null && news) Interlocked.Increment(ref _devicesVersion);
                    }
                    catch (Exception ex)
                    {
                        news = !DevicesKnown;
                        _scanFailed = true;
                        AppLog.Warn($"Список звуковых устройств не прочитан: {ex.Message}");
                    }
                    if (watch.ElapsedMilliseconds > 1500) AppLog.Warn($"Windows отдавала список звуковых устройств {watch.ElapsedMilliseconds} мс");
                    if (news) DeviceListChanged?.Invoke();
                });
            return _refresh;
        }
    }

    private Task<bool>? _opening, _watched;

    /// <summary>Открыть вывод, если закрыт. Одна работа на всех, кто просит, пока она не закончилась.</summary>
    private Task<bool> EnsureOutputAsync()
    {
        lock (_choiceGate)
            return _opening is { IsCompleted: false } ? _opening : _opening = OnDevice(() => { EnsureOutput(); return true; });
    }

    /// <summary>Вывод нужен, ждать его нельзя (окно): откроется в фоне, трек зазвучит следом; не вышло — <see cref="OutputUnavailable"/>.</summary>
    private void OpenInBackground()
    {
        if (IsOutputOpen || _disposed != 0) return;
        var opening = EnsureOutputAsync();
        if (Interlocked.Exchange(ref _watched, opening) != opening) _ = Report(opening);

        async Task Report(Task work)
        {
            try { await work.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* выход из программы */ }
            catch (Exception ex)
            {
                AppLog.Error("Нет звука", ex);
                OutputUnavailable?.Invoke(ex.Message);
            }
        }
    }

    private AudioOutput EnsureOutput()
    {
        if (_output is { IsOpen: true }) return _output;
        // Оборванная карта ещё закрывается (драйвер висит): каждое «Играть» бросало бы ещё одну — ждём сторожа.
        if (_output is { IsStalled: true, HangingCloses: > 0 }) return _output;
        if (_output != null)
        {
            // Вывод закрыт (карту выдернули, а открыть другую не вышло): открыть заново, иначе трек «играл» бы в пустоту.
            try { _output.Open(_refused == _applied.Device ? null : _applied.Device, _applied.Pair); return _output; }
            catch (Exception ex) { AppLog.Warn($"Вывод не открылся заново: {ex.Message}"); }
            try { _output.Open(null); _refused = _applied.Device; return _output; }
            catch (Exception ex)
            {
                throw new AudioDeviceUnavailableException(Localizer.T("Нет устройства вывода звука — подключите колонки или наушники."), ex);
            }
        }
        try { return _output = new AudioOutput(_mixer, _applied.Device, _applied.Pair); }
        catch (Exception ex)
        {
            // Выбранная карта не открылась — играем на системном, а не молчим.
            if (_applied.Device is { } chosen)
            {
                AppLog.Error($"«{chosen}» не открылось — звук на системное устройство", ex);
                _refused = chosen;
                try { return _output = new AudioOutput(_mixer); }
                catch (Exception second) { ex = second; }
            }
            throw new AudioDeviceUnavailableException(Localizer.T("Нет устройства вывода звука — подключите колонки или наушники."), ex);
        }
    }

    /// <param name="start">Начало отрезка (трек CUE), секунды.</param>
    /// <param name="end">Конец отрезка; null — до конца файла.</param>
    /// <param name="gainDb">Усиление трека (ReplayGain), дБ.</param>
    /// <param name="waitForOutput">
    /// true — сначала дождаться карты: нет звука — <see cref="AudioDeviceUnavailableException"/>, файл даже не открывается.
    /// false (окно) — карта открывается в фоне, трек уже загружен и зазвучит, как только она ответит.
    /// </param>
    public void Load(string path, object? tag = null, double? start = null, double? end = null, double gainDb = 0, bool waitForOutput = true)
    {
        using var uiStep = UiSteps.Enter("Звук: загрузка трека");
        if (!waitForOutput) OpenInBackground();
        else if (!IsOutputOpen) EnsureOutputAsync().GetAwaiter().GetResult();
        var source = AudioDecoding.Open(path, start, end);
        // Звучащее (и оба трека сведения) затихает за 30 мс, потом подменяется — без щелчка (Mac 1.1.15).
        CancelPendingLoop();
        FadeOutAndWait();
        _mixer.DropFade();
        _mixer.CancelTransition();
        _deck.Load(source, tag, gainDb, () => AudioDecoding.Open(path, start, end));
    }

    /// <summary>
    /// Мягко заглушить всё звучащее (пауза дек — затухание 30 мс) и дождаться тишины, не дольше <paramref name="maxMs"/>.
    /// true — что-то играло. Вызывать не из звукового потока.
    /// </summary>
    private bool FadeOutAndWait(int maxMs = 80)
    {
        if (!_mixer.BeginFadeOut()) return false;
        if (!IsOutputOpen) return true; // карта закрыта или ещё открывается: звука нет, ждать тишины нечего
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < maxMs && !_mixer.IsSilent) Thread.Sleep(2);
        return true;
    }

    /// <summary>Открыть следующий трек заранее — он зазвучит без паузы.</summary>
    public void QueueNext(string path, object? tag = null, double? start = null, double? end = null, double gainDb = 0) =>
        _deck.QueueNext(AudioDecoding.Open(path, start, end), tag, gainDb, () => AudioDecoding.Open(path, start, end));

    public void SetCurrentGain(double gainDb) => _deck.SetCurrentGain(gainDb);

    /// <summary>Настройки эквалайзера (применяются сразу, без перерыва звука).</summary>
    public void SetEqualizer(EqualizerSettings settings)
    {
        foreach (var d in _mixer.Decks) d.Equalizer.Apply(settings, AudioOutput.SampleRate);
    }

    /// <summary>Уровни выхода для индикатора.</summary>
    public (float RmsLeft, float RmsRight, float PeakLeft, float PeakRight) Levels => IsPlaying ? _mixer.Levels : default;

    public void ClearNext() => _deck.ClearNext();

    /// <summary>Метка заранее открытого следующего трека (для проверок).</summary>
    public object? NextTag => _deck.NextTag;

    /// <summary>Пауза и продолжение — у обеих дек, если идёт переход.</summary>
    /// <remarks>Карту выдернули или она не открылась при запуске — открывается заново, иначе трек «играл» бы в пустоту.</remarks>
    public void Play()
    {
        using var uiStep = UiSteps.Enter("Звук: играть");
        if (!IsPlaying) _mixer.ReleaseFade(); // пауза посреди фейда и снова «играть» — трек звучит как обычно
        _mixer.SetPlaying(true);
        if (IsLoaded) OpenInBackground();
    }

    public void Pause()
    {
        using var uiStep = UiSteps.Enter("Звук: пауза");
        _mixer.SetPlaying(false);
    }

    public void Stop()
    {
        using var uiStep = UiSteps.Enter("Звук: стоп");
        // Сначала тишина (оба трека сведения затихают), потом отмена перехода — без щелчка (Mac 1.1.15).
        FadeOutAndWait();
        _mixer.DropFade();
        _mixer.CancelTransition();
        CancelPendingLoop();
        _deck.Pause();
        _deck.Seek(TimeSpan.Zero);
    }

    /// <summary>Закрыть все файлы: звук затихает, деки пустеют. Может ждать поток чтения — не в потоке окна.</summary>
    public void Release()
    {
        CancelPendingLoop();
        FadeOutAndWait();
        _mixer.DropFade();
        _mixer.CancelTransition();
        foreach (var deck in _mixer.Decks) deck.Unload();
    }

    // ── Фейд ──────────────────────────────────────────────────────────────────

    /// <summary>Фейд дошёл до тишины — пора остановить трек. Из звукового потока.</summary>
    public event Action? FadeReached;

    /// <summary>Прогресс фейда 0…1; null — не идёт.</summary>
    public double? FadeProgress => _mixer.FadeProgress;

    /// <summary>Плавно заглушить звучащее (во время сведения — оба трека).</summary>
    public void StartFade(FadeKind kind, double seconds, double beatPeriod) => _mixer.StartFade(kind, seconds, beatPeriod, AudioOutput.SampleRate);

    /// <summary>Передумали: звук возвращается.</summary>
    public void CancelFade() => _mixer.ReleaseFade();

    // ── Автосведение ──────────────────────────────────────────────────────────

    /// <summary>Переход подготовлен (новый трек ждёт своей доли) или идёт.</summary>
    public bool HasTransition => _mixer.HasTransition;

    /// <summary>Прогресс идущего перехода 0…1; null — не идёт.</summary>
    public double? TransitionProgress => _mixer.TransitionProgress;

    /// <summary>Место нового трека во время перехода (слышимое) и его длительность; null — переход не идёт.</summary>
    public (TimeSpan Position, TimeSpan Duration)? IncomingPosition => _mixer.IncomingPosition;

    /// <summary>Темп звучащего трека сейчас (после перехода — подстроенный, пока не вернётся к исходному).</summary>
    public double ActiveTempo => _deck.Tempo;

    /// <summary>Принять открытый источник во вторую деку после проверки актуальности запроса.</summary>
    public void PrepareTransition(IFrameSource source, Func<IFrameSource> reopen, TransitionPlan plan, object tag, double gainDb)
    {
        _mixer.CancelTransition();
        var standby = _mixer.Standby;
        standby.Volume = _deck.Volume;
        standby.Balance = _deck.Balance;
        standby.Load(source, tag, gainDb, reopen);
        _mixer.StartTransition(plan, tag);
    }

    public void CancelTransition() => _mixer.CancelTransition();

    /// <summary>Закончить идущий переход сразу (перемотка, другой трек).</summary>
    /// <remarks>
    /// Идущий переход: оба трека затихают за 30 мс, новый становится основным и продолжает с того же места, нарастая
    /// за 30 мс («Вперёд» и перемотка во время сведения без щелчка и без скачка громкости, Mac 1.1.15).
    /// </remarks>
    /// <param name="resume">false — для «Стопа»: новый трек не нарастает, чтобы тут же затихнуть снова (аудит 08.12:
    /// иначе окно ждало дважды, а между затуханиями мог проскочить всплеск нового трека).</param>
    public void FinishTransitionNow(bool resume = true)
    {
        var wasPlaying = _mixer.TransitionProgress != null && FadeOutAndWait();
        _mixer.FinishTransitionNow();
        if (wasPlaying && resume) _deck.Play();
    }

    // ── Петли и метки ─────────────────────────────────────────────────────────

    /// <summary>Идущая петля (секунды файла деки) или null.</summary>
    public (double Start, double End)? LoopRange => _deck.LoopRange;

    /// <summary>
    /// Включить петлю: сразу из памяти деки, иначе (петля далеко) звук готовится в фоне и петля включается следом.
    /// true — включена сразу.
    /// </summary>
    private int _loopRequest;

    public async Task<bool> SetLoopAsync(double start, double end)
    {
        var deck = _deck;
        var request = Interlocked.Increment(ref _loopRequest);
        if (deck.TrySetLoop(start, end)) return true;
        var slot = deck.CurrentSlot;
        float[]? sound;
        Volatile.Write(ref _pendingLoop, request);
        try
        {
            sound = await Task.Run(() =>
            {
                if (LoopReadDelayForTest > 0) Thread.Sleep(LoopReadDelayForTest);
                return deck.ReadSound(start, end);
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        finally { if (Volatile.Read(ref _pendingLoop) == request) Volatile.Write(ref _pendingLoop, 0); }
        // Пока звук петли читался, её выключили, включили другую, перемотали или сменили трек — эта петля уже не нужна
        // (Mac 1.1.14, аудит 01.12: выключенная петля «воскресала», когда подготовка заканчивалась позже выхода).
        return sound != null && deck == _deck && request == Volatile.Read(ref _loopRequest) && deck.SetLoop(start, end, sound, slot);
    }

    /// <summary>Петля готовится (звук читается в фоне) и ещё не включена.</summary>
    public bool IsLoopPending => Volatile.Read(ref _pendingLoop) is var p && p != 0 && p == Volatile.Read(ref _loopRequest);

    private int _pendingLoop;

    /// <summary>Задержка чтения звука петли, мс (проверки: петля «готовится» заведомо дольше перемотки).</summary>
    internal static int LoopReadDelayForTest;

    /// <summary>Готовящаяся петля больше не нужна (перемотка, метка, прыжок, смена трека).</summary>
    public void CancelPendingLoop() => Interlocked.Increment(ref _loopRequest);

    /// <summary>Выйти из петли; и петля, которая ещё готовится, не включится.</summary>
    public void ReleaseLoop()
    {
        Interlocked.Increment(ref _loopRequest);
        _deck.ReleaseLoop();
    }

    /// <summary>Запас до точки подмены плавного прыжка: звук с места назначения успевает прочитаться (как Mac).</summary>
    public const double BeatJumpLeadSeconds = 0.15;

    /// <summary>
    /// Сколько звука с места прыжка готовится заранее. 3 с — чтобы медленная перемотка (FFmpeg: M4A, OGG… читает
    /// файл с начала) успела, пока звучит подготовленное, — без провала после прыжка назад (аудит 01.12).
    /// </summary>
    public const double BeatJumpMaterialSeconds = 3.0;

    /// <summary>
    /// Плавный Beat Jump на <paramref name="delta"/> секунд деки (как Mac 1.1.13): подмена не раньше чем через 0,15 с,
    /// с сеткой — на ближайшей следующей доле; место назначения — ровно ±delta от звука в точке подмены; склейка 12 мс.
    /// false — нельзя (пауза, переход, край трека): нужна обычная перемотка.
    /// </summary>
    public async Task<bool> BeatJumpSmoothAsync(double delta, (double First, double Period)? grid, double period)
    {
        var deck = _deck;
        if (!IsPlaying || _mixer.TransitionProgress != null || deck.LoopRange != null || !double.IsFinite(delta)) return false;
        CancelPendingLoop();
        var slot = deck.CurrentSlot;
        double switchAt, target;
        if (deck.PendingSplice is { } pending)
        {
            // Второе нажатие до первого прыжка: прыжки складываются (аудит 01.12).
            switchAt = pending.Switch;
            target = pending.Target + delta;
        }
        else
        {
            switchAt = Position.TotalSeconds + BeatJumpLeadSeconds;
            if (grid is { Period: > 0.05 } g && double.IsFinite(g.First))
                switchAt = g.First + Math.Ceiling((switchAt - g.First) / g.Period) * g.Period;
            target = switchAt + delta;
        }
        var duration = Duration.TotalSeconds;
        var margin = Math.Min(0.5, duration * 0.1);
        if (target < 0 || target + 1 > duration - margin) return false;
        float[]? material;
        try { material = await Task.Run(() => deck.ReadSound(target, target + BeatJumpMaterialSeconds)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Файл не открылся ещё раз — не страшно: вызывающий сделает обычную перемотку (аудит 01.12).
            return false;
        }
        return material != null && deck == _deck && deck.ScheduleSplice(switchAt, target, material, period, slot);
    }

    /// <summary>Мгновенный переход на ходу (метка, щелчок по волне); false — нужна обычная перемотка.</summary>
    public bool JumpTo(double seconds)
    {
        if (!IsPlaying || _mixer.TransitionProgress != null) return false;
        CancelPendingLoop();
        return _deck.JumpToPrepared(seconds);
    }

    /// <summary>Подготовить звук с мест меток звучащего трека (3 с с каждой) — переход к ним будет мгновенным.</summary>
    public void PrepareJumps(object? trackTag, IReadOnlyList<double> seconds)
    {
        var deck = _deck;
        if (seconds.Count == 0) return;
        _ = Task.Run(() =>
        {
            foreach (var at in seconds)
            {
                try
                {
                    if (!Equals(deck.CurrentTag, trackTag)) return;
                    if (deck.ReadSound(at, at + 3) is { } sound) deck.AddSnippet(trackTag, at, sound);
                }
                catch (Exception) { /* файл недоступен — переход будет обычной перемоткой */ }
            }
        });
    }

    /// <summary>Плавно вернуть звучащему треку исходный темп за <paramref name="seconds"/> секунд.</summary>
    public void GlideTempoToNormal(double seconds) => _deck.GlideTempo(1, seconds);

    private int _checking;
    private string? _lastDeviceMessage;

    private void CheckDevices()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1) return; // прошлая проверка ещё ждёт карту
        try
        {
            CheckDevicesOnce(NeedsScan(Environment.TickCount64));
            NoteGaps(Environment.TickCount64);
        }
        finally { Volatile.Write(ref _checking, 0); }
    }

    private readonly IDisposable? _deviceEvents;
    /// <summary>Сколько раз ещё перечитать карты: по событию — дважды, второй раз через проверку (драйвер отвечает не сразу).</summary>
    private int _rescans;
    private long _lastScan = long.MinValue / 2;

    /// <summary>С картами что-то стало другим. Из потока Windows: только отметка.</summary>
    internal void NoteDevicesChanged() => Volatile.Write(ref _rescans, 2);

    /// <summary>Windows сообщает о картах сама (тесты подменяют).</summary>
    internal bool HasDeviceEvents { get => _hasDeviceEvents ?? _deviceEvents != null; set => _hasDeviceEvents = value; }
    private bool? _hasDeviceEvents;

    /// <summary>
    /// Читать ли список карт на этой проверке. Чтение перебирает все карты с форматами и на медленной карте может оборвать
    /// звук, поэтому пока всё играет — только по событию Windows и раз в 5 минут для страховки (отчёт fdbe48).
    /// </summary>
    internal bool NeedsScan(long now)
    {
        if (!HasDeviceEvents || _known == null || _scanFailed) return true;
        if (Volatile.Read(ref _rescans) > 0) return true;
        if (_output is { IsOpen: false }) return true; // оборвалась или закрыта: ждём её возвращения
        return now - Interlocked.Read(ref _lastScan) > (IsPlaying || WatchDevices ? 300_000 : 30_000);
    }

    private long _gapsSince = Environment.TickCount64;

    /// <summary>Раз в минуту: были обрывы — одна строка в журнал с тем, что могло их вызвать.</summary>
    private void NoteGaps(long now, bool force = false)
    {
        if (!force && now - _gapsSince < 60_000) return;
        var seconds = (now - _gapsSince) / 1000;
        _gapsSince = now;
        var pause = GC.GetTotalPauseDuration();
        var collected = (pause - _gcPause).TotalMilliseconds;
        _gcPause = pause;
        if (_output?.TakeGaps(_mixer.Decks.Sum(d => d.TakeStarvedMs())) is not { } gaps) return;
        var memory = MemoryState.Read() is { } m ? $"; память: {m.Describe()}" : "";
        AppLog.Warn($"Обрывы звука за {seconds} с: {gaps}; сборка мусора {collected:0} мс{memory}");
    }

    private TimeSpan _gcPause = GC.GetTotalPauseDuration();

    internal void CheckDevicesOnce() => CheckDevicesOnce(scan: true);

    internal void CheckDevicesOnce(bool scan)
    {
        if (_output == null && !WatchDevices) return;
        // Список — до очереди: пока карта отвечает, выбор человека его не ждёт.
        if (scan)
        {
            // Отметка снимается до чтения: событие, пришедшее во время него, не потеряется.
            if (Volatile.Read(ref _rescans) > 0) Interlocked.Decrement(ref _rescans);
            using (SlowCall.Watch("Звук: список устройств")) Refresh().Wait();
            Interlocked.Exchange(ref _lastScan, Environment.TickCount64);
        }
        if (_output != null && _known is { } devices)
        {
            string? message;
            using var slow = SlowCall.Watch("Звук: проверка карты");
            try { message = DeviceWork.Run(() => FollowDevices(devices)).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { return; } // выход из программы
            if (message != null && message != _lastDeviceMessage) DeviceChanged?.Invoke(this, message); // одна и та же ошибка каждые 2 с — один раз
            _lastDeviceMessage = message;
        }
        DevicesChecked?.Invoke();
    }

    /// <summary>В очереди устройств: вывод закрыт, карта вернулась или пропала — открыть то, что нужно. Возвращает сообщение человеку.</summary>
    // Карта вернулась, но звук в неё не идёт и после переоткрытия: три попытки за минуту — дальше системное устройство,
    // а с ним то же самое — дальше попытка раз в 30 с, а не каждые 2 с без конца (ревью 0.19.7).
    private int _stallReopens, _stallStreak;
    private long _firstStallReopen = long.MinValue / 2, _lastStallTry = long.MinValue / 2;
    private bool _stallWaitNoted;

    /// <summary>В очереди устройств: звук в открытую карту не идёт — открыть её (или другую) заново. Сообщение человеку.</summary>
    private string? ReopenStalled(HashSet<string> names, string? system, string? preferred, int pair)
    {
        var output = _output!;
        var now = Environment.TickCount64;
        var name = output.DeviceName;
        var chosen = !output.IsDefaultDevice;
        if (chosen && names.Count > 0 && !names.Contains(name))
        {
            // Выбранную карту выдернули — сразу системное устройство, без счёта попыток (ревью 0.19.7).
            _stallStreak = 0;
            output.Open(null);
            return Localizer.F("«{0}» отключено — звук идёт в «{1}».", name, output.DeviceName);
        }
        if (output.HangingCloses > 0)
        {
            // Прошлая оборванная карта ещё не закрылась (драйвер висит): ту же карту больше не трогать, но на системное
            // перейти можно — иначе тишина до перезапуска (ревью 0.19.7). Системное и так открыто — ждать драйвер.
            if (chosen && output.HangingCloses < 3)
            {
                _refused = preferred ?? name;
                AppLog.Warn($"Звук: «{name}» висит в драйвере — до переподключения звук идёт в системное устройство");
                (_firstStallReopen, _stallReopens, _stallStreak) = (now, 0, 0);
                output.Open(null);
                return Localizer.F("«{0}» не отвечает — звук идёт в «{1}».", name, output.DeviceName);
            }
            // Системное и само зависло (выдернутая карта — устройство Windows по умолчанию): пробовать снова, когда Windows
            // сменит устройство по умолчанию, а иначе раз в 30 с, пока зависших закрытий меньше трёх (ревью 0.19.7).
            var defaultMoved = !chosen && system != null && system != name;
            if (chosen || output.HangingCloses >= 3 || !defaultMoved && now - _lastStallTry < 30_000)
            {
                if (!_stallWaitNoted) AppLog.Warn("Звук: прошлая карта ещё закрывается — жду драйвер");
                _stallWaitNoted = true;
                return null;
            }
        }
        _stallWaitNoted = false;
        if (now - _firstStallReopen > 60_000) (_firstStallReopen, _stallReopens) = (now, 0);
        if (_stallReopens >= 3)
        {
            if (chosen && names.Contains(name))
            {
                // Выбранная карта есть, но звук не берёт: до её переподключения — системное устройство, ему свои три попытки.
                _refused = preferred ?? name;
                AppLog.Warn($"Звук: «{name}» не берёт звук и после переоткрытия — до переподключения звук идёт в системное устройство");
                (_firstStallReopen, _stallReopens, _stallStreak) = (now, 0, 0);
                output.Open(null);
                return Localizer.F("«{0}» не отвечает — звук идёт в «{1}».", name, output.DeviceName);
            }
            if (now - _lastStallTry < 30_000 && !(!chosen && system != null && system != name)) return null;
        }
        _stallReopens++;
        _lastStallTry = now;
        _stallStreak = 0;
        var back = chosen && names.Contains(name) && _refused != (preferred ?? name);
        AppLog.Warn($"Звук: «{name}» перестала брать звук — открываю заново");
        output.Open(back ? preferred ?? name : null, back ? pair : 0);
        AppLog.Info($"Вывод звука открыт заново: {output.DeviceName}");
        return chosen && !back
            ? Localizer.F("«{0}» отключено — звук идёт в «{1}».", name, output.DeviceName)
            : Localizer.F("Звук снова идёт в «{0}».", output.DeviceName);
    }

    private string? FollowDevices(IReadOnlyList<AudioOutput.DeviceEntry> devices)
    {
        if (_output == null) return null;
        var names = devices.Select(d => d.Name).ToHashSet();
        var system = devices.FirstOrDefault(d => d.IsDefault)?.Name;
        var (preferred, pair) = _applied;
        string? message = null;
        try
        {
            if (_refused != null && !names.Contains(_refused)) _refused = null; // отключили — после подключения попробуем снова
            if (_output.IsStalled)
            {
                // Подряд на двух проверках (≈2 с): после сна компьютера поток карты просыпается не сразу (ревью 0.19.7).
                if (++_stallStreak < 2) return null;
                return ReopenStalled(names, system, preferred, pair);
            }
            _stallStreak = 0;
            // Запасной путь сам за системным устройством не следует, а поток мог оборваться (сменили формат карты).
            if (names.Count > 0 && (!_output.IsOpen || system != null && _output.FallbackDefault is { } was && was != system))
            {
                var back = preferred != null && _refused != preferred && names.Contains(preferred);
                _output.Open(back ? preferred : null, pair);
                AppLog.Info($"Вывод звука открыт заново: {_output.DeviceName}");
            }
            else if (_refused != preferred && preferred != null && _output.IsDefaultDevice && names.Contains(preferred))
            {
                _output.Open(preferred, pair);
                message = Localizer.F("Звук снова идёт в «{0}».", preferred);
            }
            else if (!_output.IsDefaultDevice && !names.Contains(_output.DeviceName))
            {
                var gone = _output.DeviceName;
                _output.Open(null);
                message = Localizer.F("«{0}» отключено — звук идёт в «{1}».", gone, _output.DeviceName);
            }
        }
        catch (Exception ex)
        {
            message = Localizer.F("Устройство вывода недоступно: {0}", ex.Message);
            if (!_output.IsOpen && _refused != preferred)
            {
                _refused = preferred;
                try { _output.Open(null); } catch (Exception second) { AppLog.Error("Системное устройство не открылось", second); }
            }
        }
        return message;
    }

    /// <summary>
    /// Выход во время игры: звук мягко затихает (пауза деки — 30 мс) и только потом устройство закрывается —
    /// без щелчка (как на Mac 1.1.9). Ждёт конца затухания, но не дольше <paramref name="deadline"/>.
    /// </summary>
    public void FadeOutForExit(TimeSpan deadline)
    {
        if (!IsOutputOpen || !_mixer.Decks.Any(d => d.State == DeckState.Playing)) return;
        foreach (var d in _mixer.Decks) d.Pause();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < deadline && !_mixer.Decks.All(d => d.IsSilent)) Thread.Sleep(5);
        // Хвост буфера устройства успевает доиграть тишину.
        Thread.Sleep(Math.Max(0, Math.Min((int)(Deck.OutputLatencySeconds * 1000) + 10, (int)(deadline - watch.Elapsed).TotalMilliseconds)));
    }

    /// <summary>Ни одна дека не даёт звука (играют — нет, затухания закончились).</summary>
    public bool IsSilent => _mixer.Decks.All(d => d.IsSilent);

    /// <summary>Что со звуком прямо сейчас, без названий треков: обе деки, переход, открыт ли вывод (для журнала и проверок).</summary>
    public string DescribeSound()
    {
        var decks = string.Join(", ", _mixer.Decks.Select((d, i) => $"дека {i + 1} {(ReferenceEquals(d, _deck) ? "основная " : "")}{d.State}{(d.IsSilent ? "" : " звучит")}"));
        var transition = _mixer.TransitionProgress is { } p ? $"переход {p * 100:0} %" : _mixer.HasTransition ? "переход ждёт" : "перехода нет";
        return $"{decks}; {transition}; вывод {(IsOutputOpen ? "открыт" : "закрыт")}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _watchdog.Dispose();
        NoteGaps(Environment.TickCount64, force: true);
        // Отписка — не здесь: Windows держит её, пока рассылает события, а выход карту не ждёт.
        if (_deviceEvents is { } events) ThreadPool.QueueUserWorkItem(_ => { try { events.Dispose(); } catch (Exception) { /* выход */ } });
        // Карта, которая не отвечает, выход не держит: её работа остаётся в фоне и закончится вместе с процессом.
        DeviceWork.Close();
        var closed = DeviceWork.RunAlways(() =>
        {
            var output = _output;
            _output = null;
            output?.Dispose();
        });
        try
        {
            if (!closed.Wait(ExitWait)) AppLog.Warn($"Звуковая карта не закрылась за {ExitWait.TotalSeconds:0.#} с — выход без ожидания");
        }
        catch (AggregateException ex) { AppLog.Warn($"Звуковая карта закрылась с ошибкой: {ex.InnerException?.Message}"); } // сохранить остальное важнее
        foreach (var d in _mixer.Decks) d.Dispose();
    }
}

/// <summary>Звуковое устройство не открылось (нет карты, отключено, занято другой программой).</summary>
public sealed class AudioDeviceUnavailableException(string message, Exception inner) : Exception(message, inner);

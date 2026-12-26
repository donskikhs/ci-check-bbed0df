using Donskikh.Audio.Mixing;
using Donskikh.Core.Mixing;

namespace Donskikh.Audio;

public enum DeckState { Empty, Paused, Playing, Ended }

/// <summary>
/// Дека: трек → кадры для вывода. Работает в звуковом потоке через <see cref="Render"/> и не зависит
/// от устройства — её можно «проигрывать» в тестах без звуковой карты.
/// Как на Mac: пауза, перемотка и остановка — с затуханием 30 мс (без щелчков), громкость по квадрату
/// с плавным изменением, баланс.
/// Без пауз между треками (gapless): следующий трек открывается заранее (<see cref="QueueNext"/>) и, если
/// частота и каналы совпадают, его кадры идут в тот же фильтр сразу за последним кадром текущего — ни одного
/// пропущенного или лишнего кадра. Момент, когда новый трек действительно зазвучал, сообщает <see cref="TrackStarted"/>.
/// </summary>
public sealed partial class Deck : IDisposable
{
    public const double FadeSeconds = 0.030;
    private const double VolumeSmoothingSeconds = 0.010;

    private sealed class Slot(IDeckSource source, object? tag, float gain, Func<IFrameSource>? reopen = null)
    {
        /// <summary>Открыть этот же звук ещё раз (подготовить звук дальней метки или петли, не трогая играющий).</summary>
        public Func<IFrameSource>? Reopen { get; } = reopen;
        /// <summary>Звук с мест меток (кадр → звук), подготовленный заранее для мгновенного перехода.</summary>
        public Dictionary<long, float[]> Snippets { get; } = [];
        public IDeckSource Source { get; } = source;
        public object? Tag { get; } = tag;
        /// <summary>Усиление трека (ReplayGain), линейно.</summary>
        public float Gain { get; set; } = gain;
        public double Rate => Source.SampleRate;
        public int Channels => Source.Channels;
        public TimeSpan Duration => Source.LengthFrames > 0 ? TimeSpan.FromSeconds(Source.LengthFrames / Rate) : TimeSpan.Zero;
    }

    private readonly object _gate = new();
    private readonly bool _prefetch;
    private readonly ChainReader _reader;
    private Slot? _cur;          // звучит сейчас (позиция, перемотка)
    private Slot? _feeding;      // из него фильтр берёт кадры (после стыка — уже следующий, хотя ещё звучит хвост текущего)
    private Slot? _next;         // открыт заранее, ждёт своей очереди
    private long _trackOrigin;   // номер кадра фильтра, с которого начинается текущий трек
    private long? _pendingOrigin; // номер кадра, с которого зазвучит _feeding (если он уже не _cur)
    private long _nextFrameNumber; // номер следующего кадра, который получит фильтр
    private SincResampler? _resampler;
    private float[] _scratch = new float[4096 * 2];
    private DeckState _state = DeckState.Empty;
    private bool _wantPlaying;
    private long? _pendingSeekFrame;
    private float _fade;          // 0…1 — затухание паузы/перемотки
    private float _volume = 0.64f; // текущая (сглаженная) громкость
    private float _targetVolume = 0.64f;
    private float _balance;
    private double _positionSeconds;
    private bool _endRaised;

    /// <param name="prefetch">Читать файл заранее в своём потоке (так работает программа). false — для
    /// тестов: чтение прямо в <see cref="Render"/>, результат не зависит от скорости компьютера.</param>
    public Deck(bool prefetch = true)
    {
        _prefetch = prefetch;
        _reader = new ChainReader(this);
    }

    /// <summary>
    /// Трек доиграл до конца, а следующего нет. Вызывается сразу из звукового потока (после снятия
    /// блокировки): обработчик должен быть коротким — например, только передать событие окну.
    /// </summary>
    public event Action? Ended;

    /// <summary>Зазвучал трек, открытый заранее (<see cref="QueueNext"/>); аргумент — его метка. Из звукового потока.</summary>
    public event Action<object?>? TrackStarted;

    public DeckState State { get { lock (_gate) return _state; } }

    /// <summary>Дека играет и не уходит на паузу (во время затухания паузы State ещё Playing, а это — уже false).</summary>
    public bool WantsToPlay { get { lock (_gate) return _state == DeckState.Playing && _wantPlaying; } }

    /// <summary>
    /// Дека не звучит: не играет (пустая, на паузе, доиграла, подготовлена к вступлению) или затухание паузы закончилось.
    /// Аудит 08.12: подготовленная вторая дека (на паузе с громкостью 1) считалась звучащей — «Вперёд» всегда ждал 80 мс.
    /// </summary>
    public bool IsSilent { get { lock (_gate) return _state != DeckState.Playing || (!_wantPlaying && _fade <= 0f); } }
    public TimeSpan Duration { get { lock (_gate) return _cur?.Duration ?? TimeSpan.Zero; } }
    public object? CurrentTag { get { lock (_gate) return _cur?.Tag; } }

    private double _starvedMs;
    /// <summary>После загрузки или перемотки хоть что-то уже прозвучало.</summary>
    private bool _heard;

    /// <summary>Сколько тишины вышло из-за того, что файл не успел прочитаться (с прошлого вопроса), мс.</summary>
    public double TakeStarvedMs()
    {
        lock (_gate) { var ms = _starvedMs; _starvedMs = 0; return ms; }
    }
    public bool HasNext { get { lock (_gate) return _next != null || _pendingOrigin != null; } }

    public TimeSpan Position
    {
        get
        {
            lock (_gate)
            {
                if (_cur == null) return TimeSpan.Zero;
                if (_pendingSeekFrame is { } f) return TimeSpan.FromSeconds(f / _cur.Rate);
                return TimeSpan.FromSeconds(HeardSeconds);
            }
        }
    }

    private (long Ticks, double Heard, double Block, double Tempo) _liveAnchor;

    /// <summary>Задержка устройства вывода: буфер звуковой карты (выставляет <see cref="AudioOutput"/>).</summary>
    public static double OutputLatencySeconds { get; set; } = 0.03;

    /// <summary>
    /// Слышимое место — для курсора на волне каждый кадр (Mac 1.1.14, <c>livePosition</c> и <c>presentationLatency</c>):
    /// между вызовами звукового потока позиция идёт по часам, а не скачками по блоку; блок, только что отданный
    /// карте, прозвучит через задержку вывода — курсор и метки не опережают звук (особенно Bluetooth).
    /// </summary>
    public TimeSpan LivePosition
    {
        get
        {
            lock (_gate)
            {
                if (_cur == null) return TimeSpan.Zero;
                if (_pendingSeekFrame is { } f) return TimeSpan.FromSeconds(f / _cur.Rate);
                var (ticks, heard, block, tempo) = _liveAnchor;
                if (_state != DeckState.Playing || ticks == 0) return TimeSpan.FromSeconds(HeardSeconds);
                var behind = block + OutputLatencySeconds;
                var elapsed = Math.Min(System.Diagnostics.Stopwatch.GetElapsedTime(ticks).TotalSeconds, behind);
                return TimeSpan.FromSeconds(Math.Max(0, heard - (behind - elapsed) * tempo));
            }
        }
    }

    /// <summary>Громкость 0…1 по шкале ползунка; в звук идёт квадрат (как на Mac).</summary>
    public float Volume
    {
        get { lock (_gate) return MathF.Sqrt(_targetVolume); }
        set
        {
            var v = Math.Clamp(value, 0f, 1f);
            lock (_gate)
            {
                _targetVolume = v * v;
                if (_state != DeckState.Playing) _volume = _targetVolume * (_cur?.Gain ?? 1f); // сглаживание нужно только на ходу
            }
        }
    }

    /// <summary>Баланс −1 (только левый) … 0 … 1 (только правый).</summary>
    public float Balance
    {
        get { lock (_gate) return _balance; }
        set { lock (_gate) _balance = Math.Clamp(value, -1f, 1f); }
    }

    /// <summary>Ошибка чтения файла в фоне, если была.</summary>
    public Exception? SourceError { get { lock (_gate) return _feeding?.Source.Error; } }

    private IDeckSource Wrap(IFrameSource source) => source as IDeckSource ?? (_prefetch ? new PrefetchSource(source) : new DirectSource(source));

    /// <summary>Эквалайзер на выходе деки (настройки — <see cref="EqualizerProcessor.Apply"/>).</summary>
    public EqualizerProcessor Equalizer { get; } = new();

    /// <summary>Уровни выхода для индикатора: RMS и пик левого и правого канала последнего блока (1,0 — полная шкала).</summary>
    public (float RmsLeft, float RmsRight, float PeakLeft, float PeakRight) Levels =>
        (_levels[0], _levels[1], _levels[2], _levels[3]);

    private readonly float[] _levels = new float[4];

    private static float DbToGain(double db) => (float)Math.Pow(10, Math.Clamp(db, -24, 12) / 20);

    /// <param name="gainDb">Усиление трека, дБ (ReplayGain); меняется плавно, без щелчка.</param>
    /// <param name="reopen">Как открыть этот звук ещё раз (для дальних меток и петель); null — только из памяти.</param>
    public void Load(IFrameSource source, object? tag = null, double gainDb = 0, Func<IFrameSource>? reopen = null)
    {
        var slot = new Slot(Wrap(source), tag, DbToGain(gainDb), reopen);
        List<Slot?> old;
        lock (_gate)
        {
            old = [_cur, _feeding, _next];
            _cur = _feeding = slot;
            _next = null;
            _heard = false;
            _pendingOrigin = null;
            _resampler = new SincResampler(slot.Channels);
            ResetLoopState();
            _trackOrigin = 0;
            _nextFrameNumber = 0;
            _state = DeckState.Paused;
            _wantPlaying = false;
            _pendingSeekFrame = null;
            _positionSeconds = 0;
            _fade = 1f; // начало файла не затухает: трек начинается так, как записан
            _volume = _targetVolume * slot.Gain;
            _endRaised = false;
            _tempo = 1;
            _gliding = false;
            ResetStretch();
        }
        DisposeLater(old);
    }

    /// <summary>Сменить усиление звучащего трека (изменили настройки ReplayGain) — плавно.</summary>
    public void SetCurrentGain(double gainDb)
    {
        lock (_gate) if (_cur != null) _cur.Gain = DbToGain(gainDb);
    }

    /// <summary>Открыть следующий трек заранее: он зазвучит без паузы, когда кончится текущий.</summary>
    public void QueueNext(IFrameSource source, object? tag = null, double gainDb = 0, Func<IFrameSource>? reopen = null)
    {
        var slot = new Slot(Wrap(source), tag, DbToGain(gainDb), reopen);
        Slot? old;
        lock (_gate)
        {
            old = _next;
            _next = slot;
            if (_state == DeckState.Ended) _endRaised = false;
        }
        DisposeLater([old]);
    }

    /// <summary>Метка заранее открытого следующего трека (для проверок).</summary>
    internal object? NextTag { get { lock (_gate) return _next?.Tag; } }

    /// <summary>Убрать заранее открытый следующий трек (очередь поменялась).</summary>
    public void ClearNext()
    {
        List<Slot?> old = [];
        lock (_gate)
        {
            old.Add(_next);
            _next = null;
            // Стык уже пройден, но новый трек ещё не зазвучал — возвращаемся к текущему.
            if (_pendingOrigin != null) RevertPendingSwitch(keepAsNext: false, old);
        }
        DisposeLater(old);
    }

    public void Play()
    {
        lock (_gate)
        {
            if (_state == DeckState.Empty) return;
            if (_state == DeckState.Ended) { _pendingSeekFrame = 0; _endRaised = false; }
            if (_state == DeckState.Paused && _fade >= 1f && _positionSeconds > 0) _fade = 0f;
            _state = DeckState.Playing;
            _wantPlaying = true;
        }
    }

    /// <summary>Пауза с затуханием 30 мс.</summary>
    public void Pause()
    {
        lock (_gate) _wantPlaying = false;
    }

    public void Seek(TimeSpan position)
    {
        lock (_gate)
        {
            if (_cur == null) return;
            var frame = (long)Math.Round(Math.Max(0, position.TotalSeconds) * _cur.Rate);
            if (_cur.Source.LengthFrames > 0) frame = Math.Min(frame, _cur.Source.LengthFrames);
            _pendingSeekFrame = frame;
            // Перемотка снимает петлю и запланированный прыжок сразу (звук до затухания доигрывает по файлу).
            _loop = null;
            _loopPos = -1;
            _jump = null;
            _splice = null;
            if (_state == DeckState.Ended) { _state = DeckState.Paused; _endRaised = false; }
            if (_state != DeckState.Playing) ApplySeek();
        }
    }

    public void Unload() => Unload(wait: true);

    internal void Unload(bool wait)
    {
        List<Slot?> old;
        lock (_gate)
        {
            old = [_cur, _feeding, _next];
            _cur = _feeding = _next = null;
            _pendingOrigin = null;
            _resampler = null;
            ResetLoopState();
            _state = DeckState.Empty;
            _wantPlaying = false;
            _pendingSeekFrame = null;
            _positionSeconds = 0;
            _tempo = 1;
            _gliding = false;
            ResetStretch();
        }
        DisposeLater(old, wait);
    }

    /// <summary>
    /// Заполняет <paramref name="output"/> (перемежающиеся каналы вывода). Вызывается звуковым потоком;
    /// без выделения памяти в обычном режиме.
    /// </summary>
    public void Render(Span<float> output, int outChannels, int outRate)
    {
        output.Clear();
        var frames = output.Length / outChannels;
        lock (_gate)
        {
            try
            {
                AdvanceTempo(frames, outRate);
                var done = 0;
                if (_drain != null)
                {
                    // Растяжка закончилась (темп вернулся к 1): сначала то, что она уже взяла, — без шва.
                    var n = Math.Min(frames, (_drain.Length - _drainPos) / outChannels);
                    _drain.AsSpan(_drainPos, n * outChannels).CopyTo(output);
                    _drainPos += n * outChannels;
                    done = n;
                    if (_drainPos >= _drain.Length) _drain = null;
                }
                if (done < frames)
                {
                    var rest = output[(done * outChannels)..];
                    if (_stretcher != null) RenderStretched(rest, outChannels, outRate);
                    else RenderCore(rest, outChannels, outRate);
                }
                UpdateHeard(outRate, outChannels);
                _liveAnchor = (System.Diagnostics.Stopwatch.GetTimestamp(), HeardSeconds, frames / (double)outRate, _tempo);
            }
            finally
            {
                EnsureEffects(outChannels, outRate).Process(output, frames);
                Equalizer.Process(output, outChannels);
                MeasureLevels(output, outChannels);
            }
        }
    }

    // ── Темп и переход (автосведение) ─────────────────────────────────────────

    private double _tempo = 1;
    private bool _keepPitch = true;
    private double _glideFrom = 1, _glideTo = 1, _glideSeconds, _glideElapsed;
    private bool _gliding;
    private TimeStretcher? _stretcher;
    private float[]? _drain;
    private int _drainPos;
    private long _normalIndex;
    private readonly (double Index, double Start, double End, int Frames)[] _pulls = new (double, double, double, int)[64];
    private int _pullCount, _pullHead;
    private double _heardSeconds;
    private DeckEffects? _effects;
    private DeckLevels _effectsTarget = DeckLevels.Neutral;
    private double _echoBeat;
    private bool _effectsReset;

    /// <summary>Темп воспроизведения сейчас (1 — исходный).</summary>
    public double Tempo { get { lock (_gate) return _tempo; } }

    /// <summary>
    /// Темп (1,05 — на 5 % быстрее). <paramref name="keepPitch"/> — высота тона сохраняется (растяжка времени, как
    /// на Mac), иначе — как на виниле. Применяется со следующего блока звука.
    /// </summary>
    public void SetTempo(double rate, bool keepPitch = true)
    {
        lock (_gate)
        {
            _tempo = double.IsFinite(rate) && rate > 0 ? Math.Clamp(rate, 0.5, 2) : 1;
            _keepPitch = keepPitch;
            _gliding = false;
        }
    }

    /// <summary>Плавно (линейно) привести темп к <paramref name="target"/> за <paramref name="seconds"/> секунд звучания.</summary>
    public void GlideTempo(double target, double seconds)
    {
        lock (_gate)
        {
            if (seconds <= 0) { _tempo = target; _gliding = false; return; }
            _glideFrom = _tempo;
            _glideTo = target;
            _glideSeconds = seconds;
            _glideElapsed = 0;
            _gliding = true;
        }
    }

    public bool IsGliding { get { lock (_gate) return _gliding; } }

    /// <summary>Уровни перехода (громкость деки, «сухой» сигнал, срез баса, фильтр, эхо) к концу следующего блока.</summary>
    public DeckLevels MixLevels
    {
        get { lock (_gate) return _effectsTarget; }
        set { lock (_gate) { _effectsTarget = value; if (_effects != null) _effects.Target = value; } }
    }

    /// <summary>Сбросить эффекты перехода к уровням <paramref name="levels"/> (хвост эха и фильтров — тоже).</summary>
    public void ResetEffects(DeckLevels levels, double beatPeriod = 0)
    {
        lock (_gate)
        {
            _effectsTarget = levels;
            _echoBeat = beatPeriod;
            _effectsReset = true;
        }
    }

    private DeckEffects EnsureEffects(int channels, int rate)
    {
        if (_effects == null || _effectsChannels != channels || _effectsRate != rate)
        {
            _effects = new DeckEffects(channels, rate);
            _effectsChannels = channels;
            _effectsRate = rate;
            _effectsReset = true;
        }
        if (_effectsReset)
        {
            _effects.Reset(_effectsTarget);
            _effects.SetEcho(_echoBeat);
            _effectsReset = false;
        }
        _effects.Target = _effectsTarget;
        return _effects;
    }

    private int _effectsChannels, _effectsRate;

    /// <summary>Через сколько кадров вывода прозвучит место <paramref name="seconds"/> трека (с учётом темпа).</summary>
    public double FramesUntil(double seconds, int outRate)
    {
        lock (_gate) return (seconds - HeardSeconds) * outRate / Math.Max(_tempo, 0.01);
    }

    /// <summary>Встать на место трека на паузе так, чтобы старт был с полной громкости (вступление на долю — без затухания).</summary>
    public void Cue(TimeSpan position)
    {
        lock (_gate)
        {
            if (_cur == null) return;
            _state = DeckState.Paused;
            _wantPlaying = false;
            _endRaised = false;
            var frame = (long)Math.Round(Math.Max(0, position.TotalSeconds) * _cur.Rate);
            if (_cur.Source.LengthFrames > 0) frame = Math.Min(frame, _cur.Source.LengthFrames);
            _pendingSeekFrame = frame;
            ApplySeek();
            _fade = 1f;
            ResetStretch();
        }
    }

    /// <summary>Запуск сразу на полной громкости (после <see cref="Cue"/>).</summary>
    public void PlayNow()
    {
        lock (_gate)
        {
            if (_state == DeckState.Empty) return;
            _state = DeckState.Playing;
            _wantPlaying = true;
            _fade = 1f;
        }
    }

    /// <summary>Остановить сразу, без затухания (уходящая дека в конце перехода уже тихая).</summary>
    public void StopNow()
    {
        lock (_gate)
        {
            if (_state == DeckState.Empty) return;
            _state = DeckState.Paused;
            _wantPlaying = false;
        }
    }

    private double HeardSeconds => _stretcher != null || _drain != null ? _heardSeconds : _positionSeconds;

    private void ResetStretch()
    {
        _stretcher = null;
        _drain = null;
        _pullCount = 0;
        _normalIndex = 0;
        _heardSeconds = _positionSeconds;
    }

    private void AdvanceTempo(int frames, int outRate)
    {
        if (_gliding)
        {
            _glideElapsed += frames / (double)outRate;
            var t = Math.Min(1, _glideElapsed / _glideSeconds);
            _tempo = _glideFrom + (_glideTo - _glideFrom) * t;
            if (t >= 1) { _tempo = _glideTo; _gliding = false; }
        }
        var stretch = _keepPitch && Math.Abs(_tempo - 1) > 1e-6;
        if (stretch && _stretcher == null && _state == DeckState.Playing && _cur != null)
        {
            _stretcher = new TimeStretcher(2, outRate);
            _normalIndex = 0;
            _pullCount = 0;
        }
        if (_stretcher != null)
        {
            if (stretch) _stretcher.Rate = _tempo;
            else
            {
                // Темп вернулся к исходному: растяжка отдаёт взятое и выключается — дальше звук идёт напрямую.
                _drainPos = 0;
                var drained = _stretcher.Drain();
                _heardSeconds = MapHeard(_stretcher.Position);
                _drain = drained.Length > 0 ? drained : null;
                _stretcher = null;
            }
        }
    }

    private void RenderStretched(Span<float> output, int outChannels, int outRate)
    {
        if (_state != DeckState.Playing) return; // на паузе растяжка не тянет звук (иначе позиция уйдёт)
        var frames = output.Length / outChannels;
        if (outChannels != 2) { RenderCore(output, outChannels, outRate); return; }
        _stretcher!.Render(output, frames, (dst, n) =>
        {
            if (_state == DeckState.Ended) return 0;
            var start = _positionSeconds;
            if (_pullBuffer.Length < n * 2) _pullBuffer = new float[n * 2];
            var span = _pullBuffer.AsSpan(0, n * 2);
            span.Clear();
            RenderCore(span, 2, outRate);
            span.CopyTo(dst);
            var entry = (_normalIndex, start, _positionSeconds, n);
            _pulls[_pullHead] = entry;
            _pullHead = (_pullHead + 1) % _pulls.Length;
            _pullCount = Math.Min(_pullCount + 1, _pulls.Length);
            _normalIndex += n;
            return n;
        });
    }

    private float[] _pullBuffer = new float[4096];

    /// <summary>Место трека (секунды) для номера кадра обычной скорости, взятого растяжкой.</summary>
    private double MapHeard(double index)
    {
        for (var k = 0; k < _pullCount; k++)
        {
            var e = _pulls[(_pullHead - 1 - k + _pulls.Length * 2) % _pulls.Length];
            if (index >= e.Index)
            {
                var u = e.Frames > 0 ? Math.Clamp((index - e.Index) / e.Frames, 0, 1) : 0;
                return e.Start + (e.End - e.Start) * u;
            }
        }
        return _pullCount > 0 ? _pulls[(_pullHead - _pullCount + _pulls.Length) % _pulls.Length].Start : _positionSeconds;
    }

    private void UpdateHeard(int outRate, int outChannels)
    {
        if (_stretcher != null) _heardSeconds = MapHeard(_stretcher.Position);
        else if (_drain != null) _heardSeconds = _positionSeconds - (_drain.Length - _drainPos) / (double)outChannels / outRate;
    }

    private void MeasureLevels(ReadOnlySpan<float> output, int channels)
    {
        var frames = output.Length / channels;
        if (frames == 0) return;
        double sl = 0, sr = 0;
        float pl = 0, pr = 0;
        for (var i = 0; i < frames; i++)
        {
            var l = output[i * channels];
            var r = channels > 1 ? output[i * channels + 1] : l;
            sl += l * l;
            sr += r * r;
            pl = MathF.Max(pl, MathF.Abs(l));
            pr = MathF.Max(pr, MathF.Abs(r));
        }
        _levels[0] = (float)Math.Sqrt(sl / frames);
        _levels[1] = (float)Math.Sqrt(sr / frames);
        _levels[2] = pl;
        _levels[3] = pr;
    }

    private void RenderCore(Span<float> output, int outChannels, int outRate)
    {
        Action? ended = null;
        Action<object?>? started = null;
        object? startedTag = null;
        List<Slot?>? toDispose = null;
        lock (_gate)
        {
            if (_cur == null || _feeding == null || _resampler == null || _state is DeckState.Empty or DeckState.Ended) return;

            var frames = output.Length / outChannels;
            var fadeStep = (float)(1.0 / (FadeSeconds * outRate));
            var volK = (float)(1.0 - Math.Exp(-1.0 / (VolumeSmoothingSeconds * outRate)));
            var gainL = _balance > 0 ? 1 - _balance : 1f;
            var gainR = _balance < 0 ? 1 + _balance : 1f;
            var done = 0;
            var endRetry = false;
            while (done < frames)
            {
                // Дека затихла до нуля — выполняем то, ради чего затихала.
                if (_fade <= 0f)
                {
                    if (_pendingSeekFrame != null) ApplySeek();
                    if (!_wantPlaying) { _state = DeckState.Paused; break; }
                }
                if (_state != DeckState.Playing) break;

                var srcCh = _feeding.Channels;
                if (_scratch.Length < frames * srcCh) _scratch = new float[frames * srcCh];
                _resampler.Step = _feeding.Rate / outRate * (_keepPitch ? 1 : _tempo);

                var fadingOut = !_wantPlaying || _pendingSeekFrame != null;
                var chunk = frames - done;
                if (fadingOut) chunk = Math.Min(chunk, Math.Max(1, (int)MathF.Ceiling(_fade / fadeStep)));
                // Не переходим стык (момент, когда зазвучит следующий трек) внутри одного куска — чтобы
                // позиция и событие «зазвучал» были точными.
                var got = _resampler.Render(_scratch, chunk, _reader, _reader.FeedingEnded);
                for (var i = 0; i < got; i++)
                {
                    _fade = fadingOut ? MathF.Max(0f, _fade - fadeStep) : MathF.Min(1f, _fade + fadeStep);
                    _volume += (_targetVolume * _cur.Gain - _volume) * volK;
                    var g = _fade * _volume;
                    var o = (done + i) * outChannels;
                    var s = i * srcCh;
                    float l = _scratch[s], r = srcCh > 1 ? _scratch[s + 1] : l;
                    if (outChannels == 1) output[o] = (l * gainL + r * gainR) * 0.5f * g;
                    else { output[o] = l * g * gainL; output[o + 1] = r * g * gainR; }
                }
                done += got;
                if (got > 0) _heard = true;

                // Следующий трек зазвучал (стык пройден фильтром).
                if (_pendingOrigin is { } origin && _resampler.SourcePosition >= origin)
                {
                    (toDispose ??= []).Add(_cur);
                    _cur = _feeding;
                    _trackOrigin = origin;
                    _pendingOrigin = null;
                    ResetLoopState();
                    started = TrackStarted;
                    startedTag = _cur.Tag;
                }
                _positionSeconds = Math.Max(0, RealFrame(_resampler.SourcePosition) / _cur.Rate);

                if (_resampler.Drained)
                {
                    if (_next != null)
                    {
                        // Другая частота или каналы — без общего фильтра: следующий трек с начала, пауза — только хвост фильтра.
                        (toDispose ??= []).Add(_cur);
                        _cur = _feeding = _next;
                        _next = null;
                        _resampler = new SincResampler(_cur.Channels);
                        ResetLoopState();
                        _trackOrigin = 0;
                        _nextFrameNumber = 0;
                        _positionSeconds = 0;
                        started = TrackStarted;
                        startedTag = _cur.Tag;
                        continue;
                    }
                    _state = DeckState.Ended;
                    _wantPlaying = false;
                    if (!_endRaised) { _endRaised = true; ended = Ended; }
                    break;
                }
                if (got < chunk)
                {
                    // Источник как раз сейчас оказался дочитан — доигрываем хвост фильтра в этом же куске,
                    // а не вставляем тишину. Иначе данные ещё не готовы (сразу после перемотки) — тишина.
                    if (_reader.FeedingEnded && !_resampler.Drained && !endRetry) { endRetry = true; continue; }
                    // Трек уже звучал, а не начинается после загрузки или перемотки, — эту тишину слышно.
                    if (!fadingOut && _heard) _starvedMs += (frames - done) * 1000.0 / outRate;
                    if (!fadingOut || got == 0) break;
                }
            }
        }
        if (toDispose != null) DisposeLater(toDispose);
        try
        {
            started?.Invoke(startedTag);
            ended?.Invoke();
        }
        catch (Exception) { /* ошибка обработчика не должна останавливать звук */ }
    }

    private void ApplySeek()
    {
        if (_pendingSeekFrame is not { } frame || _cur == null || _resampler == null) return;
        _pendingSeekFrame = null;
        _heard = false;
        ResetLoopState();
        // Перемотка в последние доли секунды, когда стык уже пройден: следующий трек снова ждёт своей очереди.
        if (_pendingOrigin != null) RevertPendingSwitch(keepAsNext: true, null);
        _feeding = _cur;
        _cur.Source.Seek(frame);
        _resampler.Reset(frame);
        _trackOrigin = 0;
        _nextFrameNumber = frame;
        _positionSeconds = frame / _cur.Rate;
        _fade = 0f;
    }

    /// <summary>Стык пройден, но следующий трек ещё не зазвучал: вернуть фильтр к текущему.</summary>
    private void RevertPendingSwitch(bool keepAsNext, List<Slot?>? dispose)
    {
        if (_feeding == null || _cur == null || _feeding == _cur) { _pendingOrigin = null; return; }
        var switched = _feeding;
        _feeding = _cur;
        _pendingOrigin = null;
        if (keepAsNext)
        {
            switched.Source.Seek(0);
            if (_next == null) _next = switched; else dispose?.Add(switched);
        }
        else
        {
            dispose?.Add(switched);
        }
        // Текущий дочитан до конца — возвращаемся к месту, где были.
        var at = (long)Math.Round(Math.Max(0, _resampler!.SourcePosition - _trackOrigin));
        _cur.Source.Seek(at);
        _resampler.Reset(at);
        _trackOrigin = 0;
        _nextFrameNumber = at;
    }

    /// <summary>Закрытие источников — не в звуковом потоке (поток чтения заранее ждёт до секунды).</summary>
    private static void DisposeLater(IEnumerable<Slot?> slots, bool wait = false)
    {
        var list = slots.Where(s => s != null).Distinct().ToList();
        if (list.Count == 0) return;
        if (wait) { foreach (var s in list) s!.Source.Dispose(); return; }
        ThreadPool.QueueUserWorkItem(_ => { foreach (var s in list) s!.Source.Dispose(); });
    }

    public void Dispose() => Unload();

    /// <summary>Кадры для фильтра: из текущего источника, после его конца — сразу из следующего (если совместим).</summary>
    private sealed class ChainReader(Deck deck) : IFrameReader
    {
        private bool CanChain =>
            deck._next is { } next && deck._feeding is { } f && deck._pendingOrigin == null &&
            next.Rate == f.Rate && next.Channels == f.Channels;

        /// <summary>Источник кончился и продолжения без паузы нет — фильтру можно доигрывать хвост.</summary>
        public bool FeedingEnded => deck._feeding!.Source.EndOfStream && !CanChain;

        public int Read(Span<float> destination)
        {
            if (deck._feeding == deck._cur && deck._pendingOrigin == null)
            {
                var special = deck.ReadLooped(destination);
                if (special >= 0) return special;
            }
            var feeding = deck._feeding!;
            var n = feeding.Source.Read(destination);
            if (n > 0)
            {
                if (feeding == deck._cur && deck._pendingOrigin == null) deck.Record(destination[..(n * feeding.Channels)], deck.RealFrame(deck._nextFrameNumber));
                deck._nextFrameNumber += n;
                return n;
            }
            if (!feeding.Source.EndOfStream || !CanChain) return 0;
            deck._feeding = deck._next;
            deck._next = null;
            deck._pendingOrigin = deck._nextFrameNumber;
            n = deck._feeding!.Source.Read(destination);
            deck._nextFrameNumber += n;
            return n;
        }
    }
}

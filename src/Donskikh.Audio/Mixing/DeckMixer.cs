using Donskikh.Core.Mixing;

namespace Donskikh.Audio.Mixing;

/// <summary>
/// Две деки и переход между ними (автосведение) — как движок двух дек на Mac (<c>AudioEngine.startTransition</c>).
/// Новый трек вступает точно в тот кадр, когда уходящий доходит до <see cref="TransitionPlan.OutStart"/> (на Mac —
/// по часам с точностью ~10 мс, здесь — до отсчёта: обе деки считаются в одном звуковом блоке). Уровни ведутся
/// по кривым режима каждые 64 кадра (на Mac — каждые 10 мс). На выходе — ограничитель пиков: два трека на почти
/// полной громкости не перегружают звук.
/// </summary>
public sealed class DeckMixer
{
    private const int Step = 64;

    private readonly Deck[] _decks;
    private readonly object _gate = new();
    private int _active;
    private Transition? _transition;
    private float[] _incomingBuffer = new float[4096];
    private readonly PeakLimiter _limiter = new();
    private OutputFade? _outputFade;
    private readonly float[] _levels = new float[4];

    private sealed class Transition(TransitionPlan plan, Deck outgoing, Deck incoming, object? tag)
    {
        public TransitionPlan Plan { get; } = plan;
        public Deck Outgoing { get; } = outgoing;
        public Deck Incoming { get; } = incoming;
        public object? Tag { get; } = tag;
        public bool Started;
        public long Elapsed;
    }

    public DeckMixer(bool prefetch = true)
    {
        _decks = [new Deck(prefetch), new Deck(prefetch)];
    }

    public Deck Active { get { lock (_gate) return _decks[_active]; } }
    public Deck Standby { get { lock (_gate) return _decks[1 - _active]; } }
    public IReadOnlyList<Deck> Decks => _decks;

    /// <summary>Новый трек зазвучал (начало перехода); аргумент — его метка. Из звукового потока.</summary>
    public event Action<object?>? TransitionStarted;
    /// <summary>Переход закончен, деки поменялись ролями; аргумент — метка нового трека. Из звукового потока.</summary>
    public event Action<object?>? TransitionFinished;

    /// <summary>Переход подготовлен (новый трек ждёт своей доли) или идёт.</summary>
    public bool WantsToPlay
    {
        get
        {
            lock (_gate)
                return _decks[_active].WantsToPlay || (_transition is { Started: true } t && t.Incoming.WantsToPlay);
        }
    }

    public void SetPlaying(bool playing)
    {
        lock (_gate)
        {
            if (_transition is not { Started: true } t)
            {
                if (playing) _decks[_active].Play(); else _decks[_active].Pause();
                return;
            }

            foreach (var deck in _decks)
            {
                if (playing)
                {
                    if (deck.State is DeckState.Paused or DeckState.Playing) deck.Play();
                }
                else deck.Pause();
            }
        }
    }

    public bool HasTransition { get { lock (_gate) return _transition != null; } }

    /// <summary>Место и длительность нового трека, пока идёт переход; null — не идёт.</summary>
    public (TimeSpan Position, TimeSpan Duration)? IncomingPosition
    {
        get
        {
            Deck incoming;
            lock (_gate)
            {
                if (_transition is not { Started: true } t) return null;
                incoming = t.Incoming;
            }
            return (incoming.LivePosition, incoming.Duration);
        }
    }

    /// <summary>Прогресс идущего перехода 0…1; null — перехода нет или он ещё не начался.</summary>
    public double? TransitionProgress
    {
        get
        {
            lock (_gate)
            {
                if (_transition is not { Started: true } t) return null;
                return Math.Min(1, t.Elapsed / Math.Max(t.Plan.Duration * AudioOutput.SampleRate, 1));
            }
        }
    }

    /// <summary>
    /// Запланировать переход: новый трек уже загружен в <see cref="Standby"/> (<see cref="Deck.Load"/>), он вступит
    /// с места <see cref="TransitionPlan.InStart"/> в темпе <see cref="TransitionPlan.IncomingRate"/>.
    /// </summary>
    public void StartTransition(TransitionPlan plan, object? tag = null)
    {
        lock (_gate)
        {
            var outgoing = _decks[_active];
            var incoming = _decks[1 - _active];
            incoming.Cue(TimeSpan.FromSeconds(plan.InStart));
            incoming.SetTempo(plan.IncomingRate, keepPitch: true);
            incoming.ResetEffects(new DeckLevels { Volume = 0 }, plan.BeatPeriod);
            outgoing.ResetEffects(DeckLevels.Neutral, plan.BeatPeriod);
            outgoing.ClearNext();
            _transition = new Transition(plan, outgoing, incoming, tag);
        }
    }

    /// <summary>Отменить подготовленный или идущий переход: новый трек останавливается, старый звучит как прежде.</summary>
    public void CancelTransition()
    {
        lock (_gate)
        {
            if (_transition is not { } t) return;
            _transition = null;
            t.Incoming.Unload(wait: false);
            t.Outgoing.MixLevels = DeckLevels.Neutral;
        }
    }

    /// <summary>Закончить переход сразу (новый трек становится основным); не начатый — отменяется.</summary>
    public void FinishTransitionNow()
    {
        object? tag;
        Action<object?>? finished;
        lock (_gate)
        {
            if (_transition is not { } t) return;
            if (!t.Started)
            {
                CancelTransition();
                return;
            }
            tag = t.Tag;
            finished = Complete(t);
        }
        finished?.Invoke(tag);
    }

    /// <summary>
    /// Начать мягкое заглушение: все играющие деки встают на паузу с затуханием 30 мс (Mac 1.1.15: «Вперёд», стоп и
    /// перемотка во время сведения без щелчка). true — что-то играло; дождаться — <see cref="IsSilent"/>.
    /// </summary>
    public bool BeginFadeOut()
    {
        lock (_gate)
        {
            var any = _decks.Any(d => !d.IsSilent);
            foreach (var deck in _decks) deck.Pause();
            return any;
        }
    }

    // ── Фейд (кнопка «Фейд») ──────────────────────────────────────────────────

    /// <summary>Фейд дошёл до тишины. Из звукового потока.</summary>
    public event Action? FadeReached;

    /// <summary>Плавно заглушить всё звучащее за <paramref name="seconds"/>; деки играют дальше, пока их не остановят.</summary>
    public void StartFade(FadeKind kind, double seconds, double beatPeriod, int rate)
    {
        var fade = new OutputFade(kind, seconds, beatPeriod, channels: 2, rate); // память — вне звукового потока
        lock (_gate) _outputFade = fade;
    }

    /// <summary>Отменить фейд: уровни вернутся за 50 мс.</summary>
    public void ReleaseFade() { lock (_gate) _outputFade?.Release(); }

    /// <summary>Убрать фейд сразу — когда деки уже молчат.</summary>
    public void DropFade() { lock (_gate) _outputFade = null; }

    /// <summary>Прогресс фейда 0…1; null — не идёт (или отменён).</summary>
    public double? FadeProgress { get { lock (_gate) return _outputFade is { Releasing: false } f ? f.Progress : null; } }

    /// <summary>Все деки молчат (затухание закончилось).</summary>
    public bool IsSilent => _decks.All(d => d.IsSilent);

    public void Render(Span<float> output, int channels, int rate)
    {
        output.Clear();
        var frames = output.Length / channels;
        Action<object?>? started = null, finished = null;
        Action? faded = null;
        object? tag = null;
        lock (_gate)
        {
            var t = _transition;
            var done = 0;
            if (t != null && !t.Started)
            {
                // Сколько кадров до места вступления; уходящий кончился раньше — новый вступает сразу.
                // Пауза (в том числе её затухание) — переход не начинается: иначе новый трек вступал во время паузы
                // и играл вместе со старым (видео тестера 02.12: «два трека играет»).
                var until = t.Outgoing.WantsToPlay ? t.Outgoing.FramesUntil(t.Plan.OutStart, rate)
                    : t.Outgoing.State == DeckState.Ended ? 0 : double.PositiveInfinity;
                if (until >= frames)
                {
                    t.Outgoing.Render(output, channels, rate);
                    done = frames;
                }
                else
                {
                    var lead = Math.Max(0, (int)Math.Round(until));
                    if (lead > 0) t.Outgoing.Render(output[..(lead * channels)], channels, rate);
                    done = lead;
                    t.Started = true;
                    t.Incoming.PlayNow();
                    started = TransitionStarted;
                    tag = t.Tag;
                }
            }
            if (t is { Started: true })
            {
                var durationFrames = Math.Max(1, (long)Math.Round(t.Plan.Duration * rate));
                while (done < frames && _transition == t)
                {
                    // Пауза посреди сведения (обе деки затихли) — переход стоит, а не доходит до конца в тишине (аудит
                    // 08.12: после долгой паузы старого трека уже не было, новый — сразу громко и без кривой сведения).
                    // Только настоящая пауза (дека на паузе, а не доиграла и не пустая) — иначе переход встал бы навсегда.
                    if (t.Outgoing.IsSilent && t.Incoming.IsSilent
                        && (t.Outgoing.State == DeckState.Paused || t.Incoming.State == DeckState.Paused)) break;
                    var n = Math.Min(Step, frames - done);
                    var progress = Math.Min(1, (t.Elapsed + n) / (double)durationFrames);
                    var (o, i) = PlanCurves.Levels(t.Plan, progress);
                    t.Outgoing.MixLevels = o;
                    t.Incoming.MixLevels = i;
                    var slice = output.Slice(done * channels, n * channels);
                    t.Outgoing.Render(slice, channels, rate);
                    if (_incomingBuffer.Length < n * channels) _incomingBuffer = new float[n * channels];
                    var inc = _incomingBuffer.AsSpan(0, n * channels);
                    t.Incoming.Render(inc, channels, rate);
                    for (var k = 0; k < slice.Length; k++) slice[k] += inc[k];
                    t.Elapsed += n;
                    done += n;
                    if (t.Elapsed >= durationFrames)
                    {
                        finished = Complete(t);
                        tag = t.Tag;
                    }
                }
            }
            if (done < frames) _decks[_active].Render(output[(done * channels)..], channels, rate);
            // На паузе фейд стоит: продолжить — значит услышать трек, а не тишину.
            if (_outputFade is { } fade && !IsSilent)
            {
                if (fade.Process(output, channels)) faded = FadeReached;
                if (fade.Released) _outputFade = null;
            }
            _limiter.Process(output, channels, rate);
            MeasureLevels(output, channels);
        }
        try
        {
            started?.Invoke(tag);
            finished?.Invoke(tag);
            faded?.Invoke();
        }
        catch (Exception) { /* обработчик не должен останавливать звук */ }
    }

    /// <summary>Деки меняются ролями; чтение с уходящей прекращается, ресурсы освобождаются в фоне.</summary>
    private Action<object?>? Complete(Transition t)
    {
        t.Incoming.MixLevels = DeckLevels.Neutral;
        t.Outgoing.Unload(wait: false);
        t.Outgoing.MixLevels = DeckLevels.Neutral;
        _active = Array.IndexOf(_decks, t.Incoming);
        _transition = null;
        return TransitionFinished;
    }

    /// <summary>Уровни выхода (после ограничителя) для индикатора.</summary>
    public (float RmsLeft, float RmsRight, float PeakLeft, float PeakRight) Levels => (_levels[0], _levels[1], _levels[2], _levels[3]);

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
}

/// <summary>
/// Ограничитель пиков на выходе (как AUPeakLimiter на Mac): упреждение 2 мс, отпускание 50 мс, предел 0 дБFS.
/// Сигнал ниже предела проходит без изменений (только постоянная задержка 2 мс).
/// </summary>
public sealed class PeakLimiter
{
    private float[] _delay = [];
    private int _pos;
    private int _lookahead;
    private int _channels;
    private float _gain = 1;
    private const float Ceiling = 0.999f;

    public void Process(Span<float> buffer, int channels, int rate)
    {
        if (_channels != channels || _lookahead == 0)
        {
            _channels = channels;
            _lookahead = Math.Max(1, rate / 500);
            _delay = new float[_lookahead * channels];
            _pos = 0;
            _gain = 1;
        }
        var release = (float)(1 - Math.Exp(-1.0 / (0.050 * rate)));
        var frames = buffer.Length / channels;
        var window = _lookahead;
        // Обычный случай — ни одного пика выше предела: только задержка, звук бит в бит.
        var loud = false;
        foreach (var x in buffer) if (MathF.Abs(x) > Ceiling) { loud = true; break; }
        if (!loud && _gain == 1 && !_delayLoud)
        {
            for (var i = 0; i < frames; i++)
            {
                for (var c = 0; c < channels; c++)
                {
                    var k = _pos * channels + c;
                    (buffer[i * channels + c], _delay[k]) = (_delay[k], buffer[i * channels + c]);
                }
                _pos = (_pos + 1) % window;
            }
            return;
        }
        for (var i = 0; i < frames; i++)
        {
            // Пик ближайших 2 мс (вход опережает выход на упреждение): усиление успевает опуститься до удара.
            var peak = 0f;
            for (var c = 0; c < channels; c++) peak = MathF.Max(peak, MathF.Abs(buffer[i * channels + c]));
            for (var k = 0; k < window; k++)
                for (var c = 0; c < channels; c++) peak = MathF.Max(peak, MathF.Abs(_delay[k * channels + c]));
            var need = peak > Ceiling ? Ceiling / peak : 1f;
            _gain = need < _gain ? need : _gain + (1 - _gain) * release;
            if (_gain > 0.99999f && need >= 1) _gain = 1;
            for (var c = 0; c < channels; c++)
            {
                var k = _pos * channels + c;
                var delayed = _delay[k];
                _delay[k] = buffer[i * channels + c];
                buffer[i * channels + c] = _gain == 1 ? delayed : delayed * _gain;
            }
            _pos = (_pos + 1) % window;
        }
        _delayLoud = false;
        foreach (var x in _delay) if (MathF.Abs(x) > Ceiling) { _delayLoud = true; break; }
    }

    private bool _delayLoud;
}

using Avalonia.Threading;
using Donskikh.Audio;
using Donskikh.Core;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Состояние автосведения для интерфейса (как <c>MixState</c> на Mac).</summary>
public abstract record MixState
{
    public sealed record Idle : MixState;
    /// <summary>Следующий трек подготовлен, переход начнётся через <paramref name="SecondsLeft"/>.</summary>
    public sealed record Prepared(string Next, AutomixMode Mode, double SecondsLeft) : MixState;
    /// <summary>Идёт переход.</summary>
    public sealed record Mixing(string Next, AutomixMode Mode, double Progress) : MixState;
}

/// <summary>
/// Автосведение — перенос логики <c>PlaybackManager</c> Mac 1.1.4: за 6 секунд до начала перехода следующий трек
/// открывается во второй деке и вступает по плану; ручное переключение — тоже переходом (с ближайшей доли или такта);
/// после перехода темп плавно возвращается за 8 тактов; громкость треков выравнивается по анализу.
/// </summary>
public sealed partial class PlayerController
{
    private const string KeyAutomix = "win.automix", KeyTrustTagTempo = "win.trustTagTempo";
    /// <summary>Ключ как на Mac (<c>library.neuralBeatGrid</c>): медиатека, перенесённая с Mac, приносит выбор с собой.</summary>
    internal const string KeyNeuralBeatGrid = "library.neuralBeatGrid";
    /// <summary>За сколько секунд до начала перехода готовить следующий трек (как на Mac).</summary>
    public const double MixPreparationLead = 6;
    /// <summary>Громкость, к которой выравниваются треки при автосведении, dBFS RMS (как на Mac).</summary>
    public const double LoudnessTarget = -11;

    private sealed record PreparedMix(int Index, Track Track, TransitionPlan Plan, bool IsManual, long OutgoingId);

    private readonly DispatcherTimer _mixTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private AutomixSettings _automix = new();
    private PreparedMix? _prepared;
    private bool _preparingMix;
    private int _mixRequest;
    private (Track Track, long OutgoingId)? _manualAfterTransition;
    private long? _mixFailedFor;
    private bool _trustTagTempo;
    private const string KeyTrackMixModes = "win.trackMixModes";
    private Dictionary<long, AutomixMode> _trackMixModes = [];

    internal AutomixMode? TrackMixMode(long trackId) =>
        _trackMixModes.TryGetValue(trackId, out var mode) ? mode : null;

    internal void SetTrackMixMode(long trackId, AutomixMode? mode)
    {
        if (mode is { } value) _trackMixModes[trackId] = value;
        else _trackMixModes.Remove(trackId);
        Persist(KeyTrackMixModes, System.Text.Json.JsonSerializer.Serialize(_trackMixModes));
        if (_service.TransitionProgress == null) CancelPreparedMix();
    }

    private AutomixSettings SettingsForIncoming(Track track) =>
        TrackMixMode(track.Id) is { } mode ? _automix with { Mode = mode } : _automix;

    public MixState MixState { get; private set; } = new MixState.Idle();
    /// <summary>Почему выбранный режим заменён кроссфейдом (подсказка).</summary>
    public string? MixNote { get; private set; }
    /// <summary>Состояние автосведения изменилось (часто — для кнопки и строки прогресса).</summary>
    public event Action? MixChanged;

    public AutomixSettings Automix
    {
        get => _automix;
        set
        {
            if (value == _automix) return;
            var wasEnabled = _automix.IsEnabled;
            _automix = value;
            Persist(KeyAutomix, value.ToJson());
            // Подготовленный по старым настройкам переход больше не годится.
            if (_service.TransitionProgress == null) CancelPreparedMix();
            if (CurrentTrack is { } t && _service.IsLoaded) _service.SetCurrentGain(GainFor(t));
            if (wasEnabled != value.IsEnabled) PrepareNext();
            Changed?.Invoke();
            MixChanged?.Invoke();
        }
    }

    /// <summary>«Доверять темпу из тегов (Serato, Mixed In Key)».</summary>
    public bool TrustTagTempo
    {
        get => _trustTagTempo;
        set
        {
            _trustTagTempo = value;
            TagTempoPolicy.TrustTags = value;
            Persist(KeyTrustTagTempo, value ? "1" : "0");
        }
    }

    /// <summary>
    /// «Сетка долей нейросетью» (Mac 1.1.14): доли и первые доли такта находит Beat This!. По умолчанию включено;
    /// действует на новые анализы.
    /// </summary>
    public bool NeuralBeatGrid
    {
        get => Donskikh.Audio.Analysis.AudioAnalyzer.UseBeatThis;
        set
        {
            Donskikh.Audio.Analysis.AudioAnalyzer.UseBeatThis = value;
            Persist(KeyNeuralBeatGrid, value ? "1" : "0");
        }
    }

    private void SetupAutomix()
    {
        _service.TransitionStarted += (_, tag) => Dispatcher.UIThread.Post(() => OnTransitionStarted(tag));
        _service.TransitionFinished += (_, tag) => Dispatcher.UIThread.Post(() => OnTransitionFinished(tag));
        _mixTimer.Tick += (_, _) => { UpdateAutomix(); TickSession(); };
        _mixTimer.Start();
    }

    private void LoadAutomixSettings(string? automix, string? trust, string? trackMixModes, string? neuralGrid = null)
    {
        Donskikh.Audio.Analysis.AudioAnalyzer.UseBeatThis = neuralGrid != "0";
        _automix = AutomixSettings.FromJson(automix);
        try
        {
            _trackMixModes = System.Text.Json.JsonSerializer.Deserialize<Dictionary<long, AutomixMode>>(trackMixModes ?? "{}") ?? [];
        }
        catch (System.Text.Json.JsonException) { _trackMixModes = []; }
        _trustTagTempo = trust == "1";
        TagTempoPolicy.TrustTags = _trustTagTempo;
    }

    /// <summary>Выравнивание громкости автосведения (дБ), если ReplayGain не задал своё (как <c>trackGain</c> на Mac).</summary>
    private double AutomixGain(Track t)
    {
        if (!_automix.IsEnabled || !_automix.MatchLoudness || t.Analysis is not { Loudness: < 0 } a) return 0;
        return Math.Clamp(LoudnessTarget - a.Loudness, -9, 6);
    }

    /// <summary>Начало звучания трека в файле деки относительно трека (пользовательская граница; дека её уже отрезала).</summary>
    private static double DeckOffset(Track t) => EffectiveStart(t) ?? 0;

    /// <summary>Трек, который сейчас звучит в деке (а не выбранный в очереди).</summary>
    private long? LoadedTrackId => _service.CurrentTag is (int, long id) ? id : null;

    internal Track? LoadedTrack => LoadedTrackId is { } id ? _queue.Tracks.FirstOrDefault(t => t.Id == id) ?? (_loadedTrack?.Id == id ? _loadedTrack : null) : null;
    private Track? _loadedTrack;

    /// <summary>Время трека (секунды от начала трека, как в анализе).</summary>
    private double TrackTime(Track t) => _service.Position.TotalSeconds + DeckOffset(t);

    private void SetMixState(MixState state)
    {
        if (state == MixState) return;
        MixState = state;
        MixChanged?.Invoke();
    }

    internal bool HasPreparedMix => _prepared != null; // для проверок

    /// <summary>Каждые 100 мс: готовит переход и обновляет состояние (как <c>updateAutomix</c> на Mac).</summary>
    internal void UpdateAutomix()
    {
        if (_service.TransitionProgress is { } progress && _prepared != null)
        {
            SetMixState(new MixState.Mixing(_prepared.Track.Title, _prepared.Plan.Mode, progress));
            return;
        }
        // Переход доиграл, а сообщение о конце ещё в очереди окна (OnTransitionFinished). Отменить его здесь — потерять вид
        // перехода и возврат темпа: новый трек так и играл бы чужим темпом (прогон на Windows 25.12).
        if (_prepared is { } done && !_service.HasTransition && Equals(_service.CurrentTag, Tag(done.Index, done.Track))) return;
        // Петля: трек не доходит до конца — переход не готовится, подготовленный отменяется (как на Mac).
        if (_service.LoopRange != null && _service.TransitionProgress == null)
        {
            if (_prepared is not { IsManual: true } && (_preparingMix || _prepared != null || _service.HasTransition)) CancelPreparedMix();
            return;
        }
        if (!_automix.IsEnabled || StopsAtTrackEnd || !IsPlaying || IsFading || LoadedTrack is not { } current)
        {
            if (_service.TransitionProgress == null) SetMixState(new MixState.Idle());
            return;
        }
        if (_prepared is { } prepared)
        {
            if (prepared.IsManual)
            {
                // Переход по кнопке ждёт ближайшей доли: проверяем только, что трек на месте.
                if (prepared.Index >= _queue.Tracks.Count || _queue.Tracks[prepared.Index].Id != prepared.Track.Id) CancelPreparedMix();
                return;
            }
            // Очередь изменилась (правка, перемешивание, повтор) — подготовленный переход устарел.
            var stillNext = _service.HasTransition && NextTrackId == prepared.Track.Id;
            if (!stillNext)
            {
                AppLog.Info("Подготовленный переход устарел — отменён");
                CancelPreparedMix();
                return;
            }
            var left = Math.Max(prepared.Plan.OutStart - TrackTime(current), 0) / Math.Max(_service.ActiveTempo, 0.01);
            SetMixState(new MixState.Prepared(prepared.Track.Title, prepared.Plan.Mode, left));
            return;
        }
        if (_preparingMix || _mixFailedFor == current.Id || _queue.PeekNextIndex() is not { } nextIndex || nextIndex >= _queue.Tracks.Count) return;
        // Строение треков (такты, фразы, вступление) у проанализированных раньше считается здесь, в фоне (Mac 1.1.5).
        EnsureStructure(current);
        EnsureStructure(_queue.Tracks[nextIndex]);
        var next = WithStructure(_queue.Tracks[nextIndex]);
        var now = TrackTime(current);
        var plan = TransitionPlanner.Plan(WithStructure(current), next, SettingsForIncoming(next), _service.ActiveTempo, current.Duration);
        var lead = (plan.OutStart - now) / Math.Max(_service.ActiveTempo, 0.01);
        if (lead > MixPreparationLead) return;
        // Пользователь перемотал за точку перехода — начинаем сразу, укоротив переход до оставшегося
        // (в реальных секундах с темпом уходящего и не позже конца его звучания).
        if (lead < 0.3)
        {
            var rate = Math.Max(_service.ActiveTempo, 0.01);
            var end = Math.Min(current.PlayEnd ?? current.Duration, current.Duration);
            var outStart = Math.Min(now + 0.3 * rate, Math.Max(end - 0.06 * rate, now));
            plan = plan with { OutStart = outStart, Duration = Math.Max(0.06, Math.Min(plan.Duration, (end - outStart) / rate)) };
        }
        PrepareMix(nextIndex, next, plan, current.Id, isManual: false);
    }

    /// <summary>
    /// Ручное переключение при включённом автосведении: переход начинается сразу (с ближайшей доли или такта).
    /// false — переход невозможен (выключено, пауза, идёт другой переход, тот же трек) — переключит вызывающий.
    /// </summary>
    private bool MixManually(int index)
    {
        if (!_automix.IsEnabled || !IsPlaying || IsFading || LoadedTrack is not { } outgoing
            || index < 0 || index >= _queue.Tracks.Count) return false;
        var incoming = WithStructure(_queue.Tracks[index]);
        if (incoming.IsMissing) return false;
        if (_service.TransitionProgress != null)
        {
            // Две деки уже заняты. Переходим к последнему запросу сразу после текущего сведения.
            _manualAfterTransition = (incoming, outgoing.Id);
            return true;
        }
        if (incoming.Id == outgoing.Id) return false;
        CancelPreparedMix();
        _service.ReleaseLoop();
        var withStructure = WithStructure(outgoing);
        var settings = SettingsForIncoming(incoming);
        var planned = TransitionPlanner.Plan(withStructure, incoming, settings, _service.ActiveTempo, outgoing.Duration);
        var plan = TransitionPlanner.Manual(planned, withStructure, TrackTime(outgoing), outgoing.Duration, _service.ActiveTempo, incoming, settings);
        _mixFailedFor = null;
        PrepareMix(index, incoming, plan, outgoing.Id, isManual: true);
        return true;
    }

    private static string Clock(double seconds) => double.IsFinite(seconds) && seconds >= 0 ? $"{(int)seconds / 60}:{(int)seconds % 60:00}" : "?";

    private async void PrepareMix(int index, Track track, TransitionPlan plan, long outgoingId, bool isManual)
    {
        _preparingMix = true;
        var request = ++_mixRequest;
        var outgoing = LoadedTrack;
        var gain = GainFor(track);
        var (start, end) = Segment(track);
        // План — во времени треков; дека отрезала пользовательское начало — переводим в её время.
        var deckPlan = plan with
        {
            OutStart = plan.OutStart - (outgoing != null ? DeckOffset(outgoing) : 0),
            InStart = Math.Max(0, plan.InStart - DeckOffset(track)),
        };
        var tag = Tag(index, track);
        IFrameSource? source = null;
        try
        {
            if (track.IsMissing || !File.Exists(track.AudioPath)) throw new FileNotFoundException(L.T("Файл не найден"), track.AudioPath);
            IFrameSource Open() => AudioDecoding.Open(track.AudioPath, start, end);
            source = await Task.Run(Open);
            if (request != _mixRequest || !_automix.IsEnabled || LoadedTrackId != outgoingId) return;
            if (index >= _queue.Tracks.Count || _queue.Tracks[index].Id != track.Id) return;

            _prepared = new PreparedMix(index, track, plan, isManual, outgoingId);
            _service.PrepareTransition(source, Open, deckPlan, tag, gain);
            source = null;
            PrepareWaveform(track);
            MixNote = plan.FallbackReason;
            if (isManual && plan.FallbackReason is { } why) Message?.Invoke(why); // почему переход не такой, как в прошлый раз
            AppLog.Info($"Переход подготовлен: {plan.Mode.RawValue()}{(plan.Anchor.Length > 0 ? $" ({plan.Anchor})" : "")} через {Math.Max(0, deckPlan.OutStart - _service.Position.TotalSeconds):0.0} с" +
                        string.Format(System.Globalization.CultureInfo.InvariantCulture, ", темп нового ×{0:0.000}", plan.IncomingRate) +
                        $", уход с {Clock(plan.OutStart)} из {Clock(_service.Duration.TotalSeconds)}, длина {plan.Duration:0.0} с, вход с {Clock(plan.InStart)}" +
                        (plan.FallbackReason is { } reason ? $" ({reason})" : ""));
            MixChanged?.Invoke();
        }
        catch (Exception ex)
        {
            if (request != _mixRequest) return;
            CancelPreparedMix();
            _mixFailedFor = outgoingId;
            AppLog.Error($"Переход не подготовлен ({track.FilePath})", ex);
            if (isManual && index < _queue.Tracks.Count && _queue.Tracks[index].Id == track.Id)
                PlayIndex(index, +1);
        }
        finally
        {
            source?.Dispose();
            if (request == _mixRequest) _preparingMix = false;
        }
    }

    private void OnTransitionStarted(object? tag)
    {
        if (_prepared is { } p && Equals(tag, Tag(p.Index, p.Track))) SetMixState(new MixState.Mixing(p.Track.Title, p.Plan.Mode, 0));
    }

    private void OnTransitionFinished(object? tag)
    {
        if (!Equals(_service.CurrentTag, tag) || tag is not (int index, long id)) return;
        var prepared = _prepared;
        var manual = _manualAfterTransition;
        _manualAfterTransition = null;
        _prepared = null;
        SetMixState(new MixState.Idle());
        var track = prepared?.Track ?? _queue.Tracks.FirstOrDefault(t => t.Id == id);
        if (track == null) return;
        var mode = prepared?.Plan.Mode.RawValue() ?? "crossfade";
        var origin = prepared?.IsManual == true ? "manual" : "automix";
        AppLog.Info($"Переход выполнен: {mode} → трек #{id}");
        var from = prepared?.OutgoingId;
        _ = _library?.Run(r => r.RecordTransition(from, id, mode));
        // Пока шёл переход, очередь могли изменить: ищем зазвучавший трек по id; убрали — возвращаем сразу после текущего.
        var resolved = index < _queue.Tracks.Count && _queue.Tracks[index].Id == id ? index : _queue.Tracks.ToList().FindIndex(t => t.Id == id);
        if (resolved < 0)
        {
            _queue.PlayNext([track], byHand: false);
            resolved = _queue.Tracks.ToList().FindIndex(t => t.Id == id);
        }
        if (resolved >= 0) _queue.MoveTo(resolved);
        _loadedTrack = track;
        _mixFailedFor = null;
        if (_automix.GlideTempoBack && prepared is { Plan.IncomingRate: var rate } && Math.Abs(rate - 1) > 1e-6 && track.MixTempo is > 0 and var bpm)
        {
            // Возврат к исходному темпу за 8 тактов — плавно, на слух почти незаметно.
            _service.GlideTempoToNormal(32 * 60 / bpm);
        }
        BeginSession(track, origin, mode);
        ReloadCues();
        LoadWaveform(track);
        PrepareNext();
        Changed?.Invoke();
        SaveSnapshot();

        if (manual is { } pending && prepared?.OutgoingId == pending.OutgoingId && pending.Track.Id != id && IsPlaying)
        {
            var next = _queue.Tracks.ToList().FindIndex(t => t.Id == pending.Track.Id);
            if (next >= 0) PlayQueueIndex(next);
        }
    }

    private void CancelPreparedMix()
    {
        _mixRequest++;
        _preparingMix = false;
        _manualAfterTransition = null;
        if (_prepared == null && !_service.HasTransition) return;
        _service.CancelTransition();
        _prepared = null;
        SetMixState(new MixState.Idle());
    }

    /// <summary>Перемотка или другой трек: подготовленный переход отменяется, идущий — заканчивается сразу.</summary>
    private void SettleTransition()
    {
        if (_service.TransitionProgress != null) _service.FinishTransitionNow();
        else CancelPreparedMix();
    }
}

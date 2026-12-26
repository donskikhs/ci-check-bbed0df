using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.DJ;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Hot cue, сохранённые петли, петли и прыжки по долям — перенос раздела «Hot cue и петли» <c>PlaybackManager</c>
/// (Mac 1.1.4). Время меток — секунды от начала трека (как в анализе и на Mac); дека Windows отрезала
/// пользовательское начало трека, поэтому при переходе к деке время сдвигается на <see cref="DeckOffset"/>.
/// </summary>
public sealed partial class PlayerController
{
    private const string KeyQuantize = "win.quantizeCues", KeyWriteCues = "win.writeCuesToTags";

    private List<CuePoint> _cues = [];
    private (double Start, double End)? _lastLoop;
    /// <summary>Запись меток трека в теги файла, которая ещё не закончена (или не удалась): <c>Saved</c> — правки в медиатеке.</summary>
    private sealed record TagWrite(Track Track, Task Saved, CancellationTokenSource Cts);
    private readonly Dictionary<long, TagWrite> _tagWrites = [];

    /// <summary>Есть метки, которые ещё ждут записи в файл.</summary>
    internal bool HasPendingTagWrites => _tagWrites.Count > 0;
    private readonly CancellationTokenSource _resumeTagWrites = new();

    /// <summary>Метки звучащего трека (по видам и ячейкам).</summary>
    public IReadOnlyList<CuePoint> Cues => _cues;
    /// <summary>Отмеченное начало петли («Нач.»), секунды трека.</summary>
    public double? LoopIn { get; private set; }
    /// <summary>Метки или петля изменились (панель меток, подсветка контроллера).</summary>
    public event Action? CuesChanged;

    /// <summary>Привязывать hot cue к ближайшей доле сетки (как Quantize в DJ-программах; по умолчанию включено).</summary>
    public bool QuantizeCues { get; private set; } = true;
    /// <summary>Сразу записывать метки в теги файла (Serato, MP3/FLAC); у новых пользователей выключено, как на Mac 1.1.1.</summary>
    public bool WriteCuesToTags { get; private set; }

    public void SetQuantizeCues(bool value)
    {
        QuantizeCues = value;
        Persist(KeyQuantize, value ? "1" : "0");
        CuesChanged?.Invoke();
    }

    public void SetWriteCuesToTags(bool value)
    {
        WriteCuesToTags = value;
        Persist(KeyWriteCues, value ? "1" : "0");
    }

    private void LoadCueSettings(string? quantize, string? write)
    {
        QuantizeCues = quantize != "0";
        WriteCuesToTags = write == "1";
    }

    /// <summary>Идущая петля (секунды трека) или null.</summary>
    public (double Start, double End)? ActiveLoop =>
        _service.LoopRange is { } r && LoadedTrack is { } t ? (r.Start + DeckOffset(t), r.End + DeckOffset(t)) : null;

    /// <summary>Место времени трека на волне звучащей деки (0…1); null — нет трека или вне деки.</summary>
    /// <summary>Время трека для места на волне (0–1) — обратное к <see cref="WaveFraction"/>.</summary>
    internal double? TrackTimeAt(double fraction)
    {
        var duration = _service.Duration.TotalSeconds;
        if (LoadedTrack is not { } t || duration <= 0) return null;
        return DeckOffset(t) + Math.Clamp(fraction, 0, 1) * duration;
    }

    /// <summary>Перейти к метке ячейки и играть (если метка есть).</summary>
    public void JumpToHotCue(int slot)
    {
        using var uiStep = UiSteps.Enter("Переход к метке");
        if (Cue(CueKind.Hot, slot) is { } cue) JumpTo(cue.Start);
    }

    internal double? WaveFraction(double trackTime)
    {
        var duration = _service.Duration.TotalSeconds;
        if (LoadedTrack is not { } t || duration <= 0) return null;
        var f = (trackTime - DeckOffset(t)) / duration;
        return f is >= 0 and <= 1 ? f : null;
    }

    public CuePoint? Cue(CueKind kind, int slot) => _cues.FirstOrDefault(c => c.Kind == kind && c.Slot == slot);

    private double CurrentTrackTime => LoadedTrack is { } t ? TrackTime(t) : 0;
    /// <summary>Место, которое слышно сейчас: метку ставят на слух, а в карте ещё до 0,1 с непрозвучавшего.</summary>
    private double HeardTrackTime
    {
        get
        {
            if (LoadedTrack is not { } t) return 0;
            var heard = _service.LivePosition.TotalSeconds + DeckOffset(t);
            // Петля только что вернулась в начало: слышен ещё её конец.
            return ActiveLoop is { } loop && heard < loop.Start && CurrentTrackTime >= loop.Start ? heard + loop.End - loop.Start : heard;
        }
    }

    private double TrackDuration => LoadedTrack is { } t ? Math.Max(t.Duration, _service.Duration.TotalSeconds + DeckOffset(t)) : 0;

    /// <summary>Перечитать метки звучащего трека; метки, которые Serato уже записал в файл, занимают свободные ячейки.</summary>
    private void ReloadCues()
    {
        var track = LoadedTrack;
        _cues = [];
        _dispute = null;
        _lastLoop = null;
        LoopIn = null;
        CuesChanged?.Invoke();
        if (track == null || _library == null) return;
        var library = _library;
        _ = Task.Run(async () =>
        {
            try
            {
                // Файл занят другой программой — метки из медиатеки показываются всё равно.
                CueDispute? dispute = null;
                try { dispute = (await SeratoCueSync.ImportAsync(library, track))?.Dispute; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn($"Метки Serato не прочитаны ({track.FilePath}): {ex.Message}"); }
                var cues = await library.Run(r => r.Cues(track.Id));
                Dispatcher.UIThread.Post(() =>
                {
                    if (LoadedTrack?.Id != track.Id) return;
                    _cues = cues.ToList();
                    _dispute = dispute == null ? null : (track.Id, dispute);
                    PrepareCueJumps(track);
                    CuesChanged?.Invoke();
                });
            }
            catch (Exception ex) { AppLog.Warn($"Метки не прочитаны ({track.FilePath}): {ex.Message}"); }
        });
    }

    /// <summary>Звук с мест hot cue — заранее, чтобы переход к ним был мгновенным даже далеко от текущего места.</summary>
    private void PrepareCueJumps(Track track)
    {
        var offset = DeckOffset(track);
        var points = _cues.Where(c => c.Kind == CueKind.Hot).Select(c => c.Start - offset).Where(s => s >= 0).ToList();
        _service.PrepareJumps(_service.CurrentTag, points);
    }

    /// <summary>Кнопка hot cue: пустая ячейка — поставить метку здесь; занятая — перейти к метке и играть.</summary>
    public void TriggerHotCue(int slot)
    {
        using var uiStep = UiSteps.Enter("Метка");
        if (Cue(CueKind.Hot, slot) is { } cue) JumpTo(cue.Start);
        else SetHotCue(slot);
    }

    /// <summary>Поставить (переставить) hot cue в ячейку на текущее место; с привязкой к доле сетки.</summary>
    public void SetHotCue(int slot, double? time = null)
    {
        if (LoadedTrack is not { } track || slot is < 0 or >= CuePoint.SlotCount) return;
        var position = time ?? HeardTrackTime;
        if (QuantizeCues && NearestBeat(position, track.Analysis) is { } snapped)
            position = Math.Clamp(snapped, 0, TrackDuration > 0 ? TrackDuration : snapped);
        var existing = Cue(CueKind.Hot, slot);
        SaveCue(new CuePoint { TrackId = track.Id, Kind = CueKind.Hot, Slot = slot, Start = position, Name = existing?.Name, Color = existing?.Color });
    }

    /// <summary>Ближайшая доля сетки или null, если сетки нет.</summary>
    public static double? NearestBeat(double time, Core.Mixing.StoredAnalysis? analysis)
    {
        if (analysis is not { Bpm: { } bpm, BeatOffset: { } offset } || !double.IsFinite(bpm) || bpm <= 0 || !double.IsFinite(offset) || !double.IsFinite(time)) return null;
        var period = 60 / bpm;
        return offset + Math.Round((time - offset) / period, MidpointRounding.AwayFromZero) * period;
    }

    public void DeleteCue(CueKind kind, int slot)
    {
        if (LoadedTrack is not { } track || _library == null) return;
        _cues.RemoveAll(c => c.Kind == kind && c.Slot == slot);
        CuesChanged?.Invoke();
        var writeTags = WritesCueTags(track);
        var saved = _library.Run(r => r.DeleteCue(track.Id, kind, slot, writeTags));
        CuesChanging(track, saved);
        _ = saved.ContinueWith(t => Dispatcher.UIThread.Post(() => Message?.Invoke(L.F("Метка не сохранена: {0}", t.Exception?.InnerException?.Message))),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>Имя и цвет метки.</summary>
    public void UpdateCue(CueKind kind, int slot, string? name, string? color)
    {
        if (Cue(kind, slot) is not { } cue) return;
        var trimmed = name?.Trim();
        SaveCue(cue with { Name = string.IsNullOrEmpty(trimmed) ? null : trimmed, Color = color });
    }

    private void SaveCue(CuePoint cue)
    {
        if (_library == null || LoadedTrack is not { } track || !cue.IsValid(TrackDuration)) return;
        _cues.RemoveAll(c => c.Kind == cue.Kind && c.Slot == cue.Slot);
        _cues.Add(cue);
        _cues.Sort((a, b) => a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind) : a.Slot.CompareTo(b.Slot));
        CuesChanged?.Invoke();
        var duration = TrackDuration;
        var writeTags = WritesCueTags(track);
        var saved = _library.Run(r => r.SaveCue(cue, duration, writeTags));
        CuesChanging(track, saved);
        _ = saved.ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            if (t.Exception != null) { Message?.Invoke(L.F("Метка не сохранена: {0}", t.Exception.InnerException?.Message)); return; }
            if (cue.Kind == CueKind.Hot) PrepareCueJumps(track);
        }));
    }

    /// <summary>Метки трека изменены окном «Границы и метки»: у звучащего — перечитать (запись в теги — <see cref="CuesChanging"/>).</summary>
    public void CuesEditedFor(Track track)
    {
        if (LoadedTrack?.Id == track.Id) ReloadCues();
    }

    /// <summary>
    /// Метки трека добавлены мимо панели («Расставить hot cue»): у звучащего панель перечитывается. Петля и «Нач.» не
    /// сбрасываются — трек тот же; метка, поставленная на панели за время чтения, не теряется — читаем ещё раз.
    /// </summary>
    internal async Task CuesAddedForAsync(long trackId)
    {
        while (_library is { } library && LoadedTrack is { } track && track.Id == trackId)
        {
            var before = _cues.ToList();
            var cues = await library.Run(r => r.Cues(trackId));
            var shown = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (LoadedTrack?.Id != trackId) return true;
                if (!_cues.SequenceEqual(before)) return false;
                _cues = cues.ToList();
                PrepareCueJumps(track);
                CuesChanged?.Invoke();
                return true;
            });
            if (shown) return;
        }
    }

    /// <summary>Правка меток этого трека должна попасть в теги файла.</summary>
    internal bool WritesCueTags(Track track) => WriteCuesToTags && !track.IsCueTrack && SeratoTags.CanWrite(track.FilePath);

    /// <summary>
    /// Выход: метки, чья запись ещё ждёт своих 1,5 с (или самой медиатеки), пишутся в файлы сразу. Вызывать из потока окна,
    /// начинать после закрытия звука; работа окна не ждёт. Незаписанное остаётся отмеченным в медиатеке до следующего запуска.
    /// </summary>
    internal Func<Task> TakePendingTagWrites()
    {
        _resumeTagWrites.Cancel();
        var (library, work) = (_library, _tagWrites.Values.ToList());
        foreach (var write in work) write.Cts.Cancel();
        _tagWrites.Clear();
        return async () =>
        {
            foreach (var write in work)
            {
                using var critical = CriticalWork.Begin($"метки трека #{write.Track.Id}");
                try
                {
                    await Quiet(write.Saved).ConfigureAwait(false);
                    await SeratoCueSync.WriteAsync(library!, write.Track, onlyIfBehind: true).ConfigureAwait(false);
                }
                catch (Exception ex) { AppLog.Warn($"Метки не записаны при выходе, трек #{write.Track.Id} — допишутся при следующем запуске: {ex.Message}"); }
            }
        };
    }

    /// <summary>О несохранённой правке уже сказано; остальные правки того же трека должны дойти до файла.</summary>
    private static async Task Quiet(Task task)
    {
        try { await task.ConfigureAwait(false); } catch (Exception) { }
    }

    /// <summary>
    /// Метки меняются в медиатеке (<paramref name="saved"/> ещё идёт) — затем в теги файла (если включено), с задержкой 1,5 с:
    /// ставят и двигают подряд, файл пишется один раз. Ставится сразу, а не после сохранения: закрытие тут же видит правку.
    /// </summary>
    internal void CuesChanging(Track track, Task saved)
    {
        if (_library is not { } library || !WritesCueTags(track)) return;
        if (_tagWrites.Remove(track.Id, out var old))
        {
            old.Cts.Cancel();
            saved = Task.WhenAll(Quiet(old.Saved), saved);
        }
        var write = _tagWrites[track.Id] = new TagWrite(track, saved, new CancellationTokenSource());
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, write.Cts.Token);
                await Quiet(saved);
                var merge = await SeratoCueSync.WriteAsync(library, track, onlyIfBehind: true);
                await CuesSyncedAsync(track.Id, merge);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_tagWrites.GetValueOrDefault(track.Id) == write) _tagWrites.Remove(track.Id);
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                // Отметка остаётся в медиатеке: допишется со следующей правкой, при выходе или при следующем запуске.
                AppLog.Warn($"Метки не записаны в файл трека #{track.Id}: {ex.Message}");
                Dispatcher.UIThread.Post(() => Message?.Invoke(L.F("Метки пока не записаны в файл «{0}»: {1}", track.Title, ex.Message)));
            }
        });
    }

    /// <summary>Дозапись меток, не попавших в файлы в прошлый раз (выход посреди записи, файл был занят). Для проверок.</summary>
    internal Task TagWritesResumed { get; private set; } = Task.CompletedTask;

    private void ResumeTagWrites(LibraryService library)
    {
        if (!WriteCuesToTags) return;
        var stop = _resumeTagWrites.Token;
        TagWritesResumed = Task.Run(async () =>
        {
            try
            {
                foreach (var id in await library.Run(r => r.TracksWithTagsBehind()))
                {
                    if (stop.IsCancellationRequested) return;
                    if (await library.Run(r => r.TrackById(id)) is not { } track || !File.Exists(track.FilePath)) continue; // диск не подключён — в другой раз
                    try { await CuesSyncedAsync(id, await SeratoCueSync.WriteAsync(library, track, onlyIfBehind: true)); }
                    catch (Exception ex) { AppLog.Warn($"Метки прошлого запуска не записаны, трек #{id}: {ex.Message}"); }
                }
            }
            catch (Exception ex) { AppLog.Warn($"Метки прошлого запуска не дописаны: {ex.Message}"); }
        });
    }

    private (long TrackId, CueDispute Dispute)? _dispute;

    /// <summary>Метки звучащего трека изменены и в файле (Serato), и в плеере по-разному — у меток значок «≠».</summary>
    internal CueDispute? Dispute => _dispute is { } d && LoadedTrack?.Id == d.TrackId ? d.Dispute : null;

    /// <summary>Сверка с файлом закончена: показать метки, пришедшие из Serato, и спор (или убрать его).</summary>
    internal async Task CuesSyncedAsync(long trackId, CueMerge? merge)
    {
        if (merge == null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (LoadedTrack?.Id != trackId) return;
            var had = _dispute != null;
            _dispute = merge.Dispute == null ? null : (trackId, merge.Dispute);
            if (had != (_dispute != null)) CuesChanged?.Invoke();
            if (_dispute != null && !had) Message?.Invoke(L.T("Метки этого трека изменены и в Serato, и в плеере. Нажмите «≠» у меток, чтобы выбрать."));
        });
        // Панель держит свою копию: без перечитывания следующая правка легла бы поверх пришедшего из файла.
        if (merge.Changed > 0) await CuesAddedForAsync(trackId);
    }

    /// <summary>
    /// Ответ человека на спор <paramref name="dispute"/> трека, о котором спрашивали (за это время мог заиграть другой). Метки успели
    /// измениться — ответ на них не действует, это решает сама сверка.
    /// </summary>
    internal async Task ResolveDisputeAsync(Track track, CueDispute dispute, bool keepPlayer)
    {
        if (_library is not { } library) return;
        try
        {
            var write = WritesCueTags(track);
            var merge = await Task.Run(() => SeratoCueSync.ResolveAsync(library, track, new CueAnswer(dispute, keepPlayer), write));
            await CuesSyncedAsync(track.Id, merge);
            if (merge is { Dispute: not null }) Message?.Invoke(L.T("Метки успели измениться — выберите ещё раз."));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Спор о метках трека #{track.Id} не решён: {ex.Message}");
            Message?.Invoke(L.F("Метки пока не записаны в файл «{0}»: {1}", track.Title, ex.Message));
        }
    }

    /// <summary>Переход к месту трека и воспроизведение (hot cue). Петля, из которой ушли, выключается.</summary>
    private void JumpTo(double trackTime)
    {
        if (ActiveLoop is { } loop && (trackTime < loop.Start || trackTime > loop.End)) ExitLoop();
        SeekTrack(trackTime);
        if (!IsPlaying) TogglePlayPause();
    }

    /// <summary>Перемотка во времени трека: на ходу — мгновенно (из памяти или подготовленного звука), иначе обычная.</summary>
    private void SeekTrack(double trackTime)
    {
        if (LoadedTrack is not { } track || !_service.IsLoaded) return;
        var deckTime = Math.Clamp(trackTime - DeckOffset(track), 0, _service.Duration.TotalSeconds);
        if (_service.TransitionProgress == null && _service.JumpTo(deckTime))
        {
            if (_prepared != null) CancelPreparedMix();
            return;
        }
        SettleTransition();
        _service.Position = TimeSpan.FromSeconds(deckTime);
    }

    /// <summary>Прыжок на <paramref name="beats"/> долей (назад — отрицательное) по темпу трека; без темпа — 120 BPM.</summary>
    public void BeatJump(double beats)
    {
        using var uiStep = UiSteps.Enter("Beat Jump");
        if (LoadedTrack is not { } track || !double.IsFinite(beats) || beats == 0 || TrackDuration <= 0) return;
        var bpm = track.Analysis?.Bpm ?? track.Bpm ?? 120;
        var period = 60 / (double.IsFinite(bpm) && bpm > 0 ? bpm : 120);
        // Запас у конца — не больше 0,5 с и 10 % длины (короткий отрезок CUE); прыжок не меняет направление (Mac, Codex 61.5).
        var end = Math.Max(TrackDuration - Math.Min(0.5, TrackDuration * 0.1), 0);
        var now = CurrentTrackTime;
        var raw = now + beats * period;
        var target = beats > 0 ? Math.Min(raw, Math.Max(end, now)) : Math.Max(raw, 0);
        if (Math.Abs(target - now) < 0.0005) return;
        // Во время игры — плавно (Mac 1.1.13, отчёт автора 01.12: «звучит, будто просто мотаешь»).
        if (target == raw && IsPlaying && ActiveLoop == null && _service.TransitionProgress == null)
        {
            var offset = DeckOffset(track);
            (double, double)? grid = track.Analysis?.BeatOffset is { } first ? (first - offset, period) : null;
            var id = track.Id;
            var generation = ++_beatJumpGeneration;
            if (_prepared != null) CancelPreparedMix();
            _ = SmoothJumpAsync();
            async Task SmoothJumpAsync()
            {
                if (await _service.BeatJumpSmoothAsync(beats * period, grid, period)) return;
                // Не вышло (край, опоздание, смена трека) — обычная перемотка, только для последнего прыжка того же трека.
                if (generation != _beatJumpGeneration || LoadedTrack?.Id != id) return;
                var t = beats > 0 ? Math.Min(CurrentTrackTime + beats * period, Math.Max(end, CurrentTrackTime)) : Math.Max(CurrentTrackTime + beats * period, 0);
                SeekTrack(t);
            }
            return;
        }
        if (ActiveLoop is { } loop && (target < loop.Start || target > loop.End)) ExitLoop();
        SeekTrack(target);
    }

    private int _beatJumpGeneration;

    /// <summary>Шаг Beat Jump на панели меток (1–64 доли, запоминается — как на Mac).</summary>
    public static readonly int[] BeatJumpSteps = [1, 2, 4, 8, 16, 32, 64];
    private int _beatJumpBeats = 4;

    public int BeatJumpBeats
    {
        get => _beatJumpBeats;
        set
        {
            var v = BeatJumpSteps.Contains(value) ? value : 4;
            if (v == _beatJumpBeats) return;
            _beatJumpBeats = v;
            Persist("win.beatJump", v.ToString(System.Globalization.CultureInfo.InvariantCulture));
            CuesChanged?.Invoke();
        }
    }

    public void BeatJumpStep(int direction)
    {
        var i = Array.IndexOf(BeatJumpSteps, _beatJumpBeats);
        BeatJumpBeats = BeatJumpSteps[Math.Clamp(i + direction, 0, BeatJumpSteps.Length - 1)];
    }

    // ── Петли ────────────────────────────────────────────────────────────────

    public void MarkLoopIn()
    {
        if (LoadedTrack == null) return;
        LoopIn = HeardTrackTime;
        CuesChanged?.Invoke();
    }

    public void MarkLoopOut(double? time = null)
    {
        if (LoopIn is not { } start) return;
        var end = time ?? HeardTrackTime;
        if (end - start < 0.01) return;
        StartLoop(start, end);
    }

    /// <summary>Автопетля на <paramref name="beats"/> долей: начало — ближайшая предыдущая доля (или начало идущей петли).</summary>
    public void AutoLoop(double beats)
    {
        if (LoadedTrack is not { } track || beats <= 0) return;
        var bpm = track.Analysis?.Bpm ?? track.Bpm ?? 120;
        var period = 60 / (double.IsFinite(bpm) && bpm > 0 ? bpm : 120);
        var now = CurrentTrackTime;
        var start = now;
        if (ActiveLoop is { } loop) start = loop.Start;
        else if (track.Analysis?.BeatOffset is { } offset && double.IsFinite(offset))
        {
            var snapped = offset + Math.Floor((now - offset) / period) * period;
            if (snapped >= 0 && now - snapped < period) start = snapped;
        }
        var end = Math.Min(start + beats * period, TrackDuration > 0 ? TrackDuration : start + beats * period);
        StartLoop(start, end);
    }

    /// <summary>Петля вдвое короче / длиннее (начало на месте).</summary>
    public void ResizeLoop(double factor)
    {
        if ((ActiveLoop ?? _lastLoop) is not { } loop || factor <= 0) return;
        var length = (loop.End - loop.Start) * factor;
        if (length < 0.01) return;
        StartLoop(loop.Start, Math.Min(loop.Start + length, TrackDuration > 0 ? TrackDuration : loop.Start + length));
    }

    /// <summary>Кнопка петли: идёт — выйти; нет — повторить последнюю.</summary>
    public void ToggleLoop()
    {
        using var uiStep = UiSteps.Enter("Петля");
        // Петля ещё готовится — кнопка её отменяет, а не включает прежнюю (аудит 08.12).
        if (ActiveLoop != null || _service.IsLoopPending) ExitLoop();
        else if (_lastLoop is { } last) StartLoop(last.Start, last.End);
    }

    public void ExitLoop()
    {
        // Даже если петля ещё готовится (звук читается) — выход отменяет её, она не включится позже (Mac 1.1.14).
        _service.ReleaseLoop();
        CuesChanged?.Invoke();
    }

    /// <summary>Сохранённая петля: пустая ячейка — сохранить текущую; занятая — включить её.</summary>
    public void TriggerSavedLoop(int slot)
    {
        if (Cue(CueKind.Loop, slot) is { End: { } end } saved)
        {
            StartLoop(saved.Start, end);
            if (!IsPlaying) TogglePlayPause();
        }
        else if ((ActiveLoop ?? _lastLoop) is { } loop && LoadedTrack is { } track)
        {
            SaveCue(new CuePoint { TrackId = track.Id, Kind = CueKind.Loop, Slot = slot, Start = loop.Start, End = loop.End });
        }
    }

    /// <summary>Петля с <paramref name="start"/> до <paramref name="end"/> (для проверок).</summary>
    internal void StartLoopForTest(double start, double end) => StartLoop(start, end);

    /// <summary>Петля готовится (для проверок).</summary>
    internal bool LoopPending => _service.IsLoopPending;

    private void StartLoop(double start, double end)
    {
        if (LoadedTrack is not { } track || !_service.IsLoaded || !double.IsFinite(start) || !double.IsFinite(end)) return;
        var offset = DeckOffset(track);
        var deckStart = Math.Max(0, start - offset);
        var deckEnd = Math.Min(end - offset, _service.Duration.TotalSeconds);
        if (deckEnd - deckStart < 0.01) return;
        if (_service.TransitionProgress != null) return;
        CancelPreparedMix();
        _ = SetLoopAsync(deckStart, deckEnd, start, end);
    }

    private async Task SetLoopAsync(double deckStart, double deckEnd, double start, double end)
    {
        if (await _service.SetLoopAsync(deckStart, deckEnd))
        {
            _lastLoop = (start, end);
            LoopIn = null;
        }
        CuesChanged?.Invoke();
    }
}

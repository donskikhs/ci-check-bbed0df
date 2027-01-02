using System.Globalization;
using Avalonia.Threading;
using Donskikh.Audio;
using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Player;
using Donskikh.Core.Sound;

namespace Donskikh.App;

/// <summary>
/// Плеер для всех окон (полное, среднее, мини): очередь, переходы без пауз, волна, устройство вывода,
/// сохранение состояния. Все методы — из потока окна; события звука сюда переносятся через Dispatcher.
/// </summary>
public sealed partial class PlayerController : IDisposable
{
    private const string KeyVolume = "win.volume", KeyBalance = "win.balance", KeyShuffle = "win.shuffle",
        KeyRepeat = "win.repeat", KeyDevice = "win.device", KeyQueue = "win.queue",
        KeyEqualizer = "win.eq", KeyEqualizerPresets = "win.eq.presets", KeyReplayGain = "win.rg", KeyStopAfter = "win.stopAfter", KeyChannelPair = "win.channelPair", KeyHiddenOutputs = "win.hiddenOutputs";

    private readonly PlaybackService _service = new();
    private readonly PlaybackQueue _queue = new();
    private readonly WaveformCache _waveforms;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private LibraryService? _library;
    private CancellationTokenSource? _waveformCts;

    public PlayerController(string dataDirectory)
    {
        _waveforms = new WaveformCache(Path.Combine(dataDirectory, "Waveforms"));
        var waveDir = Path.Combine(dataDirectory, "Waveforms");
        _ = Task.Run(() =>
        {
            try { if (WaveformCache.Trim(waveDir) is > 0 and var n) AppLog.Info($"Кэш волн: убрано старых файлов {n}"); }
            catch (Exception ex) { AppLog.Warn($"Кэш волн не почищен: {ex.Message}"); }
        });
        _service.TrackStarted += (_, tag) => Dispatcher.UIThread.Post(() => OnTrackStarted(tag));
        _service.TrackEnded += (_, _) => Dispatcher.UIThread.Post(() => Advance(automatic: true));
        _service.DeviceChanged += (_, message) => Dispatcher.UIThread.Post(() =>
        {
            AppLog.Info($"Устройство вывода: {message}");
            Message?.Invoke(message);
        });
        _service.OutputUnavailable += message => Dispatcher.UIThread.Post(() =>
        {
            // Пока сообщение шло, вывод мог открыться. Трек остаётся загруженным: «играть» попробует карту ещё раз.
            if (_service.IsOutputOpen || !IsPlaying) return;
            _service.Pause();
            Message?.Invoke(message);
            Changed?.Invoke();
        });
        _service.DeviceListChanged += () => Dispatcher.UIThread.Post(() => DevicesChanged?.Invoke());
        _service.RouteChanged += PostPreviewCheck;
        _service.DevicesChecked += PostPreviewCheck;
        _saveTimer.Tick += (_, _) => { if (IsPlaying) SaveSnapshot(); };
        _saveTimer.Start();
        SetupAutomix();
        _service.FadeReached += () => Dispatcher.UIThread.Post(OnFadeReached);
    }

    /// <summary>Сменился трек, пауза/игра, очередь или режимы — окнам пора обновиться.</summary>
    public event Action? Changed;
    /// <summary>Готова волна текущего трека.</summary>
    public event Action<float[]?>? WaveformChanged;
    /// <summary>Сообщение для строки состояния (ошибка, смена устройства).</summary>
    public event Action<string>? Message;

    /// <summary>Список устройств прочитан или стал другим, либо выбранное не открылось — открытым меню пора обновиться.</summary>
    public event Action? DevicesChanged;

    public Track? CurrentTrack => _queue.CurrentTrack;
    public bool IsPlaying => _service.IsPlaying;
    public bool IsLoaded => _service.IsLoaded;
    public TimeSpan Position => _service.Position;
    /// <summary>Слышимое место для курсора на волне (каждый кадр, с учётом задержки устройства).</summary>
    public TimeSpan LivePosition => _service.LivePosition;
    public TimeSpan Duration => _service.Duration;
    public float[]? CurrentWaveform { get; private set; }
    public IReadOnlyList<Track> QueueTracks => _queue.Tracks;
    public int? QueueIndex => _queue.CurrentIndex;
    public IEnumerable<Track> UpNext(int max = 50) => _queue.UpNextInPlayOrder(max);
    public string? OutputDeviceName => _service.OutputDeviceName;
    public (float RmsLeft, float RmsRight, float PeakLeft, float PeakRight) Levels => _service.Levels;

    // ── Звук: эквалайзер, ReplayGain, границы ─────────────────────────────────

    private EqualizerSettings _equalizer = new();
    private List<EqualizerPreset> _userPresets = [];
    private ReplayGainSettings _replayGain = new();

    public EqualizerSettings Equalizer
    {
        get => _equalizer;
        set
        {
            _equalizer = value.Sanitized();
            _service.SetEqualizer(_equalizer);
            Persist(KeyEqualizer, _equalizer.ToJson());
        }
    }

    public IReadOnlyList<EqualizerPreset> Presets => [.. EqualizerPreset.BuiltIn, .. _userPresets];

    public void SaveUserPreset(string name)
    {
        var id = "user-" + Guid.NewGuid().ToString("N")[..8];
        _userPresets.RemoveAll(p => p.Name == name);
        _userPresets.Add(new EqualizerPreset { Id = id, Name = name, Gains = _equalizer.Gains, Preamp = _equalizer.Preamp });
        Persist(KeyEqualizerPresets, EqualizerPreset.UserToJson(_userPresets));
        Equalizer = _equalizer with { PresetId = id };
    }

    /// <summary>Свои пресеты в файл (как на Mac); своих нет — текущие настройки одним пресетом.</summary>
    public string ExportPresets(string fallbackName) =>
        EqualizerPresetFile.Encode(_userPresets.Count > 0 ? _userPresets
            : [new EqualizerPreset { Id = "export", Name = fallbackName, Gains = _equalizer.Gains, Preamp = _equalizer.Preamp }]);

    /// <summary>Добавить пресеты из файла; совпадающие имена получают номер. Возвращает число добавленных.</summary>
    public int ImportPresets(byte[] data)
    {
        var imported = EqualizerPresetFile.Decode(data);
        var names = new HashSet<string>(_userPresets.Concat(EqualizerPreset.BuiltIn).Select(p => p.Name.ToLowerInvariant()));
        foreach (var preset in imported)
        {
            var name = EqualizerPresetFile.UniqueName(preset.Name, names);
            names.Add(name.ToLowerInvariant());
            _userPresets.Add(preset with { Name = name });
        }
        Persist(KeyEqualizerPresets, EqualizerPreset.UserToJson(_userPresets));
        Changed?.Invoke();
        return imported.Count;
    }

    public void DeleteUserPreset(string id)
    {
        _userPresets.RemoveAll(p => p.Id == id);
        Persist(KeyEqualizerPresets, EqualizerPreset.UserToJson(_userPresets));
    }

    public ReplayGainSettings ReplayGain
    {
        get => _replayGain;
        set
        {
            _replayGain = value.Sanitized();
            Persist(KeyReplayGain, _replayGain.ToJson());
            if (CurrentTrack is { } t) _service.SetCurrentGain(GainFor(t));
            PrepareNext();
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Усиление трека: ReplayGain, если включён и есть значения; иначе — выравнивание автосведения по анализу
    /// (без двойной поправки, как на Mac).
    /// </summary>
    public double GainFor(Track t) => ReplayGainDecision.Resolve(t.ReplayGain, _replayGain)?.GainDb ?? AutomixGain(t);

    /// <summary>Что звучит из файла: отрезок CUE и границы воспроизведения трека (секунды от начала файла).</summary>
    public static (double? Start, double? End) Segment(Track t)
    {
        var offset = t.CueStart ?? 0;
        double? start = EffectiveStart(t) is { } from ? offset + from : t.CueStart;
        double? end = EffectiveEnd(t) is { } to ? offset + to : t.CueEnd;
        return (start, end);
    }

    public bool Shuffle
    {
        get => _queue.IsShuffleEnabled;
        set { _queue.IsShuffleEnabled = value; Persist(KeyShuffle, value ? "1" : "0"); QueueChanged(); }
    }

    public RepeatMode Repeat
    {
        get => _queue.Repeat;
        set { _queue.Repeat = value; Persist(KeyRepeat, value.Key()); QueueChanged(); }
    }

    private bool _stopAfterTrack;

    /// <summary>
    /// «Не переходить к следующему треку» (как на Mac): доиграл — остановка на начале этого трека; переход без паузы
    /// и автосведение в конце трека не готовятся. Повтор одного трека — повторяет.
    /// </summary>
    public bool StopAfterTrack
    {
        get => _stopAfterTrack;
        set
        {
            if (_stopAfterTrack == value) return;
            _stopAfterTrack = value;
            Persist(KeyStopAfter, value ? "1" : "0");
            if (value && _prepared is { IsManual: false } && _service.TransitionProgress == null) CancelPreparedMix();
            PrepareNext();
            Changed?.Invoke();
        }
    }

    private bool StopsAtTrackEnd => _stopAfterTrack && _queue.Repeat != RepeatMode.One;

    public float Volume
    {
        get => _service.Volume;
        set { _service.Volume = value; Persist(KeyVolume, value.ToString("0.###", CultureInfo.InvariantCulture)); }
    }

    public float Balance
    {
        get => _service.Balance;
        set { _service.Balance = value; Persist(KeyBalance, value.ToString("0.##", CultureInfo.InvariantCulture)); }
    }

    /// <summary>Пара каналов выбранного многоканального устройства (как на Mac: 1–2, 3–4…). Карта меняется в фоне.</summary>
    public int ChannelPair
    {
        get => _service.ChannelPair;
        set => _ = SelectOutputAsync(_service.SelectPairAsync(value), _service.PreferredDevice);
    }

    /// <summary>Выбранное устройство (сразу после выбора — новое, хотя карта ещё открывается; не открылась — прежнее).</summary>
    public string? PreferredDevice
    {
        get => _service.PreferredDevice;
        set => _ = SelectOutputAsync(_service.SelectDeviceAsync(value), value);
    }

    /// <summary>Итог выбора выхода: сохраняется только открывшееся; выбор, который сменили следующим, не сохраняется и молчит.</summary>
    private async Task SelectOutputAsync(Task<PlaybackService.OutputChoice?> opening, string? asked)
    {
        _selecting++;
        try
        {
            if (await opening is not { } chosen || _disposed) return;
            Persist(KeyDevice, chosen.Device ?? "");
            Persist(KeyChannelPair, chosen.Pair.ToString(CultureInfo.InvariantCulture));
            AppLog.Info($"Устройство вывода выбрано: {chosen.Device ?? "по умолчанию"}, каналы {2 * chosen.Pair + 1}–{2 * chosen.Pair + 2} → {_service.OutputDeviceName}");
        }
        catch (OperationCanceledException) { return; } // выход из программы
        catch (Exception ex)
        {
            AppLog.Error("Не удалось открыть устройство вывода", ex);
            if (_disposed) return;
            Message?.Invoke(L.F("Не удалось открыть «{0}»: {1}", asked ?? L.T("По умолчанию"), ex.Message));
            DevicesChanged?.Invoke();
        }
        finally { _selecting--; }
        Changed?.Invoke();
    }

    /// <summary>Выборов выхода, которые ещё открываются.</summary>
    private int _selecting;
    private bool _disposed;

    public int ChannelsOf(string device) => _service.ChannelsOf(device);

    /// <summary>Устройства по последнему чтению; новое чтение идёт в фоне, другой список придёт событием <see cref="DevicesChanged"/>.</summary>
    public IReadOnlyList<(string Name, bool IsDefault)> Devices() => _service.Devices();

    /// <summary>false — список ещё читается: меню показывает «…» и выбранные устройства.</summary>
    public bool DevicesKnown => _service.DevicesKnown;

    /// <summary>Имена для меню. Пока список не прочитан — хотя бы выбранные, чтобы выбор был виден.</summary>
    public IReadOnlyList<string> DeviceNames()
    {
        var names = Devices().Select(d => d.Name).ToList();
        if (!DevicesKnown) names.AddRange(new[] { PreferredDevice, PreviewDevice }.OfType<string>().Distinct());
        return names.Where(n => !_hiddenOutputs.Contains(n) || IsChosenOutput(n)).ToList();
    }

    private HashSet<string> _hiddenOutputs = [];

    /// <summary>Выход сейчас выбран — основным или для прослушки: из списков он не пропадает.</summary>
    public bool IsChosenOutput(string name) => name == PreferredDevice || name == PreviewDevice;

    /// <summary>Выход убран из списков (просьба тестера 28.12: HDMI не использовать никогда).</summary>
    public bool IsOutputHidden(string name) => _hiddenOutputs.Contains(name);

    public void SetOutputHidden(string name, bool hidden)
    {
        if (hidden ? !_hiddenOutputs.Add(name) : !_hiddenOutputs.Remove(name)) return;
        Persist(KeyHiddenOutputs, string.Join('\n', _hiddenOutputs));
        DevicesChanged?.Invoke();
    }

    /// <summary>Карта сейчас открывается или меняется.</summary>
    public bool IsOutputBusy => _service.IsOutputBusy;

    internal PlaybackService Service => _service;

    // ── Запуск и сохранение ───────────────────────────────────────────────────

    /// <summary>Подключить медиатеку: прочитать сохранённые режимы и очередь (трек — на паузе, с того же места).</summary>
    public async Task AttachAsync(LibraryService library, IReadOnlyList<Track> all)
    {
        _library = library;
        var s = await library.Run(r => new Dictionary<string, string?>
        {
            [KeyVolume] = r.Setting(KeyVolume), [KeyBalance] = r.Setting(KeyBalance), [KeyShuffle] = r.Setting(KeyShuffle),
            [KeyRepeat] = r.Setting(KeyRepeat), [KeyDevice] = r.Setting(KeyDevice), [KeyQueue] = r.Setting(KeyQueue),
            [KeyEqualizer] = r.Setting(KeyEqualizer), [KeyEqualizerPresets] = r.Setting(KeyEqualizerPresets),
            [KeyReplayGain] = r.Setting(KeyReplayGain), [KeyStopAfter] = r.Setting(KeyStopAfter), ["win.beatJump"] = r.Setting("win.beatJump"), ["win.previewDevice"] = r.Setting("win.previewDevice"), ["win.previewPair"] = r.Setting("win.previewPair"), [KeyChannelPair] = r.Setting(KeyChannelPair), [KeyHiddenOutputs] = r.Setting(KeyHiddenOutputs),
            [KeyAutomix] = r.Setting(KeyAutomix), [KeyTrustTagTempo] = r.Setting(KeyTrustTagTempo), [KeyTrackMixModes] = r.Setting(KeyTrackMixModes),
            [KeyNeuralBeatGrid] = r.Setting(KeyNeuralBeatGrid),
            [KeyQuantize] = r.Setting(KeyQuantize), [KeyWriteCues] = r.Setting(KeyWriteCues),
            [KeyFadeSeconds] = r.Setting(KeyFadeSeconds), [KeyFadeKind] = r.Setting(KeyFadeKind),
            [KeyGapless] = r.Setting(KeyGapless), [KeySkipSilence] = r.Setting(KeySkipSilence),
        });
        _hiddenOutputs = (s[KeyHiddenOutputs] ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        LoadFadeSettings(s[KeyFadeSeconds], s[KeyFadeKind]);
        LoadPlaybackSettings(s[KeyGapless], s[KeySkipSilence]);
        LoadCueSettings(s[KeyQuantize], s[KeyWriteCues]);
        ResumeTagWrites(library);
        LoadAutomixSettings(s[KeyAutomix], s[KeyTrustTagTempo], s[KeyTrackMixModes], s[KeyNeuralBeatGrid]);
        if (float.TryParse(s[KeyVolume], CultureInfo.InvariantCulture, out var v)) _service.Volume = v; else _service.Volume = 0.8f;
        if (float.TryParse(s[KeyBalance], CultureInfo.InvariantCulture, out var b)) _service.Balance = b;
        _queue.Repeat = RepeatModeExtensions.Parse(s[KeyRepeat]);
        _stopAfterTrack = s[KeyStopAfter] == "1";
        LoadPreviewSettings(s["win.previewDevice"], s["win.previewPair"]);
        if (int.TryParse(s["win.beatJump"], out var jump) && BeatJumpSteps.Contains(jump)) _beatJumpBeats = jump;
        _equalizer = EqualizerSettings.FromJson(s[KeyEqualizer]);
        _service.SetEqualizer(_equalizer);
        _userPresets = EqualizerPreset.UserFromJson(s[KeyEqualizerPresets]).ToList();
        _replayGain = ReplayGainSettings.FromJson(s[KeyReplayGain]);
        var savedPair = int.TryParse(s[KeyChannelPair], out var pair) ? pair : 0;
        // Вывода ещё нет — выбор просто запоминается; карта открывается в фоне при загрузке трека.
        _ = _service.SelectAsync(_ => new(s[KeyDevice], savedPair)).ContinueWith(
            t => AppLog.Warn($"Сохранённое устройство не открылось: {t.Exception?.GetBaseException().Message}"), TaskContinuationOptions.OnlyOnFaulted);
        if (PlaybackSnapshot.Parse(s[KeyQueue]) is { TrackIds.Count: > 0 } snapshot)
        {
            _queue.Restore(snapshot, all.ToDictionary(t => t.Id));
            if (_queue.CurrentTrack is { IsMissing: false } track && File.Exists(track.AudioPath))
            {
                try
                {
                    _service.Load(track.AudioPath, Tag(_queue.CurrentIndex!.Value, track), Segment(track).Start, Segment(track).End, GainFor(track), waitForOutput: false);
                    _loadedTrack = track;
                    ReloadCues();
                    if (snapshot.Position > 1) _service.Position = TimeSpan.FromSeconds(snapshot.Position);
                    LoadWaveform(track);
                    PrepareNext();
                    AppLog.Info($"Очередь восстановлена: {_queue.Tracks.Count} треков, «{track.Title}» с {snapshot.Position:0} с");
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"Не удалось открыть сохранённый трек: {ex.Message}");
                }
            }
        }
        _queue.IsShuffleEnabled = s[KeyShuffle] == "1";
        Changed?.Invoke();
    }

    public void SaveSnapshot()
    {
        using var uiStep = UiSteps.Enter("Сохранение очереди");
        if (_library == null) return;
        var text = _queue.Snapshot(_service.Position.TotalSeconds).Serialize();
        _ = _library.Run(r => r.SetSetting(KeyQueue, text));
    }

    private void Persist(string key, string value)
    {
        if (_library == null) return;
        _ = _library.Run(r => r.SetSetting(key, value));
    }

    // ── Управление ────────────────────────────────────────────────────────────

    /// <summary>Играть список с трека <paramref name="index"/> (очередь заменяется списком).</summary>
    public void PlayList(IReadOnlyList<Track> tracks, int index, long? playlistId = null)
    {
        using var uiStep = UiSteps.Enter("Играть список");
        if (tracks.Count == 0) return;
        _queue.Replace(tracks, index, playlistId);
        // Автосведение: выбранный трек вступает переходом, а не обрывает звучащий.
        if (MixManually(_queue.CurrentIndex!.Value)) { Changed?.Invoke(); return; }
        PlayIndex(_queue.CurrentIndex!.Value, step: +1);
    }

    /// <summary>Играть трек из очереди (щелчок в списке «Далее»).</summary>
    public void PlayQueueIndex(int index)
    {
        using var uiStep = UiSteps.Enter("Играть из очереди");
        if (index < 0 || index >= _queue.Tracks.Count) return;
        // Тот же трек выбран повторно, пока переход к нему не начался, — сразу, без перехода (как на Mac).
        if (_prepared is { IsManual: true } p && p.Track.Id == _queue.Tracks[index].Id) { CancelPreparedMix(); _queue.MoveTo(index); PlayIndex(index, +1); return; }
        _queue.MoveTo(index);
        if (MixManually(index)) { Changed?.Invoke(); return; }
        PlayIndex(index, step: +1);
    }

    public void TogglePlayPause()
    {
        using var uiStep = UiSteps.Enter("Играть/пауза");
        if (!_service.IsLoaded)
        {
            if (_queue.CurrentIndex is { } i) PlayIndex(i, +1);
            return;
        }
        if (_service.IsPlaying) _service.Pause(); else ResumeSound();
        if (_service.HasTransition) AppLog.Info($"Играть/пауза во время перехода: {_service.DescribeSound()}");
        Changed?.Invoke();
        SaveSnapshot();
    }

    /// <summary>Остановить (горячая клавиша, кнопка «стоп» системной панели): трек — на начало, на паузе.</summary>
    public void Stop()
    {
        using var uiStep = UiSteps.Enter("Стоп");
        _manualAfterTransition = null;
        if (_service.TransitionProgress != null) _service.FinishTransitionNow(resume: false);
        else CancelPreparedMix();
        _service.Stop();
        AppLog.Info($"Стоп: {_service.DescribeSound()}");
        Changed?.Invoke();
        SaveSnapshot();
    }

    /// <summary>Состояние звука (для журнала и проверок).</summary>
    internal string SoundState => _service.DescribeSound();
    internal bool IsSilent => _service.IsSilent;
    internal double? TransitionProgress => _service.TransitionProgress;

    public void Next()
    {
        using var uiStep = UiSteps.Enter("Следующий");
        // Во время перехода «вперёд» — сразу к новому треку.
        if (_service.TransitionProgress != null) { _service.FinishTransitionNow(); CancelFade(); return; }
        // Переход по кнопке назначен, но не начался — повторное нажатие: сразу к новому треку.
        if (_prepared is { IsManual: true } p)
        {
            CancelPreparedMix();
            _queue.MoveTo(p.Index);
            PlayIndex(p.Index, +1);
            return;
        }
        if (_queue.NextIndex(automatic: false) is { } index && MixManually(index)) return;
        Advance(automatic: false);
    }

    public void Previous()
    {
        using var uiStep = UiSteps.Enter("Предыдущий");
        CancelFade(); // «сначала» — чтобы трек было слышно
        // Как на Mac: после 3 секунд «предыдущий» возвращает в начало трека.
        if (_service.IsLoaded && _service.Position.TotalSeconds > 3) { SettleTransition(); _service.Position = TimeSpan.Zero; return; }
        if (_queue.PreviousIndex() is { } prev)
        {
            if (_service.TransitionProgress == null && MixManually(prev)) return;
            _queue.MoveTo(prev);
            PlayIndex(prev, step: -1);
        }
        else if (_service.IsLoaded) _service.Position = TimeSpan.Zero;
    }

    public void Seek(double progress)
    {
        using var uiStep = UiSteps.Enter("Перемотка");
        if (!_service.IsLoaded) return;
        // На ходу — мгновенно (как щелчок по волне на Mac), иначе обычная перемотка.
        var target = Math.Clamp(progress, 0, 1) * _service.Duration.TotalSeconds;
        if (_service.TransitionProgress == null && _service.JumpTo(target)) { if (_prepared != null) CancelPreparedMix(); return; }
        SettleTransition();
        _service.Position = TimeSpan.FromSeconds(target);
    }

    public void SeekBy(double seconds)
    {
        using var uiStep = UiSteps.Enter("Перемотка на");
        if (!_service.IsLoaded) return;
        SettleTransition();
        _service.Position = TimeSpan.FromSeconds(Math.Clamp(_service.Position.TotalSeconds + seconds, 0, _service.Duration.TotalSeconds));
    }

    /// <summary>«Играть следующим».</summary>
    public void PlayNext(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0) return;
        var wasEmpty = _queue.CurrentIndex == null;
        _queue.PlayNext(tracks, after: NextAnchorIndex);
        if (wasEmpty) PlayIndex(_queue.CurrentIndex!.Value, +1); else QueueChanged();
    }

    /// <summary>Перетащили в списке под играющий — эти треки играют следующими (<see cref="PlaybackQueue.MakeNext"/>).</summary>
    public void MakeNext(IReadOnlyList<Track> tracks)
    {
        if (NextAnchorIndex is not { } anchor) return;
        tracks = tracks.Where(t => t.Id != _queue.Tracks[anchor].Id).ToList();
        if (tracks.Count > 0 && _queue.MakeNext(tracks, anchor))
        {
            AppLog.Info($"Перенос под играющий: следующими — {tracks.Count}");
            QueueChanged();
        }
    }

    /// <summary>«Добавить в очередь» (в конец).</summary>
    public void AddToQueue(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0) return;
        var wasEmpty = _queue.CurrentIndex == null;
        _queue.Insert(tracks);
        if (wasEmpty) PlayIndex(_queue.CurrentIndex!.Value, +1); else QueueChanged();
    }

    /// <summary>Вставить в очередь перед позицией (перетаскивание в список очереди).</summary>
    public void InsertIntoQueue(IReadOnlyList<Track> tracks, int index)
    {
        if (tracks.Count == 0) return;
        var wasEmpty = _queue.CurrentIndex == null;
        _queue.Insert(tracks, Math.Clamp(index, 0, _queue.Tracks.Count));
        if (wasEmpty) PlayIndex(_queue.CurrentIndex!.Value, +1); else QueueChanged();
    }

    public void RemoveFromQueue(IEnumerable<int> indices)
    {
        if (_queue.RemoveAt(indices)) QueueChanged();
    }

    /// <summary>Очистить очередь, кроме играющего трека.</summary>
    public void ClearUpNext()
    {
        if (_queue.CurrentIndex is not { } current) return;
        RemoveFromQueue(Enumerable.Range(0, _queue.Tracks.Count).Where(i => i != current).ToList());
    }

    public void MoveInQueue(IReadOnlyCollection<int> source, int destination)
    {
        _queue.Move(source, destination);
        QueueChanged();
    }

    /// <summary>Треки удалены из медиатеки или изменены (избранное, рейтинг) — обновить очередь.</summary>
    public void LibraryChanged(IReadOnlyList<Track> all)
    {
        var byId = all.ToDictionary(t => t.Id);
        var before = NextTrackId;
        _queue.RemoveTracks(_queue.Tracks.Where(t => !byId.ContainsKey(t.Id)).Select(t => t.Id).ToHashSet());
        _queue.Refresh(byId);
        // Правка частей уже в медиатеке (сохраняется раньше, чем сюда приходят свежие треки): дальше — строение из
        // базы. Иначе после «Проанализировать заново» сведение до перезапуска брало прежние такты и сетку (аудит 08.12).
        foreach (var id in _editedStructures.Keys.ToList())
            if (!byId.TryGetValue(id, out var fresh) || fresh.MixStructure != null) _editedStructures.Remove(id);
        if (NextTrackId != before) PrepareNext(); // следующий удалён из медиатеки, а дека его уже открыла
        Changed?.Invoke();
    }

    /// <summary>Правили только плейлисты: окна перечитывают свои списки.</summary>
    public void PlaylistsChanged() => Changed?.Invoke();

    /// <summary>Обновились только эти треки (анализ, прослушивание): медиатека целиком не перебирается.</summary>
    public void TracksRefreshed(IReadOnlyDictionary<long, Track> fresh)
    {
        _queue.Refresh(fresh);
        foreach (var id in _editedStructures.Keys.ToList())
            if (fresh.TryGetValue(id, out var track) && track.MixStructure != null) _editedStructures.Remove(id);
        Changed?.Invoke();
    }

    // ── Внутреннее ────────────────────────────────────────────────────────────

    private static (int Index, long Id) Tag(int index, Track track) => (index, track.Id);

    /// <summary>Открыть и играть трек очереди; пропавшие и нечитаемые файлы пропускаются в сторону <paramref name="step"/>.</summary>
    private void PlayIndex(int index, int step, string origin = "manual")
    {
        _mixRequest++;
        _preparingMix = false;
        _manualAfterTransition = null;
        for (var attempts = 0; attempts < _queue.Tracks.Count; attempts++)
        {
            var track = _queue.Tracks[index];
            if (!track.IsMissing && File.Exists(track.AudioPath))
            {
                try
                {
                    using (AppLog.Time($"Трек загружен «{track.Title}» ({track.Format})"))
                        _service.Load(track.AudioPath, Tag(index, track), Segment(track).Start, Segment(track).End, GainFor(track), waitForOutput: false);
                    _prepared = null;
                    _loadedTrack = track;
                    _service.Play();
                    _queue.MoveTo(index);
                    AppLog.Info($"Играет: {track.FilePath} — вывод: {_service.OutputDeviceName}");
                    OnTrackChanged(track, origin);
                    return;
                }
                catch (Exception ex)
                {
                    AppLog.Error($"Не удалось воспроизвести {track.FilePath}", ex);
                    Message?.Invoke(L.F("Не удалось воспроизвести «{0}»: {1}", track.Title, ex.Message));
                }
            }
            else
            {
                AppLog.Warn($"Пропущен (файла нет): {track.FilePath}");
            }
            _queue.MoveTo(index);
            var next = step > 0 ? _queue.NextIndex(automatic: false) : _queue.PreviousIndex();
            if (next is not { } n || n == index) break;
            index = n;
        }
        _service.Stop();
        Changed?.Invoke();
    }

    private void Advance(bool automatic)
    {
        if (automatic && IsFading) { Stop(); return; } // трек кончился раньше фейда: следующий не вступает
        if (automatic && StopsAtTrackEnd)
        {
            AppLog.Info("Трек доигран — «Не переходить к следующему»: остановка");
            _service.Stop();
            Changed?.Invoke();
            SaveSnapshot();
            return;
        }
        if (_queue.NextIndex(automatic) is { } next)
        {
            _queue.MoveTo(next);
            PlayIndex(next, +1, automatic ? "queue" : "manual");
        }
        else
        {
            // Конец очереди: остановка на начале последнего трека, как на Mac.
            _service.Stop();
            Changed?.Invoke();
            SaveSnapshot();
        }
    }

    /// <summary>Зазвучал заранее открытый трек (переход без паузы).</summary>
    private void OnTrackStarted(object? tag)
    {
        if (!Equals(_service.CurrentTag, tag) || tag is not (int index, long id)) return;
        if (index >= _queue.Tracks.Count || _queue.Tracks[index].Id != id)
            index = _queue.Tracks.ToList().FindIndex(t => t.Id == id);
        if (index < 0) return;
        _queue.MoveTo(index);
        OnTrackChanged(_queue.Tracks[index], "queue", "gapless");
    }

    private void OnTrackChanged(Track track, string origin = "manual", string? mixMode = null)
    {
        _loadedTrack = track;
        ReloadCues();
        BeginSession(track, origin, mixMode);
        LoadWaveform(track);
        PrepareNext();
        Changed?.Invoke();
        SaveSnapshot();
    }

    /// <summary>Очередь поменялась — следующий трек открыть заново (без паузы между треками).</summary>
    private void QueueChanged()
    {
        PrepareNext();
        Changed?.Invoke();
    }

    private void PrepareNext()
    {
        if (!_service.IsLoaded) return;
        _service.ClearNext();
        // С автосведением следующий трек вступает переходом во второй деке, а не вплотную.
        // «Без паузы между треками» выключено — следующий трек открывается после конца текущего (как на Mac).
        if (_automix.IsEnabled || StopsAtTrackEnd || !_gapless || IsFading) return;
        if (_queue.PeekNextIndex() is not { } next) return;
        var track = _queue.Tracks[next];
        if (track.IsMissing || !File.Exists(track.AudioPath)) return; // переход сделает Advance с пропуском
        try { _service.QueueNext(track.AudioPath, Tag(next, track), Segment(track).Start, Segment(track).End, GainFor(track)); }
        catch (Exception ex) { AppLog.Warn($"Следующий трек не открыт заранее ({track.FilePath}): {ex.Message}"); }
    }

    private sealed record WaveKey(long Id, string Path, double? Start, double? End);
    private (WaveKey Key, float[] Levels)? _nextWave;
    private (WaveKey Key, CancellationTokenSource Cancel)? _nextWaveBuild;
    /// <summary>Волны строятся по одной: две сразу отнимают диск и процессор у звука на слабом компьютере.</summary>
    private readonly object _waveGate = new();

    private WaveKey WaveKeyOf(Track track)
    {
        var (start, end) = Segment(track);
        return new WaveKey(track.Id, track.AudioPath, start, end);
    }

    /// <summary>Волна нового трека, пока идёт переход; null — перехода нет или волна ещё строится.</summary>
    internal IncomingWave? Incoming
    {
        get
        {
            if (_prepared is not { } p || _nextWave is not { } wave || wave.Key.Id != p.Track.Id) return null;
            if (_service.TransitionProgress is not { } mix || _service.IncomingPosition is not { } at || at.Duration <= TimeSpan.Zero) return null;
            return new IncomingWave(wave.Levels, at.Position / at.Duration, mix);
        }
    }

    /// <summary>Волна следующего трека — заранее: видна уже во время перехода, а не после него (отчёт 6ec836).</summary>
    private void PrepareWaveform(Track track)
    {
        var key = WaveKeyOf(track);
        if (_nextWave?.Key == key || _nextWaveBuild?.Key == key) return;
        _nextWaveBuild?.Cancel.Cancel();
        var cts = new CancellationTokenSource();
        _nextWaveBuild = (key, cts);
        BuildWaveform(key, cts.Token, levels =>
        {
            _nextWaveBuild = null;
            _nextWave = (key, levels);
        }, () => { if (_nextWaveBuild?.Key == key) _nextWaveBuild = null; });
    }

    private void LoadWaveform(Track track)
    {
        _waveformCts?.Cancel();
        var cts = _waveformCts = new CancellationTokenSource();
        var key = WaveKeyOf(track);
        if (_nextWave is { } ready && ready.Key == key)
        {
            CurrentWaveform = ready.Levels;
            WaveformChanged?.Invoke(ready.Levels);
            return;
        }
        // Включили другой трек — волна «следующего» больше не нужна; строится как раз этот — дождёмся её из кэша.
        if (_nextWaveBuild is { } other && other.Key != key) { other.Cancel.Cancel(); _nextWaveBuild = null; }
        CurrentWaveform = null;
        WaveformChanged?.Invoke(null);
        BuildWaveform(key, cts.Token, levels =>
        {
            if (CurrentTrack?.Id != key.Id) return;
            CurrentWaveform = levels;
            WaveformChanged?.Invoke(levels);
        });
    }

    /// <summary>
    /// Отдельный поток, по одной волне за раз. Приоритет обычный: пониженный останавливал бы звук на сборке мусора
    /// (<see cref="BackgroundThreads"/>). Ответ — в потоке окна.
    /// </summary>
    private void BuildWaveform(WaveKey key, CancellationToken ct, Action<float[]> done, Action? failed = null) =>
        new Thread(() =>
        {
            try
            {
                float[] levels;
                lock (_waveGate)
                {
                    ct.ThrowIfCancellationRequested();
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var cached = _waveforms.IsCached(key.Path, start: key.Start, end: key.End);
                    levels = _waveforms.Get(key.Path, ct: ct, start: key.Start, end: key.End).Levels;
                    if (!cached) AppLog.Info($"Волна построена: {Path.GetFileName(key.Path)} — {watch.ElapsedMilliseconds} мс");
                }
                Dispatcher.UIThread.Post(() => { if (!ct.IsCancellationRequested) done(levels); });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Warn($"Волна не построена ({key.Path}): {ex.Message}");
                if (failed != null) Dispatcher.UIThread.Post(failed);
            }
        }) { IsBackground = true, Name = "DONSKIKH waveform" }.Start();

    public void Dispose()
    {
        _disposed = true;
        // Карту выбрали, а она ещё не ответила: выбор запоминается. Не откроется при запуске — звук пойдёт на системную.
        if (_selecting > 0)
        {
            Persist(KeyDevice, PreferredDevice ?? "");
            Persist(KeyChannelPair, ChannelPair.ToString(CultureInfo.InvariantCulture));
        }
        _mixRequest++;
        _manualAfterTransition = null;
        DisposePreview();
        _nextWaveBuild?.Cancel.Cancel();
        AppLog.Info($"Выход, звук до закрытия: {_service.DescribeSound()}");
        _service.FadeOutForExit(TimeSpan.FromMilliseconds(300));
        FinishSession(synchronously: true);
        _saveTimer.Stop();
        _mixTimer.Stop();
        _waveformCts?.Cancel();
        _service.Dispose();
        AppLog.Info($"Выход, звук закрыт: {_service.DescribeSound()}");
    }
}

using Avalonia.Threading;
using Donskikh.Audio;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Предпрослушка (Mac 1.1.14): звук — в устройство и пару каналов из настроек; «как основной выход» (или то же
/// устройство и пара) — основной трек на время прослушки на паузе и потом продолжает с того же места.
/// </summary>
public sealed partial class PlayerController
{
    private const string KeyPreviewDevice = "win.previewDevice", KeyPreviewPair = "win.previewPair";
    private PreviewEngine? _preview;
    private bool _mainPausedForPreview;
    /// <summary>Файл, который сейчас в деке прослушки: остановленная держит его открытым, даже если следующая не началась.</summary>
    private string? _previewLoaded;
    private string? _previewDevice;
    private int _previewPair;
    /// <summary>Номер последней команды прослушки: открытие прежней, закончившись, её уже не включает.</summary>
    private volatile int _previewRequest;
    /// <summary>Прослушка звучит (а не ещё открывается).</summary>
    private volatile bool _previewRunning;
    private double _previewFrom;

    /// <summary>Играет прослушка этого трека (null — нет).</summary>
    public long? PreviewTrackId { get; private set; }
    /// <summary>Пока карта и файл открываются — место, с которого прослушка начнётся.</summary>
    /// <summary>Прослушка звучит; держит ли её дека файл открытым (для проверок).</summary>
    internal bool PreviewIsRunning => _previewRunning;
    internal bool PreviewHoldsFile => _preview?.HoldsFile == true;

    public double PreviewPosition => _previewRunning ? _preview!.Position : PreviewTrackId != null ? _previewFrom : 0;
    public event Action? PreviewChanged;

    /// <summary>Устройство прослушки (null — как основной выход) и пара каналов.</summary>
    public string? PreviewDevice
    {
        get => _previewDevice;
        set
        {
            var device = string.IsNullOrEmpty(value) ? null : value;
            if (device == _previewDevice) return;
            _previewDevice = device;
            Persist(KeyPreviewDevice, device ?? "");
            PreviewPair = 0; // пара — у каждой карты своя (как на Mac): у новой карты 3–4 может и не быть
        }
    }

    public int PreviewPair
    {
        get => _previewPair;
        set { _previewPair = Math.Max(0, value); Persist(KeyPreviewPair, _previewPair.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
    }

    private void LoadPreviewSettings(string? device, string? pair)
    {
        _previewDevice = string.IsNullOrEmpty(device) ? null : device;
        _previewPair = int.TryParse(pair, out var p) ? Math.Max(0, p) : 0;
    }

    /// <summary>Прослушка идёт туда же, куда основной звук: звучащая — по открытым выходам, до начала — по настройкам.</summary>
    public bool PreviewSharesMainOutput =>
        _previewRunning ? _preview!.SharesMain : _previewDevice is not { } device || _service.OutputRoute == (device, _previewPair);

    /// <summary>
    /// Прослушать <paramref name="track"/> с <paramref name="time"/> (секунды трека). Возвращается сразу: карта и файл
    /// открываются в фоне, основной трек до готовности прослушки играет.
    /// </summary>
    public void StartPreview(Track track, double time) => _ = StartPreviewAsync(track, time);

    internal async Task StartPreviewAsync(Track track, double time)
    {
        var request = ++_previewRequest;
        var mainWasPlaying = IsPlaying;
        var mainTrack = LoadedTrack?.Id;
        _previewRunning = false;
        _previewFrom = time;
        _previewFile = track.AudioPath;
        PreviewTrackId = track.Id;
        _service.WatchDevices = true;
        try
        {
            var preview = _preview ??= CreatePreview();
            preview.Stop();
            PreviewChanged?.Invoke();
            var cue = track.IsCueTrack;
            await preview.PrepareAsync(_previewDevice, _previewPair, track.AudioPath, cue ? track.CueStart : null, cue ? track.CueEnd : null,
                GainFor(track), () => request != _previewRequest);
            if (request != _previewRequest) return;
            // Решение — по выходам, которые открылись на самом деле, а не по настройкам и прошлому списку устройств.
            if (preview.SharesMain && IsPlaying)
            {
                if (!mainWasPlaying || mainTrack != LoadedTrack?.Id)
                {
                    // Пока прослушка открывалась, человек включил основной трек (или другой): он и остаётся.
                    StopPreview();
                    return;
                }
                _service.Pause();
                _mainPausedForPreview = true;
                Changed?.Invoke();
            }
            AppLog.Info($"Прослушка: «{track.DisplayTitle}», с {time:0} с → {(preview.OpenedRoute is { } o ? $"{o.Name}, каналы {2 * o.Pair + 1}–{2 * o.Pair + 2}" : "выход закрыт")}{(_mainPausedForPreview ? ", основной трек на паузе" : "")}");
            preview.Volume = Volume;
            preview.PlayPrepared(time);
            _previewLoaded = track.AudioPath;
            _previewRunning = true;
            PreviewChanged?.Invoke();
        }
        catch (OperationCanceledException) { /* выход из программы */ }
        catch (Exception ex)
        {
            AppLog.Error("Предпрослушка не началась", ex);
            if (request != _previewRequest) return;
            Message?.Invoke(L.F("Предпрослушка не включилась: {0}", ex.Message));
            PreviewDidEnd();
        }
    }

    private void PostPreviewCheck()
    {
        if (_previewRunning) Dispatcher.UIThread.Post(CheckPreviewRoute);
    }

    /// <summary>Карта прослушки пропала или сменилась — прослушка не «играет» в пустоту или в колонки зала, а останавливается.</summary>
    private void CheckPreviewRoute()
    {
        if (!_previewRunning || _disposed || !_preview!.RouteIsLost()) return;
        AppLog.Info($"Прослушка остановлена: выход стал другим ({(_preview.OpenedRoute is { } o ? $"{o.Name}, каналы {2 * o.Pair + 1}–{2 * o.Pair + 2}" : "закрыт")})");
        StopPreview();
        Message?.Invoke(L.T("Прослушка остановлена: звуковое устройство отключилось или сменилось."));
    }

    public void StopPreview()
    {
        using var uiStep = UiSteps.Enter("Прослушка: стоп");
        _previewRequest++;
        _preview?.Stop();
        PreviewDidEnd();
    }

    private PreviewEngine CreatePreview()
    {
        var engine = new PreviewEngine(_service);
        // «Доиграла» от прежней прослушки, пришедшее после старта новой, новую не останавливает (аудит 01.12).
        engine.Finished += () => Dispatcher.UIThread.Post(() => { if (_previewRunning && _preview?.IsPlaying != true) PreviewDidEnd(); });
        return engine;
    }

    /// <summary>Прослушка закончилась: основной трек — дальше с того же места.</summary>
    private void PreviewDidEnd()
    {
        PreviewTrackId = null;
        _previewRunning = false;
        _service.WatchDevices = false;
        PreviewChanged?.Invoke();
        if (!_mainPausedForPreview) return;
        _mainPausedForPreview = false;
        if (_service.IsLoaded && !_service.IsPlaying) { _service.Play(); Changed?.Invoke(); }
    }

    /// <summary>Прослушка закрывается в той же очереди, что и основной вывод: ждёт её уже он (и не дольше своего срока).</summary>
    private void DisposePreview()
    {
        _previewRequest++;
        _previewRunning = false;
        _ = _preview?.CloseAsync();
    }

    // ── Прослушка из списка (0.22.0, как на Mac 1.1.15) ───────────────────────

    /// <summary>Значок наушников: играет этот трек — стоп, иначе прослушка с дропа.</summary>
    public void TogglePreview(Track track)
    {
        using var uiStep = UiSteps.Enter("Прослушка: вкл/выкл");
        if (PreviewTrackId == track.Id) { StopPreview(); return; }
        if (track.IsMissing || track.Duration <= 0) return;
        StartPreview(track, Core.Player.PreviewStart.Time(track));
    }

    /// <summary>Прослушка с доли <paramref name="fraction"/> длины трека — щелчок по мини-волне.</summary>
    public void PreviewAt(Track track, double fraction)
    {
        using var uiStep = UiSteps.Enter("Прослушка: место");
        if (track.IsMissing || track.Duration <= 0) return;
        StartPreview(track, Core.Player.PreviewStart.AtFraction(track, fraction));
    }

    /// <summary>
    /// Основной плеер снова заиграл по своей команде (Mac §101): на общем выходе два потока вместе не звучат —
    /// прослушка снимается, основной трек ею больше не возобновляется.
    /// </summary>
    public void MainStartedPlaying()
    {
        using var uiStep = UiSteps.Enter("Прослушка: основной заиграл");
        if (!IsPlaying) return;
        _mainPausedForPreview = false; // музыка снова играет: дальше её пауза — человека, прослушка её не снимет
        if (!_previewRunning || !PreviewSharesMainOutput) return;
        StopPreview();
    }

    private readonly SemaphoreSlim _rowWaveGate = new(1, 1);

    /// <summary>
    /// Волна строки (вид «Отбор», полоса прослушки): из кэша волн, нет — строится в фоне по одной за раз, чтобы не
    /// отнимать время у звука. null — файл не прочитать.
    /// </summary>
    public async Task<float[]?> RowWaveformAsync(Track track, CancellationToken ct = default)
    {
        if (track.IsMissing) return null;
        var path = track.AudioPath;
        // Весь трек (у трека CUE — его отрезок): доля волны = доля длины трека, как место прослушки.
        double? start = track.IsCueTrack ? track.CueStart : null, end = track.IsCueTrack ? track.CueEnd : null;
        try
        {
            // Проверка кэша читает диск (дата и размер файла) — не в потоке окна: в таблице строк много.
            if (await Task.Run(() => _waveforms.IsCached(path, start: start, end: end), ct))
                return await Task.Run(() => _waveforms.Get(path, ct: ct, start: start, end: end).Levels, ct);
            await _rowWaveGate.WaitAsync(ct);
            try { return await Task.Run(() => _waveforms.Get(path, ct: ct, start: start, end: end).Levels, ct); }
            finally { _rowWaveGate.Release(); }
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            AppLog.Warn($"Волна строки не построена ({Path.GetFileName(path)}): {ex.Message}");
            return null;
        }
    }
}

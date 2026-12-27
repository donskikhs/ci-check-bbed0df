using Avalonia.Controls;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Фоновый анализ BPM, тональности и сетки долей: запуск, прогресс в строке состояния, обновление списков.</summary>
public partial class MainWindow
{
    /// <summary>Анализировать новые треки автоматически (как настройка «autoAnalyze» на Mac, по умолчанию включено).</summary>
    internal const string AutoAnalyzeSettingKey = "win.autoAnalyze";

    private AnalysisService? _analysis;
    private bool _autoAnalyze = true;
    private bool _analysisReloadQueued;
    private readonly HashSet<long> _analyzedPending = [];
    private DateTime _lastAnalysisReload;

    /// <summary>Играющий трек и ближайшие за ним — для анализа вне очереди. Список меняет окно, читает поток анализа.</summary>
    private volatile IReadOnlyList<Track> _soonPlaying = [];

    private void NoteSoonPlaying() =>
        _soonPlaying = _player?.CurrentTrack is { } current ? [current, .. _player.UpNext(5)] : [];

    internal AnalysisService? Analysis => _analysis;

    private void SetupAnalysis()
    {
        if (_library == null || _analysis != null) return;
        _analysis = new AnalysisService(_library) { IsMusicPlaying = () => _player?.IsPlaying == true, Upcoming = () => _soonPlaying };
        _analysis.ProgressChanged += p => Dispatcher.UIThread.Post(() => ShowAnalysisProgress(p));
        _analysis.TracksAnalyzed += ids => Dispatcher.UIThread.Post(() => { _analyzedPending.UnionWith(ids); QueueAnalysisReload(); });
        SetupQuality();
        AnalysisStopButton.Click += (_, _) => SetAutoAnalyze(false);
        _ = LoadAutoAnalyzeAsync();
    }

    private async Task LoadAutoAnalyzeAsync()
    {
        if (_library == null) return;
        _autoAnalyze = await _library.Run(r => r.Setting(AutoAnalyzeSettingKey)) != "0";
    }

    internal bool AutoAnalyze => _autoAnalyze;

    /// <summary>
    /// Выключатель фонового анализа (чат 26.12: «на мероприятии разгрузить плеер»). Выключили — останавливается и тот, что
    /// идёт; сделанное сохранено, после включения продолжит с того же места.
    /// </summary>
    internal void SetAutoAnalyze(bool value)
    {
        if (_autoAnalyze == value && (value || _analysis?.IsRunning != true)) return;
        _autoAnalyze = value;
        _ = _library?.Run(r => r.SetSetting(AutoAnalyzeSettingKey, value ? "1" : "0"));
        AppLog.Info(value ? "Анализ библиотеки включён" : "Анализ библиотеки выключен");
        if (value) StartAnalysisIfEnabled();
        else _analysis?.Cancel();
        StatusText.Text = value ? L.T("Анализ библиотеки включён") : AnalysisOffText;
    }

    internal static string AnalysisOffText => L.T("Анализ библиотеки выключен. Включить: «Медиатека» → «Анализировать библиотеку».");

    private void StartAnalysisIfEnabled()
    {
        if (_analysis == null || !_autoAnalyze || _closing) return;
        NoteSoonPlaying();
        _analysis.AnalyzePending();
    }

    private async Task ReanalyzeAsync(IReadOnlyList<Track> tracks)
    {
        if (_analysis == null) return;
        var ids = tracks.Where(t => !t.IsMissing).Select(t => t.Id).ToList();
        await _analysis.ReanalyzeAsync(ids);
        StatusText.Text = ids.Count == 1
            ? L.F("«{0}» будет проанализирован заново.", tracks[0].Title)
            : L.F("Будет проанализировано заново: {0}.", Plural(ids.Count, "трек", "трека", "треков"));
    }

    /// <summary>Ход анализа, показанный сейчас; null — анализ не идёт. Его же показывает средний плеер.</summary>
    internal AnalysisService.Progress? AnalysisShown { get; private set; }
    internal event Action? AnalysisShownChanged;

    internal void ShowAnalysisProgress(AnalysisService.Progress? p)
    {
        AnalysisShown = p;
        AnalysisBox.IsVisible = AnalysisStopButton.IsVisible = p != null; // результаты уже пришли через TracksAnalyzed
        if (p != null)
        {
            NoteSoonPlaying();
            var (text, tip) = AnalysisLine(p, L.T("Анализ BPM и тональности: {0} из {1}"));
            AnalysisText.Text = text;
            ToolTip.SetTip(AnalysisBox, tip);
            ShowOn(AnalysisBar, p);
        }
        AnalysisShownChanged?.Invoke();
    }

    /// <param name="counted">Переведённая строка с местами {0} — готово и {1} — всего.</param>
    internal (string Text, string Tip) AnalysisLine(AnalysisService.Progress p, string counted) =>
        _analysis?.IsWaitingForMemory == true
            ? (L.T("Анализ ждёт паузы: мало памяти"),
               L.T("На компьютере мало свободной памяти. Анализ продолжится, когда музыка остановится или память освободится."))
            : (string.Format(Ru, counted, p.Processed.ToString("N0", Ru), p.Total.ToString("N0", Ru)) + LeftText(p.Left),
               L.F("Анализ BPM, тональности и сетки долей идёт в фоне.\nСейчас: {0}", p.Title));

    internal static void ShowOn(ProgressBar bar, AnalysisService.Progress p)
    {
        bar.Maximum = Math.Max(1, p.Total);
        bar.Value = p.Processed;
    }

    /// <summary>« · ещё около 11 ч» — у медиатеки в тысячи треков анализ идёт часами, и это должно быть видно сразу.</summary>
    internal static string LeftText(TimeSpan? left) => left switch
    {
        { TotalMinutes: >= 90 } l => " · " + L.F("ещё около {0} ч", Math.Round(l.TotalHours).ToString("0", Ru)),
        { TotalMinutes: >= 1 } l => " · " + L.F("ещё около {0} мин", Math.Round(l.TotalMinutes).ToString("0", Ru)),
        _ => "",
    };

    /// <summary>
    /// Строки проанализированных треков обновляются на месте не чаще раза в 1,5 с — медиатека целиком не перечитывается
    /// (как на Mac 1.1.6–1.1.7: окно не подтормаживает во время фонового анализа).
    /// </summary>
    private void QueueAnalysisReload()
    {
        if (_analysisReloadQueued || _closing) return;
        _analysisReloadQueued = true;
        var wait = TimeSpan.FromSeconds(1.5) - (DateTime.UtcNow - _lastAnalysisReload);
        DispatcherTimer.RunOnce(() => _ = ReloadAfterAnalysisAsync(), wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(1));
    }

    private async Task ReloadAfterAnalysisAsync()
    {
        _analysisReloadQueued = false;
        if (_closing) return;
        _lastAnalysisReload = DateTime.UtcNow;
        var ids = _analyzedPending.ToList();
        _analyzedPending.Clear();
        await RefreshTracksAsync(ids, duringAnalysis: true);
    }
}

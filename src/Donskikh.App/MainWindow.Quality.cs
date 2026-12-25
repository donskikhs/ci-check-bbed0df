using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Sound;

namespace Donskikh.App;

/// <summary>
/// Проверка качества по спектру (Mac 1.1.16–1.1.17): пункты контекстного меню, колонка «Качество», ход с кнопкой
/// «Остановить» в шапке, галочка «Проверять качество при анализе». Работа — <see cref="QualityCheckService"/>.
/// </summary>
public partial class MainWindow
{
    internal const string QualityColumn = "quality";
    internal const string QualityDuringAnalysisSettingKey = "win.checkQualityDuringAnalysis";

    private QualityCheckService? _quality;
    private bool _qualityDuringAnalysis;
    /// <summary>Уже отданные в проверку за этот анализ: каждый трек идёт в неё один раз.</summary>
    private readonly HashSet<long> _qualityRequested = [];
    private StackPanel? _qualityProgress;
    private TextBlock? _qualityText;

    internal QualityCheckService? Quality => _quality;
    internal StackPanel? QualityProgress => _qualityProgress;

    private void SetupQuality()
    {
        if (_library == null || _quality != null) return;
        _quality = new QualityCheckService(_library);
        BuildQualityProgress(_quality);
        _quality.ProgressChanged += p => Dispatcher.UIThread.Post(() => ShowQualityProgress(p));
        // Строки — тем же накоплением, что после анализа: не чаще раза в 1,5 с.
        _quality.TrackChecked += id => Dispatcher.UIThread.Post(() => { _analyzedPending.Add(id); QueueAnalysisReload(); });
        _quality.Finished += s => Dispatcher.UIThread.Post(() => ShowQualitySummary(s));
        _analysis!.TracksAnalyzed += ids => Dispatcher.UIThread.Post(() => CheckQualityAfterAnalysis(ids));
        _analysis.ProgressChanged += p => { if (p == null) Dispatcher.UIThread.Post(_qualityRequested.Clear); };
        _ = LoadQualitySettingAsync();
    }

    private async Task LoadQualitySettingAsync()
    {
        if (_library != null) _qualityDuringAnalysis = await _library.Run(r => r.Setting(QualityDuringAnalysisSettingKey)) == "1";
    }

    /// <summary>«Проверять качество при анализе» — по умолчанию выключено (решение автора).</summary>
    internal bool QualityDuringAnalysis => _qualityDuringAnalysis;

    internal void SetQualityDuringAnalysis(bool value)
    {
        _qualityDuringAnalysis = value;
        if (value) _quality?.ResumeAutomatic();
        _ = _library?.Run(r => r.SetSetting(QualityDuringAnalysisSettingKey, value ? "1" : "0"));
    }

    private void CheckQualityAfterAnalysis(IReadOnlyList<long> ids)
    {
        if (!_qualityDuringAnalysis || _closing) return;
        _quality?.CheckUnchecked(ids.Where(_qualityRequested.Add).ToList());
    }

    // ── Меню ──────────────────────────────────────────────────────────────────

    private void AddQualityItems(ItemsControl menu, IReadOnlyList<Track> tracks)
    {
        var present = tracks.Where(t => !t.IsMissing).ToList();
        AddItem(menu, tracks.Count > 1 ? L.T("Проверить качество выбранных") : L.T("Проверить качество"),
            () => _quality?.Check(present.Select(t => t.Id)), enabled: _quality is { IsRunning: false } && present.Count > 0);
        if (menu.Items[^1] is MenuItem item)
            ToolTip.SetTip(item, L.T("Где кончается спектр: настоящее ли качество у файла или он перекодирован из худшего. Итог — в колонке «Качество»."));
        if (tracks.Count == 1 && present.Count == 1) AddItem(menu, L.T("Спектр…"), () => ShowSpectrum(present[0]));
    }

    internal SpectrumWindow ShowSpectrum(Track track)
    {
        var window = new SpectrumWindow(track);
        window.Show(WindowOwner.Visible(this));
        return window;
    }

    // ── Ход ───────────────────────────────────────────────────────────────────

    /// <summary>Ход — в шапке рядом со строкой анализа. Кнопка — перед текстом: в узком окне обрезается конец строки, а не она.</summary>
    private void BuildQualityProgress(QualityCheckService quality)
    {
        var stop = new Button { Classes = { "transport" }, Padding = new Thickness(4), Content = new TextBlock { Text = "✕", FontSize = 11 } };
        ToolTip.SetTip(stop, L.T("Остановить проверку качества"));
        Avalonia.Automation.AutomationProperties.SetName(stop, L.T("Остановить проверку качества"));
        stop.Click += (_, _) => quality.Cancel();
        _qualityText = new TextBlock { FontSize = 12, Foreground = AnalysisText.Foreground, VerticalAlignment = VerticalAlignment.Center };
        _qualityProgress = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, IsVisible = false, VerticalAlignment = VerticalAlignment.Center,
            Children = { stop, _qualityText },
        };
        if (AnalysisText.Parent is Panel header) header.Children.Insert(header.Children.IndexOf(AnalysisText) + 1, _qualityProgress);
    }

    private void ShowQualityProgress(QualityCheckService.Progress? p)
    {
        if (_qualityProgress == null || _qualityText == null) return;
        _qualityProgress.IsVisible = p != null;
        if (p == null) return;
        _qualityText.Text = $"{L.T("Проверка качества")}: {L.F("{0} из {1}", p.Processed.ToString("N0", Ru), p.Total.ToString("N0", Ru))}";
        ToolTip.SetTip(_qualityText, p.Title);
    }

    /// <summary>Итог — в строку состояния, если проверяли по команде: колонка «Качество» по умолчанию скрыта.</summary>
    private void ShowQualitySummary(QualityCheckService.Summary s)
    {
        if (!s.ByCommand || _closing || s.Checked + s.Failed + s.Unavailable + s.Changed == 0) return;
        var skipped = s.Failed + s.Unavailable + s.Changed;
        StatusText.Text = L.F("Качество проверено: {0}, подозрительных: {1}. Итог — в колонке «Качество».", s.Checked, s.Suspicious)
                          + (skipped > 0 ? " " + L.F("Не проверено: {0}.", skipped) : "");
    }

    // ── Колонка ───────────────────────────────────────────────────────────────

    private static IDataTemplate QualityTemplate() => new FuncDataTemplate<TrackRow>((_, _) =>
    {
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        // Подсказка — на всей ячейке, а не только над буквами.
        var cell = new Border { Background = Brushes.Transparent, Child = text };
        cell.DataContextChanged += (_, _) =>
        {
            var track = (cell.DataContext as TrackRow)?.Track;
            text.Text = track?.QualityText;
            var help = track == null ? "" : QualityDisplay.Help(track);
            ToolTip.SetTip(cell, help.Length > 0 ? help : null);
            Avalonia.Automation.AutomationProperties.SetName(text, help.Length > 0 ? $"{text.Text}. {help}" : "");
            // «Настоящее» — обычным цветом строки (у играющей и выделенной он свой).
            if (track?.Quality?.Verdict == QualityVerdict.Suspicious) text.Foreground = SpectrumWindow.SuspiciousBrush;
            else if (track?.Quality?.Verdict == QualityVerdict.Unknown) text.Foreground = (IBrush?)Application.Current?.FindResource("TextSecondary");
            else text.ClearValue(TextBlock.ForegroundProperty);
        };
        return cell;
    });

    internal bool QualityColumnOn => !_hiddenColumns.Contains(QualityColumn);

    internal void SetQualityColumn(bool on)
    {
        if (on) _hiddenColumns.Remove(QualityColumn); else _hiddenColumns.Add(QualityColumn);
        ApplyColumnVisibility();
        SaveColumns();
    }

    // ── Обход окон ────────────────────────────────────────────────────────────

    /// <summary>
    /// Снимки для <c>--ui-tour</c>: колонка с разными итогами и окно «Спектр» с «320», сделанным из 128. Итоги колонки —
    /// только на экране, в медиатеку не пишутся; звук для окна — синтетический.
    /// </summary>
    private async Task TourQualityAsync(Func<Window, string, Task> shot)
    {
        var (rows, shown) = (_rows, QualityColumnOn);
        QualityResult?[] samples =
        [
            new(QualityVerdict.Genuine, 20_300, 320), new(QualityVerdict.Suspicious, 16_100, 128), new(QualityVerdict.Genuine, 18_900, 192),
            new(QualityVerdict.Genuine), new(QualityVerdict.Unknown), null,
        ];
        _rows = rows.Select((r, i) => r with { Track = r.Track with { Quality = samples[i % samples.Length] } }).ToList();
        SetQualityColumn(true);
        ApplyView();
        await shot(this, "quality-column");
        _rows = rows;
        SetQualityColumn(shown);
        ApplyView();

        var track = new Track { FilePath = "demo.mp3", Title = "Upconverted Song", Artist = "Test Artist", Format = "MP3", Bitrate = 320_000, SampleRate = 44_100 };
        var report = await Task.Run(() => SpectrumWindow.Report.Demo(track));
        var window = new SpectrumWindow(track, report);
        window.Show(WindowOwner.Visible(this));
        await shot(window, "spectrum");
        window.Close();
    }
}

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Ход анализа в среднем плеере: сколько готово, сколько ждать, шкала и остановка (чат 27.12: добавили папку, а когда можно
/// расставить hot cue — не видно). Строки нет, пока анализ не идёт.
/// </summary>
public sealed partial class CompactPlaylistPanel
{
    private readonly TextBlock _analysisText = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = CompactIcons.Secondary };
    private readonly ProgressBar _analysisBar = new() { Height = 3, MinHeight = 3, MinWidth = 0 };
    private readonly DockPanel _analysisRow = new() { LastChildFill = true, IsVisible = false, Background = Brushes.Transparent };

    internal bool AnalysisIsShown => _analysisRow.IsVisible;
    internal string AnalysisText => _analysisText.Text ?? "";
    internal ProgressBar AnalysisBar => _analysisBar;
    internal Button AnalysisStop { get; private set; } = null!;

    private DockPanel BuildAnalysisRow()
    {
        AnalysisStop = CompactIcons.Button(CompactIcons.Clear, L.T("Остановить анализ, чтобы разгрузить компьютер. Сделанное сохранится."), () =>
        {
            _main.SetAutoAnalyze(false);
            ShowNote(MainWindow.AnalysisOffText);
        }, 12);
        AutomationProperties.SetName(AnalysisStop, L.T("Остановить"));
        DockPanel.SetDock(AnalysisStop, Dock.Right);
        _analysisRow.Children.Add(AnalysisStop);
        _analysisRow.Children.Add(new StackPanel
        {
            Spacing = 3, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Children = { _analysisText, _analysisBar },
        });
        AttachedToVisualTree += (_, _) => { _main.AnalysisShownChanged += ShowAnalysis; ShowAnalysis(); };
        DetachedFromVisualTree += (_, _) => _main.AnalysisShownChanged -= ShowAnalysis; // окно закрыли — главное его не держит
        return _analysisRow;
    }

    private void ShowAnalysis()
    {
        var p = _main.AnalysisShown;
        _analysisRow.IsVisible = p != null;
        if (p == null) return;
        var (text, tip) = _main.AnalysisLine(p, L.T("Анализ: {0} из {1}"));
        _analysisText.Text = text;
        ToolTip.SetTip(_analysisRow, tip);
        MainWindow.ShowOn(_analysisBar, p);
    }
}

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Ход анализа: сколько готово, сколько ждать, шкала и остановка (чат 27.12: добавили папку, а когда можно расставить hot cue —
/// не видно). Одна на главное окно (низ боковой панели: в шапке обрезались время и кнопка) и средний плеер. Не идёт — не видна.
/// </summary>
internal sealed class AnalysisStrip : DockPanel
{
    private readonly MainWindow _main;
    private readonly TextBlock _text = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxLines = 2, Foreground = CompactIcons.Secondary };

    internal ProgressBar Bar { get; } = new() { Height = 3, MinHeight = 3, MinWidth = 0 };
    internal Button Stop { get; }
    internal string Text => _text.Text ?? "";

    /// <param name="stopped">После остановки кнопкой — например, сказать, где включить снова.</param>
    public AnalysisStrip(MainWindow main, Action? stopped = null)
    {
        _main = main;
        IsVisible = false;
        Background = Brushes.Transparent; // подсказка — на всей строке
        Stop = CompactIcons.Button(CompactIcons.Clear, L.T("Остановить анализ, чтобы разгрузить компьютер. Сделанное сохранится."), () =>
        {
            main.SetAutoAnalyze(false);
            stopped?.Invoke();
        }, 12);
        Stop.Margin = new Thickness(6, 0, 0, 0);
        AutomationProperties.SetName(Stop, L.T("Остановить"));
        SetDock(Stop, Dock.Right);
        Children.Add(Stop);
        Children.Add(new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { _text, Bar } });
        AttachedToVisualTree += (_, _) => { main.AnalysisShownChanged += Show; Show(); };
        DetachedFromVisualTree += (_, _) => main.AnalysisShownChanged -= Show; // средний плеер закрыли — главное окно его не держит
    }

    private void Show()
    {
        var p = _main.AnalysisShown;
        IsVisible = p != null;
        if (p == null) return;
        var waiting = _main.Analysis?.IsWaitingForMemory == true;
        _text.Text = waiting
            ? L.T("Анализ ждёт паузы: мало памяти")
            : L.F("Анализ: {0} из {1}", p.Processed.ToString("N0", MainWindow.Ru), p.Total.ToString("N0", MainWindow.Ru)) 
              + (MainWindow.LeftText(p.Left) is { Length: > 0 } left ? " " + left.TrimStart().Replace(' ', '\u00A0') : ""); // перенос — перед «ещё», а не внутри
        ToolTip.SetTip(this, waiting
            ? L.T("На компьютере мало свободной памяти. Анализ продолжится, когда музыка остановится или память освободится.")
            : L.F("Анализ BPM, тональности и сетки долей идёт в фоне.\nСейчас: {0}", p.Title));
        Bar.Maximum = Math.Max(1, p.Total);
        Bar.Value = p.Processed;
    }
}

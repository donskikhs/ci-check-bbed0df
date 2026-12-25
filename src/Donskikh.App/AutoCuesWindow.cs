using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>«Расставить hot cue» (Mac 1.1.17): что будет сделано, галочка записи в теги Serato, ход, отмена и итог.</summary>
internal sealed class AutoCuesWindow : Window
{
    private readonly Func<bool, IProgress<int>, CancellationToken, Task<AutoCuesReport>> _place;
    private readonly CancellationTokenSource _cts = new();
    private readonly CheckBox _writeTags = new() { Content = L.T("Записать метки в теги Serato") };
    private readonly ProgressBar _progress = new() { IsVisible = false };
    private readonly StackPanel _result = new() { Spacing = 6, IsVisible = false };
    private readonly Button _cancel = new() { Content = L.T("Отмена"), IsCancel = true };
    private readonly Button _start = new() { Content = L.T("Расставить"), IsDefault = true };

    /// <summary>Итог (для проверок); null — ещё не закончено.</summary>
    internal AutoCuesReport? Report { get; private set; }

    /// <param name="writeTags">Сохранённое состояние галочки; <paramref name="writeTagsChanged"/> — запомнить новое.</param>
    /// <param name="place">Расстановка: писать ли теги, ход, отмена.</param>
    public AutoCuesWindow(int trackCount, bool writeTags, Action<bool> writeTagsChanged,
        Func<bool, IProgress<int>, CancellationToken, Task<AutoCuesReport>> place)
    {
        _place = place;
        Title = L.T("Расставить hot cue");
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        _progress.Maximum = Math.Max(trackCount, 1);
        _writeTags.IsChecked = writeTags;
        _writeTags.IsCheckedChanged += (_, _) => writeTagsChanged(_writeTags.IsChecked == true);
        _start.Classes.Add("accent");
        _start.Click += (_, _) => _ = RunAsync();
        _cancel.Click += (_, _) => Close();
        Closed += (_, _) => _cts.Cancel(); // «Отмена» и крестик — одно и то же: начатый трек дописывается, дальше не идём

        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = L.F("Треков: {0}", trackCount), Foreground = Brushes.Gray },
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = L.T("Метки встают на начала частей трека — вступление, брейк, подъём, дроп, концовка — по порядку, до 8 на трек. Ваши метки и метки из Serato не меняются: новые занимают только пустые пэды."),
                },
                _writeTags, _progress, _result,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _cancel, _start } },
            },
        };
    }

    internal async Task RunAsync()
    {
        if (Report != null) { Close(); return; }
        if (_progress.IsVisible) return;
        _writeTags.IsEnabled = _start.IsEnabled = false;
        _progress.IsVisible = true;
        try
        {
            var report = await _place(_writeTags.IsChecked == true, new Progress<int>(done => _progress.Value = done), _cts.Token);
            if (_cts.IsCancellationRequested) return;
            Report = report;
            Line(L.F("Поставлено меток: {0}, треков: {1}.", report.Placed, report.TracksWithNewCues));
            if (report.NotAnalyzed > 0)
                Line(L.F("Без частей трека (не проанализированы): {0}. Проанализируйте их заново и повторите.", report.NotAnalyzed), Brushes.Gray);
            if (report.NoFreePads > 0) Line(L.F("Все 8 пэдов уже заняты: {0}.", report.NoFreePads), Brushes.Gray);
            if (report.Unavailable > 0) Line(L.F("Файлы недоступны, метки Serato не прочитать — пропущено: {0}.", report.Unavailable), Brushes.Gray);
            if (report.Disputed > 0) Line(L.F("Метки изменены и в Serato, и в плеере: {0}. Файлы не тронуты — откройте трек и нажмите «≠» у меток.", report.Disputed), Brushes.Orange);
            if (report.TagWriteFailures > 0) Line(L.F("В теги не записались: {0}.", report.TagWriteFailures), Brushes.IndianRed);
        }
        catch (Exception ex)
        {
            // Медиатека закрылась или занята — окно не остаётся висеть с полосой хода.
            Core.AppLog.Error("Авто hot cue: расстановка прервана", ex);
            Report = new AutoCuesReport();
            Line(ex.Message, Brushes.IndianRed);
        }
        _progress.IsVisible = _cancel.IsVisible = false;
        _result.IsVisible = true;
        _start.Content = L.T("Готово");
        _start.IsCancel = _start.IsEnabled = true;
    }

    private void Line(string text, IBrush? color = null)
    {
        var line = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (color != null) line.Foreground = color;
        _result.Children.Add(line);
    }

    internal bool WriteTagsForTest { get => _writeTags.IsChecked == true; set => _writeTags.IsChecked = value; }
    internal string ResultTextForTest => string.Join("\n", _result.Children.OfType<TextBlock>().Select(t => t.Text));
}

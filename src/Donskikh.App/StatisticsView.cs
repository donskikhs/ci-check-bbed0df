using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core;
using Donskikh.Core.Mixing;

namespace Donskikh.App;

/// <summary>
/// Статистика прослушивания — как <c>StatisticsView</c> на Mac: итоги периода, прослушивания по дням, источник
/// запуска и переходы, темп и тональности, топ треков, исполнителей и альбомов; экспорт CSV, очистка истории.
/// </summary>
public sealed class StatisticsView : UserControl
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private readonly Func<StatisticsPeriod, Task<Statistics.Report>> _load;
    private readonly Func<StatisticsPeriod, Task> _exportCsv;
    private readonly Func<bool, Task> _clear;
    private readonly ComboBox _period = new() { ItemsSource = StatisticsPeriods.All.Select(p => L.T(p.Title())).ToList(), SelectedIndex = 1, Width = 140 };
    private readonly StackPanel _content = new() { Spacing = 18 };

    public StatisticsView(Func<StatisticsPeriod, Task<Statistics.Report>> load, Func<StatisticsPeriod, Task> exportCsv, Func<bool, Task> clear)
    {
        _load = load;
        _exportCsv = exportCsv;
        _clear = clear;
        var export = new Button { Content = L.T("Экспорт CSV…") };
        export.Click += async (_, _) => await _exportCsv(Period);
        var clearMenu = new MenuFlyout();
        foreach (var (title, reset) in new[] { (L.T("Только историю"), false), (L.T("Историю и счётчики"), true) })
        {
            var item = new MenuItem { Header = title };
            item.Click += async (_, _) =>
            {
                var text = reset
                    ? L.T("История и счётчики воспроизведений будут удалены. Треки и плейлисты останутся.")
                    : L.T("История будет удалена, счётчики воспроизведений треков останутся. Треки и плейлисты не затрагиваются.");
                if (!await MessageWindow.Show(WindowOwner.Visible((Window)TopLevel.GetTopLevel(this)!), L.T("Очистить историю воспроизведения?"), text, L.T("Очистить"), L.T("Отмена"))) return;
                await _clear(reset);
                await RefreshAsync();
            };
            clearMenu.Items.Add(item);
        }
        var clearButton = new Button { Content = L.T("Очистить…"), Flyout = clearMenu };
        _period.SelectionChanged += async (_, _) => await RefreshAsync();
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10,
            Children = { new TextBlock { Text = L.T("Период"), VerticalAlignment = VerticalAlignment.Center }, _period, export, clearButton },
        };
        Content = new ScrollViewer { Content = new StackPanel { Margin = new Thickness(28, 20), Spacing = 18, Children = { new TextBlock { Text = L.T("Статистика"), FontSize = 22, FontWeight = FontWeight.SemiBold }, header, _content } } };
        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    private StatisticsPeriod Period => StatisticsPeriods.All[Math.Max(0, _period.SelectedIndex)];

    internal Statistics.Report? Report { get; private set; }

    internal async Task RefreshAsync()
    {
        var report = await _load(Period);
        Report = report;
        _content.Children.Clear();
        if (report.Summary.Plays == 0)
        {
            _content.Children.Add(new TextBlock { Text = L.T("Пока нечего показать"), FontSize = 18, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 40, 0, 4) });
            _content.Children.Add(Muted(L.T("Трек засчитывается, когда прослушана половина или 4 минуты.")));
            return;
        }
        var s = report.Summary;
        _content.Children.Add(Row(
            Card(L.T("Прослушиваний"), s.Plays.ToString("N0", Ru)),
            Card(L.T("Время"), Hours(s.ListenedSeconds)),
            Card(L.T("Треков"), s.DistinctTracks.ToString("N0", Ru)),
            Card(L.T("Исполнителей"), s.DistinctArtists.ToString("N0", Ru))));
        _content.Children.Add(Header(L.T("По дням")));
        _content.Children.Add(new BarChart { Height = 120, Bars = report.Days.Select(d => (d.Date.ToString("d MMM", Ru), (double)d.Plays, (IBrush?)null)).ToList() });
        _content.Children.Add(Row(
            List(L.T("Источник запуска"), report.Origins.Select(o => (OriginTitle(o.Label), o.Plays))),
            List(L.T("Переходы"), report.Transitions.Select(t => (t.Label == "gapless" ? "Gapless" : ModeTitle(t.Label), t.Plays)))));
        if (report.Tempos.Count > 0 || report.Keys.Count > 0)
        {
            _content.Children.Add(Header(L.T("Темп и тональность") + (report.AverageBpm is { } bpm ? "  ·  " + L.F("в среднем {0} BPM", Math.Round(bpm)) : "")));
            _content.Children.Add(new BarChart { Height = 110, Bars = report.Tempos.Select(b => (b.Label, (double)b.Plays, (IBrush?)null)).ToList() });
            _content.Children.Add(new BarChart
            {
                Height = 110,
                Bars = report.Keys.Select(b => (b.Label, (double)b.Plays, (IBrush?)(Camelot.WheelColorFor(b.Label) is { } c
                    ? new SolidColorBrush(Color.FromRgb(c.ToRgb().R, c.ToRgb().G, c.ToRgb().B)) : null))).ToList(),
            });
        }
        _content.Children.Add(Row(
            Top(L.T("Треки"), report.TopTracks.Select(t => (t.Title, (string?)(t.Artist ?? L.T("Неизвестный исполнитель")), t.Plays))),
            Top(L.T("Исполнители"), report.TopArtists.Select(a => (a.Name.Length == 0 ? L.T("Неизвестный исполнитель") : a.Name, (string?)null, a.Plays))),
            Top(L.T("Альбомы"), report.TopAlbums.Select(a => (a.Name.Length == 0 ? L.T("Без альбома") : a.Name, a.Detail, a.Plays)))));
    }

    private static string OriginTitle(string origin) => origin switch
    {
        "manual" => L.T("Вручную"), "queue" => L.T("Очередь"), "automix" => "Automix", "library" => L.T("Медиатека"), _ => L.T("Неизвестно"),
    };

    private static string ModeTitle(string raw) =>
        AutomixModes.All.FirstOrDefault(m => m.RawValue() == raw) is var m && m.RawValue() == raw ? L.T(m.Title()) : raw;

    private static string Hours(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? L.F("{0} ч {1} мин", (int)t.TotalHours, t.Minutes) : L.F("{0} мин", (int)t.TotalMinutes);
    }

    private static string PlaysText(int plays) => plays.ToString("N0", Ru);

    private static TextBlock Header(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 14 };
    private static TextBlock Muted(string text) => new() { Text = text, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };

    private static Grid Row(params Control[] items)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", items.Select(_ => "*"))) };
        for (var i = 0; i < items.Length; i++)
        {
            items[i].Margin = new Thickness(i == 0 ? 0 : 10, 0, 0, 0);
            Grid.SetColumn(items[i], i);
            grid.Children.Add(items[i]);
        }
        return grid;
    }

    private static Border Card(string title, string value) => new()
    {
        Background = (IBrush?)Application.Current?.FindResource("SurfaceHigh") ?? Brushes.DimGray,
        CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8),
        Child = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = title, FontSize = 11, Foreground = Brushes.Gray },
                new TextBlock { Text = value, FontSize = 22, FontWeight = FontWeight.SemiBold },
            },
        },
    };

    private static StackPanel List(string title, IEnumerable<(string Label, int Plays)> items)
    {
        var panel = new StackPanel { Spacing = 3, Children = { Header(title) } };
        foreach (var (label, plays) in items)
            panel.Children.Add(new DockPanel
            {
                Children = { new TextBlock { Text = PlaysText(plays), [DockPanel.DockProperty] = Dock.Right }, new TextBlock { Text = label } },
            });
        return panel;
    }

    private static StackPanel Top(string title, IEnumerable<(string Name, string? Detail, int Plays)> items)
    {
        var panel = new StackPanel { Spacing = 4, Children = { Header(title) } };
        var i = 0;
        foreach (var (name, detail, plays) in items)
        {
            i++;
            var text = new StackPanel { Children = { new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis } } };
            if (detail != null) text.Children.Add(new TextBlock { Text = detail, FontSize = 11, Foreground = Brushes.Gray, TextTrimming = TextTrimming.CharacterEllipsis });
            panel.Children.Add(new DockPanel
            {
                Children =
                {
                    new TextBlock { Text = i.ToString(Ru), Width = 22, Foreground = Brushes.Gray, [DockPanel.DockProperty] = Dock.Left },
                    new TextBlock { Text = PlaysText(plays), FontSize = 11, Foreground = Brushes.Gray, [DockPanel.DockProperty] = Dock.Right, VerticalAlignment = VerticalAlignment.Center },
                    text,
                },
            });
        }
        return panel;
    }

    /// <summary>Простая столбчатая диаграмма с подписями (как графики Charts на Mac).</summary>
    private sealed class BarChart : Control
    {
        public IReadOnlyList<(string Label, double Value, IBrush? Brush)> Bars { get; init; } = [];

        public override void Render(DrawingContext context)
        {
            if (Bars.Count == 0) return;
            var accent = (IBrush?)Application.Current?.FindResource("Accent") ?? Brushes.YellowGreen;
            var max = Math.Max(1, Bars.Max(b => b.Value));
            var w = Bounds.Width / Bars.Count;
            var labelHeight = 14.0;
            var every = Math.Max(1, (int)Math.Ceiling(Bars.Count / (Bounds.Width / 44)));
            for (var i = 0; i < Bars.Count; i++)
            {
                var (label, value, brush) = Bars[i];
                var h = (Bounds.Height - labelHeight - 2) * value / max;
                context.FillRectangle(brush ?? accent, new Rect(i * w + w * 0.15, Bounds.Height - labelHeight - h, Math.Max(1, w * 0.7), h), 2);
                if (i % every != 0) continue;
                var text = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 9, Brushes.Gray);
                context.DrawText(text, new Point(i * w + (w - text.Width) / 2, Bounds.Height - labelHeight + 1));
            }
        }
    }
}

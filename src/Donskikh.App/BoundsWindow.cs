using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Границы воспроизведения трека (как <c>PlaybackBoundsSheet</c> на Mac): начало и конец звучания —
/// числами «м:сс.д» или «По тишине» (по звуку файла). Пусто — с начала / до конца.
/// </summary>
public sealed class BoundsWindow : Window
{
    public sealed record Result(double? Start, double? End);

    private readonly TextBox _start = new() { Width = 110, PlaceholderText = "0:00.0" };
    private readonly TextBox _end = new() { Width = 110, PlaceholderText = L.T("до конца") };
    private readonly TextBlock _status = new() { FontSize = 12, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
    private readonly double _duration;

    private BoundsWindow(Track track, Func<Task<(double Start, double End)?>> detect)
    {
        _duration = track.Duration;
        Title = L.F("Границы: {0}", track.Title);
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        _start.Text = track.PlayStart is > 0 ? Format(track.PlayStart.Value) : "";
        _end.Text = track.PlayEnd is > 0 ? Format(track.PlayEnd.Value) : "";
        _status.Text = L.F("Длительность трека {0}. Плеер начнёт с «начала» и закончит на «конце» — тишина в начале и конце не звучит.", Format(track.Duration));

        var silence = new Button { Content = L.T("По тишине") };
        silence.Click += async (_, _) =>
        {
            silence.IsEnabled = false;
            _status.Text = L.T("Поиск тишины…");
            var found = await detect();
            silence.IsEnabled = true;
            if (found is not { } b) { _status.Text = L.T("В файле нет звука громче −48 dB."); return; }
            _start.Text = b.Start > 0.05 ? Format(b.Start) : "";
            _end.Text = b.End < _duration - 0.05 ? Format(b.End) : "";
            _status.Text = L.F("Звук с {0} до {1}.", Format(b.Start), Format(b.End));
        };
        var reset = new Button { Content = L.T("Сбросить") };
        reset.Click += (_, _) => { _start.Text = ""; _end.Text = ""; };
        var cancel = new Button { Content = L.T("Отмена") };
        cancel.Click += (_, _) => Close(null);
        var save = new Button { Content = L.T("Сохранить"), IsDefault = true };
        save.Classes.Add("accent");
        save.Click += (_, _) => Save();

        Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 12,
            Children =
            {
                Row(new TextBlock { Text = L.T("Начало"), Width = 70, VerticalAlignment = VerticalAlignment.Center }, _start,
                    new TextBlock { Text = L.T("Конец"), Width = 50, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) }, _end),
                Row(silence, reset),
                _status,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, save } },
            },
        };
    }

    private static StackPanel Row(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var i in items) row.Children.Add(i);
        return row;
    }

    private void Save()
    {
        if (!TryParse(_start.Text, out var start) || !TryParse(_end.Text, out var end))
        {
            _status.Text = L.T("Время — в виде «1:05.3» (минуты, секунды и десятые) или секундами.");
            _status.Foreground = Brushes.OrangeRed;
            return;
        }
        if (start is { } s && end is { } e && e - s < 1)
        {
            _status.Text = L.T("Конец должен быть хотя бы на секунду позже начала.");
            _status.Foreground = Brushes.OrangeRed;
            return;
        }
        if (start >= _duration && _duration > 0) start = null;
        Close(new Result(start is > 0 ? start : null, end is { } en && (en < _duration || _duration <= 0) ? en : null));
    }

    /// <summary>«1:05.3» или «65,3» → секунды; пусто → null.</summary>
    public static bool TryParse(string? text, out double? seconds)
    {
        seconds = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var t = text.Trim().Replace(',', '.');
        var parts = t.Split(':');
        double total = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0) return false;
            total = total * 60 + v;
        }
        seconds = total;
        return true;
    }

    public static string Format(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)t.TotalMinutes}:{t.Seconds:00}.{t.Milliseconds / 100}";
    }

    public static Task<Result?> Edit(Window owner, Track track, Func<Task<(double, double)?>> detect) =>
        new BoundsWindow(track, detect).ShowDialog<Result?>(WindowOwner.Visible(owner));
}

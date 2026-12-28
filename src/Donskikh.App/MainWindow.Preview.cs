using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Прослушка из таблицы (0.22.0, как на Mac 1.1.15): значок наушников у названия при наведении на строку — прослушка
/// с дропа на карту прослушки, полоса прослушки под списком (волна, курсор, щелчок — с этого места). Звук —
/// <see cref="PlayerController"/> (<c>PlayerController.Preview.cs</c>).
/// </summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly HashSet<MiniWaveView> _liveWaves = [];
    private PlayerController? _previewHooked;
    private MiniWaveView? _barWave;
    private TextBlock? _barTime;
    private long? _barTrack;

    private void SetupPreviewUi()
    {
        var hover = new Style(x => x.OfType<DataGridRow>().Class(":pointerover").Descendant().OfType<Button>().Class("rowListen"));
        hover.Setters.Add(new Setter(OpacityProperty, 1.0));
        var on = new Style(x => x.OfType<Button>().Class("rowListen").Class("on"));
        on.Setters.Add(new Setter(OpacityProperty, 1.0));
        TrackGrid.Styles.Add(hover);
        TrackGrid.Styles.Add(on);
        _previewTimer.Tick += (_, _) => OnPreviewTick();
    }

    /// <summary>Подписка на прослушку — когда плеер уже создан (после открытия медиатеки).</summary>
    private void EnsurePreviewHooked()
    {
        if (_player == null || ReferenceEquals(_previewHooked, _player)) return;
        _previewHooked = _player;
        _player.PreviewChanged += OnPreviewChanged;
        // Основной плеер заиграл по своей команде — прослушка на общем выходе снимается (Mac §101).
        _player.Changed += () => { if (_player.IsPlaying) _player.MainStartedPlaying(); };
    }

    /// <summary>Кнопка с наушниками в ячейке «Название» (видна при наведении на строку и пока идёт прослушка).</summary>
    internal static Button ListenButton()
    {
        var button = new Button
        {
            Classes = { "rowListen" }, Width = 20, Height = 20, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0),
            Focusable = false, Opacity = 0, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new PathIcon { Data = ListIcons.Headphones, Width = 12, Height = 12 },
        };
        button.Click += (_, e) =>
        {
            e.Handled = true;
            if (TopLevel.GetTopLevel(button) is MainWindow window && button.DataContext is TrackRow row) window.OnListenClicked(row);
        };
        button.DataContextChanged += (_, _) => (TopLevel.GetTopLevel(button) as MainWindow)?.UpdateListenButton(button);
        button.AttachedToVisualTree += (_, _) => (TopLevel.GetTopLevel(button) as MainWindow)?.UpdateListenButton(button);
        return button;
    }

    /// <summary>Esc в списке или «Отборе»: прослушка останавливается.</summary>
    internal bool HandlePreviewEscape(object? source)
    {
        if (_player?.PreviewTrackId == null || source is not Visual visual) return false;
        if (!TrackGrid.IsVisualAncestorOf(visual) && _selectionList?.IsVisualAncestorOf(visual) != true
            && !ReferenceEquals(visual, TrackGrid) && !ReferenceEquals(visual, _selectionList)) return false;
        _player.StopPreview();
        return true;
    }

    private void OnListenClicked(TrackRow row)
    {
        if (_player == null) return;
        EnsurePreviewHooked();
        if (SelectionViewOn)
        {
            // В «Отборе» прослушка с этой кнопки идёт тем же путём, что и щелчок по волне: стрелки продолжат с того же места.
            if (_player.PreviewTrackId == row.Track.Id) _player.StopPreview();
            else if (row.Track is { IsMissing: false, Duration: > 0 })
                ListenAt(row, Core.Player.PreviewStart.Time(row.Track) / row.Track.Duration);
            else
                _player.TogglePreview(row.Track);
            return;
        }
        TrackGrid.SelectedItem = row;
        TrackGrid.Focus();
        _player.TogglePreview(row.Track);
    }

    private void UpdateListenButton(Button button)
    {
        if (button.Content is not PathIcon icon) return;
        var track = (button.DataContext as TrackRow)?.Track;
        var on = track != null && track.Id == _player?.PreviewTrackId;
        var enabled = track is { IsMissing: false };
        button.Classes.Set("on", on);
        icon.Data = on ? ListIcons.StopCircle : ListIcons.Headphones;
        icon.Foreground = on ? Res("Accent") : Res("TextSecondary");
        button.IsEnabled = enabled || on;
        ToolTip.SetTip(button, on ? L.T("Остановить прослушку") : L.T("Прослушать с дропа"));
    }

    private void OnPreviewChanged()
    {
        foreach (var button in TrackGrid.GetVisualDescendants().Concat(_selectionList?.GetVisualDescendants() ?? []).OfType<Button>()
                     .Where(b => b.Classes.Contains("rowListen")))
            UpdateListenButton(button);
        UpdatePreviewBar();
        UpdateSelectionStars();
        if (_player?.PreviewTrackId != null) _previewTimer.Start();
        else { _previewTimer.Stop(); OnPreviewTick(); }
    }

    private void OnPreviewTick()
    {
        var id = _player?.PreviewTrackId;
        var position = _player?.PreviewPosition ?? 0;
        foreach (var wave in _liveWaves)
            wave.Progress = id != null && wave.Track?.Id == id && wave.Track.Duration > 0 ? position / wave.Track.Duration : -1;
        if (_barTime != null && _barWave?.Track is { } t && t.Id == id)
            _barTime.Text = $"{Format(TimeSpan.FromSeconds(position))} / {Format(TimeSpan.FromSeconds(t.Duration))}";
    }

    internal void RegisterWave(MiniWaveView wave, bool live)
    {
        if (live) _liveWaves.Add(wave); else _liveWaves.Remove(wave);
    }

    /// <summary>Полоса прослушки под списком: идёт прослушка трека из этого списка (в «Отборе» не нужна — волна в строке).</summary>
    private void UpdatePreviewBar()
    {
        if (_previewHost == null) return;
        EnsurePreviewHooked();
        var id = _player?.PreviewTrackId;
        var track = id == null || SelectionViewOn || _source is TrackSource.Overview or TrackSource.Albums ? null
            : _visible.FirstOrDefault(r => r.Track.Id == id)?.Track;
        if (track == null)
        {
            _previewHost.IsVisible = false;
            _previewHost.Child = null;
            _barWave = null;
            _barTime = null;
            _barTrack = null;
            return;
        }
        if (_barTrack == track.Id && _previewHost.IsVisible) return;
        _barTrack = track.Id;
        var stop = new Button
        {
            Classes = { "transport" }, Padding = new Thickness(2), Focusable = false,
            Content = new PathIcon { Data = ListIcons.StopCircle, Width = 18, Height = 18, Foreground = Res("Accent") },
        };
        ToolTip.SetTip(stop, L.T("Остановить прослушку"));
        stop.Click += (_, _) => _player?.StopPreview();
        DockPanel.SetDock(stop, Dock.Left);
        var titles = new StackPanel
        {
            Width = 200, Margin = new Thickness(8, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = track.DisplayTitle, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = track.DisplayArtist, FontSize = 11, Foreground = Res("TextSecondary"), TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        DockPanel.SetDock(titles, Dock.Left);
        _barTime = new TextBlock { Width = 96, FontSize = 11, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Foreground = Res("TextSecondary") };
        DockPanel.SetDock(_barTime, Dock.Right);
        _barWave = new MiniWaveView { Height = 34, Accent = Res("Accent"), Bars = Res("TextSecondary") };
        _barWave.Show(this, track);
        _barWave.WaveTapped += fraction => _player?.PreviewAt(track, fraction);
        _previewHost.Child = new Border
        {
            Padding = new Thickness(12, 6), Background = Res("Surface"), BorderBrush = Res("SurfaceHigh"), BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new DockPanel { Children = { stop, titles, _barTime, _barWave } },
        };
        _previewHost.IsVisible = true;
        OnPreviewTick();
    }

    /// <summary>Идёт прослушка трека (для проверок).</summary>
    internal bool PreviewBarShown => _previewHost?.IsVisible == true;
}

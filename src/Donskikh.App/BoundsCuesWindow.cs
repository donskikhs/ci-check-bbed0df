using Avalonia;
using Avalonia.Controls;
using ScrollBar = Avalonia.Controls.Primitives.ScrollBar;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Donskikh.Core.DJ;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;
using Track = Donskikh.Core.Models.Track;

namespace Donskikh.App;

/// <summary>
/// «Границы и метки» (Mac 1.1.14, идея автора № 12, вместо «Границ воспроизведения»): обзор трека и увеличенная
/// волна ×1…×128 с сеткой долей, ручки начала и конца, hot cue 1–8 тянутся мышью и прилипают к долям (Alt —
/// свободно), ячейки с именем, цветом и временем, прослушка с курсора и с меток. Части трека (вступление, дроп,
/// концовка…) — полоса под волной: вид выделенной части, «Разделить в курсоре», «Дроп в курсор», «Как нашёл анализ».
/// «Сохранить» — границы, метки и части одной транзакцией (петли не трогаются); «Отмена» ничего не меняет.
/// </summary>
public sealed class BoundsCuesWindow : Window
{
    /// <param name="Structure">Строение с поправленными (или сброшенными) частями; null — части не менялись.</param>
    public sealed record Result(double? Start, double? End, IReadOnlyList<CuePoint> HotCues, MixStructure? Structure = null);

    private readonly Track _track;
    private readonly PlayerController _player;
    private readonly DetailWaveView _overview = new() { Height = 46, IsOverview = true };
    private readonly DetailWaveView _detail = new() { Height = 184 };
    private readonly ScrollBar _scroll = new() { Orientation = Orientation.Horizontal, Minimum = 0 };
    private readonly TextBlock _zoomText = new() { VerticalAlignment = VerticalAlignment.Center, Width = 36 };
    private readonly TextBox _start = new() { Width = 100, PlaceholderText = "0:00.0" };
    private readonly TextBox _end = new() { Width = 100, PlaceholderText = L.T("до конца") };
    private readonly TextBlock _status = new() { FontSize = 12, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<int, CuePoint> _cues = [];
    private readonly StackPanel _cueRows = new() { Spacing = 3 };
    private bool _syncing;
    private readonly MixStructure? _structure;
    private readonly double _cueIn, _cueOut;
    private readonly IReadOnlyList<TrackSections.Section>? _initialSections, _analyzedSections;
    private bool _resetSections;
    private readonly ComboBox _kind = new() { Width = 150 };
    private readonly Button _split = new() { Content = L.T("Разделить в курсоре") };
    private readonly Button _drop = new() { Content = L.T("Дроп в курсор") };
    private readonly Button _asAnalyzed = new() { Content = L.T("Как нашёл анализ") };
    private readonly CheckBox _snap = new() { Content = L.T("К долям"), IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _listen = new() { Content = "▶ " + L.T("с курсора") };

    private BoundsCuesWindow(Track track, PlayerController player, IReadOnlyList<CuePoint> cues, Func<Task<(double, double)?>> detect,
        MixStructure? structure)
    {
        _track = track;
        _player = player;
        _structure = structure;
        _cueIn = Math.Max(0, track.CueIn ?? 0);
        _cueOut = track.CueOut is > 0 and var co && co > _cueIn ? co : Math.Max(track.Duration, _cueIn + 1);
        _initialSections = TrackSections.Sections(structure, _cueIn, _cueOut);
        _analyzedSections = structure == null ? null : TrackSections.Sections(structure.ResettingEdits(), _cueIn, _cueOut);
        Title = L.F("Границы и метки: {0}", track.DisplayTitle);
        Width = 860;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        foreach (var c in cues.Where(c => c.Kind == CueKind.Hot)) _cues[c.Slot] = c;
        var duration = Math.Max(track.Duration, 1);
        foreach (var v in new[] { _overview, _detail })
        {
            v.Duration = duration;
            v.Start = track.PlayStart is > 0 ? track.PlayStart : null;
            v.End = track.PlayEnd is > 0 ? track.PlayEnd : null;
            if (track.Analysis is { Bpm: > 0 } a && a.BeatOffset is { } first) v.Grid = (first, 60 / a.Bpm.Value);
            v.Structure = structure;
            v.Sections = _initialSections;
        }
        foreach (var kind in Enum.GetValues<TrackSections.Kind>()) _kind.Items.Add(TrackSections.Title(kind));
        _kind.SelectionChanged += (_, _) =>
        {
            if (_syncing || _detail.Sections is not { } parts || _detail.SelectedSection is not { } i || _kind.SelectedIndex < 0) return;
            var kind = (TrackSections.Kind)_kind.SelectedIndex;
            if (i >= parts.Count || parts[i].Kind == kind) return;
            var start = parts[i].Start;
            _detail.Sections = TrackSections.ChangingKind(parts, i, kind);
            _detail.SelectedSection = TrackSections.IndexAt(start, _detail.Sections);
            SyncFromWave();
        };
        _split.Click += (_, _) => SplitAtCursor();
        _drop.Click += (_, _) => DropAtCursor();
        _asAnalyzed.Click += (_, _) => ResetSections();
        _detail.SetView(1, 0);
        _overview.OverviewClicked += t => { _detail.SetView(_detail.Zoom, t - _detail.VisibleSeconds / 2); SyncFromWave(); };
        _detail.Edited += SyncFromWave;
        _scroll.ValueChanged += (_, e) => { if (!_syncing) { _detail.SetView(_detail.Zoom, e.NewValue); SyncFromWave(); } };
        _start.LostFocus += (_, _) => ApplyText();
        _end.LostFocus += (_, _) => ApplyText();

        var zoomOut = new Button { Content = "−", Width = 30 };
        zoomOut.Click += (_, _) => Zoom(0.5);
        var zoomIn = new Button { Content = "+", Width = 30 };
        zoomIn.Click += (_, _) => Zoom(2);
        ToolTip.SetTip(_listen, L.T("Пробел — прослушать с курсора или остановить"));
        _listen.Click += (_, _) => TogglePreview();
        var hasGrid = _detail.Grid != null;
        _snap.IsEnabled = hasGrid;
        ToolTip.SetTip(_snap, hasGrid ? L.T("Метки и ручки прилипают к ближайшей доле") : L.T("Нет сетки долей: трек ещё не проанализирован"));
        _snap.IsCheckedChanged += (_, _) => { _detail.SnapEnabled = _snap.IsChecked == true; };
        _player.PreviewChanged += OnPreviewChanged;
        // Пробел — прослушка с курсора или стоп (как на Mac); в полях ввода пробел остаётся пробелом.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Space || e.KeyModifiers != Avalonia.Input.KeyModifiers.None || e.Source is TextBox) return;
            e.Handled = true;
            TogglePreview();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var silence = new Button { Content = L.T("По тишине") };
        silence.Click += async (_, _) =>
        {
            silence.IsEnabled = false;
            _status.Text = L.T("Поиск тишины…");
            var found = await detect();
            silence.IsEnabled = true;
            if (found is not { } b) { _status.Text = L.T("В файле нет звука громче −48 dB."); return; }
            _detail.Start = b.Item1 > 0.05 ? b.Item1 : null;
            _detail.End = b.Item2 < duration - 0.05 ? b.Item2 : null;
            SyncFromWave();
        };
        var reset = new Button { Content = L.T("Сбросить") };
        reset.Click += (_, _) => { _detail.Start = _detail.End = null; SyncFromWave(); };
        var cancel = new Button { Content = L.T("Отмена") };
        cancel.Click += (_, _) => Close(null);
        var save = new Button { Content = L.T("Сохранить"), IsDefault = true };
        save.Classes.Add("accent");
        save.Click += (_, _) => Save();
        Closed += (_, _) => { _player.PreviewChanged -= OnPreviewChanged; _player.StopPreview(); };

        Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 8,
            Children =
            {
                _overview,
                Row(zoomOut, _zoomText, zoomIn, new TextBlock { Text = L.T("Ctrl + колесо — масштаб, Alt — без привязки к долям и тактам"), Foreground = Brushes.Gray, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0) }, _snap, _listen),
                _detail,
                _scroll,
                Row(new TextBlock { Text = L.T("Часть"), VerticalAlignment = VerticalAlignment.Center }, _kind, _split, _drop, _asAnalyzed),
                Row(new TextBlock { Text = L.T("Начало"), VerticalAlignment = VerticalAlignment.Center }, _start,
                    new TextBlock { Text = L.T("Конец"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) }, _end, silence, reset),
                new TextBlock { Text = "HOT CUE", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                _cueRows,
                _status,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, save } },
            },
        };
        _status.Text = track.Analysis?.BeatOffset == null ? L.T("Сетки долей нет (трек не проанализирован) — метки ставятся свободно.")
            : _initialSections == null ? L.T("Частей трека пока нет — они появятся после анализа строения (во время игры трека).") : "";
        SyncFromWave();
        _ = LoadWaveAsync();
    }

    private static StackPanel Row(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var i in items) row.Children.Add(i);
        return row;
    }

    private bool IsPreviewing => _player.PreviewTrackId == _track.Id;

    /// <summary>Прослушка с курсора, а если уже играет — стоп (кнопка и Пробел, как <c>togglePreview</c> на Mac).</summary>
    private void TogglePreview()
    {
        if (IsPreviewing) _player.StopPreview(); else _player.StartPreview(_track, _detail.CursorTime);
        OnPreviewChanged();
    }

    private void OnPreviewChanged() => Dispatcher.UIThread.Post(() =>
        _listen.Content = IsPreviewing ? "■ " + L.T("Стоп") : "▶ " + L.T("с курсора"));

    /// <summary>Подробная волна (400 точек/с, хватает на ×128) — в фоне.</summary>
    private async Task LoadWaveAsync()
    {
        try
        {
            var duration = Math.Max(_track.Duration, 1);
            var levels = await Task.Run(() => Donskikh.Audio.WaveformAnalyzer.Analyze(_track.AudioPath, (int)Math.Min(duration * 400, 3_000_000),
                start: _track.IsCueTrack ? _track.CueStart : null, end: _track.IsCueTrack ? _track.CueEnd : null).Levels);
            _overview.Levels = _detail.Levels = levels;
            _overview.InvalidateVisual();
            _detail.InvalidateVisual();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _status.Text = L.T("Волну не удалось построить — файл не читается.");
        }
    }

    private void Zoom(double factor)
    {
        var center = _detail.Offset + _detail.VisibleSeconds / 2;
        var zoom = Math.Clamp(_detail.Zoom * factor, 1, DetailWaveView.MaxZoom);
        _detail.SetView(zoom, center - _track.Duration / zoom / 2);
        SyncFromWave();
    }

    private static Color ColorOf(string hex) =>
        uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var v) ? Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v) : Colors.Gray;

    /// <summary>Волна → поля, ячейки, обзор, полоса прокрутки.</summary>
    private void SyncFromWave()
    {
        _syncing = true;
        // Метки, передвинутые мышью, — обратно в ячейки.
        foreach (var (slot, time, _) in _detail.Cues)
            if (_cues.TryGetValue(slot, out var c) && Math.Abs(c.Start - time) > 1e-6) _cues[slot] = c with { Start = time };
        _detail.Cues.Clear();
        foreach (var c in _cues.Values) _detail.Cues.Add((c.Slot, c.Start, ColorOf(c.DisplayColor)));
        _overview.Cues.Clear();
        _overview.Cues.AddRange(_detail.Cues);
        _overview.Start = _detail.Start;
        _overview.End = _detail.End;
        _overview.CursorTime = _detail.CursorTime;
        _overview.Viewport = (_detail.Offset, _detail.VisibleSeconds);
        _overview.Sections = _detail.Sections;
        var hasSections = _detail.Sections is { Count: > 0 };
        if (_detail.SelectedSection is { } sel && (_detail.Sections == null || sel >= _detail.Sections.Count)) _detail.SelectedSection = null;
        _kind.IsEnabled = _detail.SelectedSection != null;
        _kind.SelectedIndex = _detail.SelectedSection is { } si && _detail.Sections is { } parts ? (int)parts[si].Kind : -1;
        _split.IsEnabled = _drop.IsEnabled = hasSections;
        _asAnalyzed.IsEnabled = _analyzedSections != null && _detail.Sections != null && !_detail.Sections.SequenceEqual(_analyzedSections);
        _start.Text = _detail.Start is { } s ? BoundsWindow.Format(s) : "";
        _end.Text = _detail.End is { } e ? BoundsWindow.Format(e) : "";
        _zoomText.Text = $"×{_detail.Zoom:0}";
        _scroll.Maximum = Math.Max(0, _track.Duration - _detail.VisibleSeconds);
        _scroll.ViewportSize = _detail.VisibleSeconds;
        _scroll.Value = _detail.Offset;
        _overview.InvalidateVisual();
        _detail.InvalidateVisual();
        FillCueRows();
        _syncing = false;
    }

    private void ResetSections()
    {
        if (_analyzedSections == null) return;
        _detail.Sections = _analyzedSections;
        _detail.SelectedSection = null;
        _resetSections = true;
        SyncFromWave();
    }

    private void SplitAtCursor()
    {
        if (_detail.Sections is not { } parts) return;
        if (TrackSections.Splitting(parts, _detail.CursorTime) is not { } split)
        {
            _status.Text = L.T("Курсор слишком близко к границе части — разделить нельзя.");
            return;
        }
        _detail.Sections = split.Sections;
        _detail.SelectedSection = split.Selected;
        SyncFromWave();
    }

    /// <summary>Дроп на 8 тактов с ближайшего к курсору такта.</summary>
    private void DropAtCursor()
    {
        if (_detail.Sections is not { Count: > 0 } parts) return;
        var lo = parts[0].Start;
        var hi = parts[^1].End;
        var from = TrackSections.SnapToBar(_detail.CursorTime, _structure, lo, hi, true);
        var bar = _structure is { BarLength: > 0 } s ? s.BarLength : _track.MixTempo is > 0 and var bpm ? 240 / bpm : 2;
        var updated = TrackSections.Setting(TrackSections.Kind.Drop, from, Math.Min(hi, from + TrackSections.DropBars * bar), parts);
        if (ReferenceEquals(updated, parts)) return;
        _detail.Sections = updated;
        _detail.SelectedSection = TrackSections.IndexAt(from, updated);
        SyncFromWave();
    }

    /// <summary>
    /// Строение для сохранения (как Mac §98 <c>editedStructure</c>); null — ничего не менялось. Нажали «Как нашёл
    /// анализ» — ручная разметка снимается целиком (и за краями звучания), поверх — правки после сброса. Иначе —
    /// правка видимого участка: части за краями звучания остаются, даже если видимые вернули руками к найденным.
    /// </summary>
    private MixStructure? EditedStructure() => _detail.Sections is { } parts && _initialSections != null
        ? Edited(_structure, parts, _initialSections, _analyzedSections, _resetSections, _cueIn, _cueOut) : null;

    internal static MixStructure? Edited(MixStructure? structure, IReadOnlyList<TrackSections.Section> parts,
        IReadOnlyList<TrackSections.Section> initial, IReadOnlyList<TrackSections.Section>? analyzed, bool reset,
        double cueIn, double cueOut)
    {
        if (structure == null) return null;
        if (reset)
        {
            var baseline = structure.ResettingEdits();
            var result = parts.Count == 0 || analyzed != null && parts.SequenceEqual(analyzed)
                ? baseline : baseline.WithSections(parts, analyzed, cueIn, cueOut);
            return structure.IsEdited || !ReferenceEquals(result, baseline) ? result : null;
        }
        if (parts.Count == 0 || parts.SequenceEqual(initial)) return null;
        return structure.WithSections(parts, analyzed, cueIn, cueOut);
    }

    private void ApplyText()
    {
        if (_syncing) return;
        if (!BoundsWindow.TryParse(_start.Text, out var s) || !BoundsWindow.TryParse(_end.Text, out var e))
        {
            _status.Text = L.T("Время — в виде «1:05.3» (минуты, секунды и десятые) или секундами.");
            return;
        }
        _detail.Start = s is > 0 ? s : null;
        _detail.End = e is { } en && en < _track.Duration ? en : null;
        SyncFromWave();
    }

    private void FillCueRows()
    {
        _cueRows.Children.Clear();
        for (var slot = 0; slot < CuePoint.SlotCount; slot++)
        {
            var s = slot;
            var cue = _cues.GetValueOrDefault(s);
            var swatch = new Border { Width = 26, Height = 22, CornerRadius = new CornerRadius(4), Opacity = cue == null ? 0.35 : 1,
                Background = new SolidColorBrush(ColorOf(cue?.DisplayColor ?? CuePoint.DefaultColors[s])),
                Child = new TextBlock { Text = (s + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold } };
            var name = new TextBox { Width = 220, Text = cue?.Name ?? "", PlaceholderText = L.T("Имя"), IsEnabled = cue != null };
            name.LostFocus += (_, _) => { if (_cues.GetValueOrDefault(s) is { } c) _cues[s] = c with { Name = string.IsNullOrWhiteSpace(name.Text) ? null : name.Text.Trim() }; };
            var time = new TextBlock { Width = 70, VerticalAlignment = VerticalAlignment.Center, Text = cue == null ? "—" : BoundsWindow.Format(cue.Start) };
            var toCursor = new Button { Content = cue == null ? L.T("Поставить в курсор") : L.T("В курсор") };
            toCursor.Click += (_, _) =>
            {
                var t = Math.Clamp(_detail.SnapEnabled ? _detail.Snap(_detail.CursorTime) : _detail.CursorTime, 0, Math.Max(0, _track.Duration - 0.01));
                _cues[s] = (_cues.GetValueOrDefault(s) ?? new CuePoint { Kind = CueKind.Hot, Slot = s, TrackId = _track.Id }) with { Start = t };
                SyncFromWave();
            };
            var play = new Button { Content = "▶", IsEnabled = cue != null };
            ToolTip.SetTip(play, L.T("Прослушать с метки"));
            play.Click += (_, _) => { if (_cues.GetValueOrDefault(s) is { } c) _player.StartPreview(_track, c.Start); };
            var delete = new Button { Content = "×", IsEnabled = cue != null };
            ToolTip.SetTip(delete, L.T("Удалить метку"));
            delete.Click += (_, _) => { _cues.Remove(s); SyncFromWave(); };
            _cueRows.Children.Add(Row(swatch, name, time, Palette(s, cue), toCursor, play, delete));
        }
    }

    /// <summary>Палитра цветов метки кружками (как на Mac): щелчок — цвет; выбранный обведён.</summary>
    private StackPanel Palette(int slot, CuePoint? cue)
    {
        var palette = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center, IsEnabled = cue != null };
        foreach (var hex in CuePoint.DefaultColors)
        {
            var selected = cue?.DisplayColor == hex;
            var dot = new Button
            {
                Width = 16, Height = 16, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(ColorOf(hex)), Opacity = cue == null ? 0.3 : 1,
                BorderBrush = Brushes.White, BorderThickness = new Thickness(selected ? 2 : 0), Tag = hex,
            };
            ToolTip.SetTip(dot, L.T("Цвет метки"));
            dot.Click += (_, _) =>
            {
                if (_cues.GetValueOrDefault(slot) is not { } c) return;
                _cues[slot] = c with { Color = hex };
                SyncFromWave();
            };
            palette.Children.Add(dot);
        }
        return palette;
    }

    private void Save()
    {
        ApplyText();
        if (_detail.Start is { } s && _detail.End is { } e && e - s < 1)
        {
            _status.Text = L.T("Конец должен быть хотя бы на секунду позже начала.");
            return;
        }
        Close(new Result(_detail.Start, _detail.End, _cues.Values.OrderBy(c => c.Slot).ToList(), EditedStructure()));
    }

    internal DetailWaveView Detail => _detail;
    internal CheckBox SnapBox => _snap;
    internal void TogglePreviewForTest() => TogglePreview();
    internal void SetCueColorForTest(int slot, string hex) =>
        ((_cueRows.Children[slot] as StackPanel)!.Children.OfType<StackPanel>().First().Children.OfType<Button>().First(b => (string?)b.Tag == hex))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    internal IReadOnlyDictionary<int, CuePoint> EditedCues => _cues;
    internal void SaveForTest() => Save();
    internal void SplitAtCursorForTest() => SplitAtCursor();
    internal void DropAtCursorForTest() => DropAtCursor();
    internal void SetSelectedKindForTest(TrackSections.Kind kind) => _kind.SelectedIndex = (int)kind;
    internal void ResetSectionsForTest() => ResetSections();

    public static BoundsCuesWindow Create(Track track, PlayerController player, IReadOnlyList<CuePoint> cues, Func<Task<(double, double)?>> detect,
        MixStructure? structure = null) =>
        new(track, player, cues, detect, structure);
}

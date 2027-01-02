using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.DJ;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Мини-волна строки (вид «Отбор», полоса прослушки — как <c>MiniWave</c> на Mac): волна из кэша (нет — строится
/// в фоне), щелчок — прослушка с этого места, пока трек звучит в прослушке — по волне идёт линия.
/// </summary>
public sealed class MiniWaveView : Control
{
    public static readonly StyledProperty<float[]?> LevelsProperty = AvaloniaProperty.Register<MiniWaveView, float[]?>(nameof(Levels));
    public static readonly StyledProperty<double> ProgressProperty = AvaloniaProperty.Register<MiniWaveView, double>(nameof(Progress), -1);

    private CancellationTokenSource? _load;
    private MainWindow? _owner;
    private bool _attached;
    private IReadOnlyList<CuePoint> _marks = [];
    private StreamGeometry? _bars;
    private (float[]? Levels, Size Size) _barsFor;

    static MiniWaveView() => AffectsRender<MiniWaveView>(LevelsProperty, ProgressProperty, BarsProperty, AccentProperty);

    public MiniWaveView()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(this, L.T("Щелчок — прослушать с этого места"));
    }

    public float[]? Levels { get => GetValue(LevelsProperty); set => SetValue(LevelsProperty, value); }
    /// <summary>Место прослушки 0…1; меньше нуля — линии нет.</summary>
    public double Progress { get => GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public static readonly StyledProperty<IBrush?> BarsProperty = AvaloniaProperty.Register<MiniWaveView, IBrush?>(nameof(Bars));
    public static readonly StyledProperty<IBrush?> AccentProperty = AvaloniaProperty.Register<MiniWaveView, IBrush?>(nameof(Accent));
    /// <summary>Цвета — из стилей App.axaml: на цветной подложке выделенной строки они тёмные.</summary>
    public IBrush? Bars { get => GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public IBrush? Accent { get => GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public Track? Track { get; private set; }
    /// <summary>Пауза перед загрузкой волны, мс: в таблице при быстрой прокрутке строки пролетают — их волны не читаются.</summary>
    public int LoadDelayMs { get; set; }
    /// <summary>Сколько меток нарисовано в последний раз (для проверок).</summary>
    internal int MarksDrawn { get; private set; }
    internal int MarkCount => _marks.Count;

    /// <summary>Метки (hot cue) и сохранённые петли трека — цветом поверх волны.</summary>
    internal void SetMarks(IReadOnlyList<CuePoint> marks)
    {
        if (_marks.Count == 0 && marks.Count == 0) return;
        _marks = marks;
        InvalidateVisual();
    }

    /// <summary>Щелчок по волне: доля 0…1 ширины.</summary>
    public event Action<double>? WaveTapped;

    /// <summary>Показать волну трека (загрузка отменяется, если строка уже показывает другой трек).</summary>
    internal void Show(MainWindow owner, Track? track)
    {
        if (!ReferenceEquals(_owner, owner)) { _owner = owner; if (_attached) owner.RegisterWave(this, true); }
        if (Track?.Id == track?.Id && Levels != null) return;
        if (Track?.Id != track?.Id) SetMarks([]);
        Track = track;
        if (track != null) owner.RequestRowCues(this);
        Levels = null;
        Progress = -1;
        _load?.Cancel();
        if (track == null || owner.Player is not { } player) return;
        var cts = _load = new CancellationTokenSource();
        _ = LoadAsync(player, track, cts);
    }

    private async Task LoadAsync(PlayerController player, Track track, CancellationTokenSource cts)
    {
        if (LoadDelayMs > 0)
        {
            try { await Task.Delay(LoadDelayMs, cts.Token); }
            catch (OperationCanceledException) { return; }
        }
        var levels = await player.RowWaveformAsync(track, cts.Token);
        if (!cts.IsCancellationRequested && Track?.Id == track.Id) Levels = levels;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _owner?.RegisterWave(this, true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        _owner?.RegisterWave(this, false);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Bounds.Width <= 0 || e.ClickCount > 1) return;
        WaveTapped?.Invoke(Math.Clamp(e.GetPosition(this).X / Bounds.Width, 0, 1));
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, w, h)); // щелчок ловится по всей полосе
        if (w <= 0 || h <= 0) return;
        var bars = Bars ?? Brushes.Gray;
        if (Levels is { Length: > 0 } levels)
        {
            using (context.PushOpacity(0.7)) context.DrawGeometry(bars, null, BarsGeometry(levels, w, h));
        }
        else
        {
            using (context.PushOpacity(0.4)) context.FillRectangle(bars, new Rect(0, h / 2 - 0.5, w, 1));
        }
        DrawMarks(context, w, h);
        if (Progress >= 0 && double.IsFinite(Progress))
            context.FillRectangle(Accent ?? Brushes.YellowGreen, new Rect(Math.Clamp(Progress, 0, 1) * w - 0.75, 0, 1.5, h));
    }

    /// <summary>Столбики волны — один раз на трек и размер, а не при каждой перерисовке (линия прослушки, прокрутка).</summary>
    private StreamGeometry BarsGeometry(float[] levels, double w, double h)
    {
        if (_bars != null && ReferenceEquals(_barsFor.Levels, levels) && _barsFor.Size == new Size(w, h)) return _bars;
        var count = Math.Max(1, (int)(w / 2));
        var resampled = new Audio.Waveform(levels).Resampled(count);
        var step = w / count;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            for (var i = 0; i < resampled.Length; i++)
            {
                var bh = Math.Max(resampled[i] * h, 1);
                var y = (h - bh) / 2;
                var x = i * step;
                var bw = Math.Max(step - 0.5, 0.5);
                g.BeginFigure(new Point(x, y), true);
                g.LineTo(new Point(x + bw, y));
                g.LineTo(new Point(x + bw, y + bh));
                g.LineTo(new Point(x, y + bh));
                g.EndFigure(true);
            }
        }
        _bars = geometry;
        _barsFor = (levels, new Size(w, h));
        return geometry;
    }

    /// <summary>Тёмный цвет (синяя метка) на тёмном фоне не виден — подмешивается белый.</summary>
    private static Color Visible(Color c)
    {
        var light = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255;
        if (light >= 0.35) return c;
        var k = 0.35 - light;
        byte Up(byte v) => (byte)(v + (255 - v) * k);
        return Color.FromRgb(Up(c.R), Up(c.G), Up(c.B));
    }

    /// <summary>Метки — цветная черта с треугольником сверху, петли — полоска снизу (видны и пока волны ещё нет).</summary>
    private void DrawMarks(DrawingContext context, double w, double h)
    {
        MarksDrawn = 0;
        if (Track is not { Duration: > 0 } track) return;
        foreach (var cue in _marks)
        {
            if (cue.Start < 0 || cue.Start > track.Duration) continue;
            var x = cue.Start / track.Duration * w;
            var brush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Visible(WaveMarks.ParseColor(cue.DisplayColor)));
            if (cue.Kind == CueKind.Hot)
            {
                x = Math.Clamp(x, 0.75, Math.Max(0.75, w - 0.75));
                context.FillRectangle(brush, new Rect(x - 0.75, 0, 1.5, h));
                var flag = new StreamGeometry();
                using (var g = flag.Open())
                {
                    g.BeginFigure(new Point(x - 3.5, 0), true);
                    g.LineTo(new Point(x + 3.5, 0));
                    g.LineTo(new Point(x, 5));
                    g.EndFigure(true);
                }
                context.DrawGeometry(brush, null, flag);
            }
            else if (cue.End is { } end && end > cue.Start)
                context.FillRectangle(brush, new Rect(x, h - 2.5, Math.Max(2, (Math.Min(end, track.Duration) - cue.Start) / track.Duration * w), 2.5));
            else continue;
            MarksDrawn++;
        }
    }
}

/// <summary>
/// Вид «Отбор» (0.22.0, как <c>SelectionListView</c> на Mac 1.1.15): у строки своя мини-волна. Щелчок по волне — прослушка
/// с этого места; ↑/↓ — следующий трек сразу звучит с того же места волны; S или звёздочка — трек в плейлист «Отбор».
/// Двойной щелчок — тоже прослушка: в основной выход отсюда играют только пунктом меню «Играть».
/// </summary>
public partial class MainWindow
{
    private ListBox? _selectionList;
    private bool _selectionView;
    private double _lastFraction = 0.3;
    private HashSet<long> _starred = [];
    private long? _selectedByWave;
    private bool _syncingSelectionList;

    internal bool SelectionViewOn => _selectionView && _source is not TrackSource.Overview && !AlbumsShown;
    internal ListBox? SelectionList => _selectionList;
    internal IReadOnlySet<long> StarredTracks => _starred;

    private void SetupSelectionView()
    {
        _selectionList = new ListBox
        {
            Classes = { "rows" }, SelectionMode = SelectionMode.Multiple, Background = Res("Background"),
            ItemTemplate = new FuncDataTemplate<TrackRow>((row, _) => row == null ? new Panel() : SelectionRow(row), supportsRecycling: false),
        };
        _selectionList.SelectionChanged += (_, _) => OnSelectionListChanged();
        _selectionList.DoubleTapped += (_, e) =>
        {
            // Быстрые «слушать — стоп» и щелчки по звёздочке — не двойной щелчок по строке: трек ушёл бы в эфир.
            if (e.Source is Visual v && (v.FindAncestorOfType<MiniWaveView>(true) != null || v.FindAncestorOfType<Button>(true) != null
                                         || v.GetSelfAndVisualAncestors().OfType<Border>().Any(b => b.Classes.Contains("rowStar")))) return;
            // Двойной щелчок здесь — прослушка, а не игра: на мероприятии трек уходил в зал (чат 29.12). Играть — правой кнопкой.
            if (_selectionList.SelectedItem is TrackRow row && _player is { } player && player.PreviewTrackId != row.Track.Id) ListenAt(row, _lastFraction);
        };
        _selectionList.AddHandler(KeyDownEvent, OnSelectionKeyDown, RoutingStrategies.Tunnel);
        _selectionList.ContextMenu = new ContextMenu();
        _selectionList.ContextMenu.Opening += (_, _) => BuildTrackMenu(_selectionList.ContextMenu);
        // Перетаскивание как в списке: в плейлист, папку, очередь, наружу — файлом.
        _selectionList.AddHandler(PointerPressedEvent, OnDragPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        _selectionList.AddHandler(PointerMovedEvent, OnDragPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        _selectionList.AddHandler(PointerReleasedEvent, (_, _) => _dragPress = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        if (_selectionHost != null) _selectionHost.Content = _selectionList;
    }

    /// <summary>Включить или выключить вид «Отбор» (кнопка рядом с поиском; переключатель вида окна может звать то же).</summary>
    internal const string SelectionViewSettingKey = "win.selectionView";

    internal void SetSelectionView(bool on)
    {
        if (on && AlbumsShown) ShowListView(); // вид один: «Отбор» вместо альбомов
        _selectionView = on;
        SyncViewButtons();
        if (_library != null) _ = _library.Run(r => r.SetSetting(SelectionViewSettingKey, on ? "1" : "0"));
        if (on) _ = LoadStarsAsync();
        UpdateListState();
        if (on) _selectionList?.Focus();
    }

    private Control SelectionRow(TrackRow row)
    {
        var track = row.Track;
        var playing = track.Id == _player?.CurrentTrack?.Id;
        var titles = new StackPanel
        {
            Width = 210, VerticalAlignment = VerticalAlignment.Center, Spacing = 1,
            Children =
            {
                new TextBlock { Text = track.DisplayTitle, TextTrimming = TextTrimming.CharacterEllipsis, Classes = { playing ? "mark" : "main" } },
                new TextBlock { Text = track.WithArtist(track.DurationText), FontSize = 11, Classes = { "dim" }, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        DockPanel.SetDock(titles, Dock.Left);
        // Видна всегда: иначе непонятно, чем остановить начатую щелчком по волне прослушку (отчёт 6fa090).
        var listen = ListenButton();
        DockPanel.SetDock(listen, Dock.Left);
        var star = new Border { Width = 26, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Tag = track.Id, Classes = { "rowStar" } };
        star.Child = new PathIcon { Width = 14, Height = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        UpdateStar(star);
        // Значок со щелчком, а не кнопка: кнопка забирала фокус у списка — стрелки не листали (как на Mac).
        star.PointerPressed += (_, e) => { e.Handled = true; _ = ToggleStarAsync(track.Id); };
        DockPanel.SetDock(star, Dock.Right);
        var key = new Border
        {
            Width = 44, Margin = new Thickness(6, 0, 4, 0), CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Background = (IBrush?)new CamelotBrushConverter().Convert(track.CamelotKey, typeof(IBrush), null, System.Globalization.CultureInfo.InvariantCulture),
            Child = new TextBlock { Text = track.DisplayKey, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#111111")), HorizontalAlignment = HorizontalAlignment.Center },
            IsVisible = track.DisplayKey.Length > 0,
        };
        DockPanel.SetDock(key, Dock.Right);
        var bpm = new TextBlock { Classes = { "dim" }, Text = track.BpmText, Width = 48, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(bpm, Dock.Right);
        var wave = new MiniWaveView { Height = 30, Margin = new Thickness(10, 0, 0, 0) };
        wave.Show(this, track);
        wave.WaveTapped += fraction => ListenAt(row, fraction);
        return new DockPanel { Margin = new Thickness(4, 3), Children = { listen, titles, star, key, bpm, wave } };
    }

    private void UpdateStar(Border star)
    {
        if (star.Child is not PathIcon icon || star.Tag is not long id) return;
        var on = _starred.Contains(id);
        icon.Data = on ? ListIcons.StarFill : ListIcons.Star;
        icon.Classes.Set("gold", on);
        icon.Classes.Set("dim", !on);
        ToolTip.SetTip(star, on ? L.T("Убрать из «Отбора» (S)") : L.T("В плейлист «Отбор» (S)"));
    }

    private void UpdateSelectionStars()
    {
        if (_selectionList == null) return;
        foreach (var star in _selectionList.GetVisualDescendants().OfType<Border>().Where(b => b.Tag is long)) UpdateStar(star);
    }

    /// <summary>Показать «Отбор» и обновить его строки (зовётся после каждого показа списка).</summary>
    private void UpdateSelectionView()
    {
        if (_selectionHost == null || _selectionList == null) return;
        var on = SelectionViewOn;
        _selectionHost.IsVisible = on;
        if (!on) { if (_selectionList.ItemsSource != null) _selectionList.ItemsSource = null; return; }
        var rows = DisplayedRows();
        // Те же строки (перечитали медиатеку после анализа или звёздочки) — список не перестраивается, прокрутка на месте.
        if (_selectionList.ItemsSource is List<TrackRow> old && old.Select(RowKey).SequenceEqual(rows.Select(RowKey))) return;
        _syncingSelectionList = true;
        var selected = TrackGrid.SelectedItems.OfType<TrackRow>().Select(r => r.Track.Id).ToHashSet();
        _selectionList.ItemsSource = rows;
        foreach (var row in rows.Where(r => selected.Contains(r.Track.Id))) _selectionList.SelectedItems?.Add(row);
        _syncingSelectionList = false;
    }

    private void OnSelectionListChanged()
    {
        if (_syncingSelectionList || _selectionList == null) return;
        // Меню трека, перетаскивание и клавиши окна работают с выделением таблицы — оно повторяет выделение «Отбора».
        var rows = _selectionList.SelectedItems?.OfType<TrackRow>().ToList() ?? [];
        var current = new Dictionary<(long, long?), TrackRow>();
        foreach (var r in DisplayedRows()) current.TryAdd(RowKey(r), r);
        TrackGrid.SelectedItems.Clear();
        foreach (var r in rows) if (current.TryGetValue(RowKey(r), out var shown)) TrackGrid.SelectedItems.Add(shown);
        if (rows.Count != 1) return;
        var row = rows[0];
        if (_selectedByWave == row.Track.Id) { _selectedByWave = null; return; }
        // Идёт прослушка трека из этого списка — выбранный (стрелками или щелчком) звучит сразу, с того же места.
        if (_player?.PreviewTrackId is { } playing && playing != row.Track.Id && _visible.Any(r => r.Track.Id == playing))
            _player.PreviewAt(row.Track, _lastFraction);
    }

    private static (long, long?) RowKey(TrackRow r) => (r.Track.Id, r.EntryId);

    private void ListenAt(TrackRow row, double fraction)
    {
        if (_player == null || _selectionList == null) return;
        EnsurePreviewHooked();
        _lastFraction = fraction;
        if (_selectionList.SelectedItems?.Count != 1 || !ReferenceEquals(_selectionList.SelectedItem, row))
        {
            _selectedByWave = row.Track.Id;
            _selectionList.SelectedItems?.Clear();
            _selectionList.SelectedItem = row;
        }
        _player.PreviewAt(row.Track, fraction);
        _selectionList.Focus();
    }

    private void OnSelectionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.S || e.KeyModifiers != KeyModifiers.None) return;
        if (_selectionList?.SelectedItems is { Count: 1 } && _selectionList.SelectedItem is TrackRow row)
        {
            _ = ToggleStarAsync(row.Track.Id);
            e.Handled = true;
        }
    }

    private async Task LoadStarsAsync()
    {
        if (_library == null) return;
        var name = L.T("Отбор");
        _starred = await _library.Run(r => r.SelectionPlaylistId(name, create: false) is { } id ? r.PlaylistTrackIdSet(id) : []);
        UpdateSelectionStars();
    }

    /// <summary>Положить трек в плейлист «Отбор» или убрать оттуда (S, звёздочка).</summary>
    internal async Task ToggleStarAsync(long trackId)
    {
        if (_library == null) return;
        var name = L.T("Отбор");
        var now = await _library.Run(r => r.SelectionPlaylistId(name, create: true) is { } id && r.TogglePlaylistTrack(id, trackId));
        if (now) _starred.Add(trackId); else _starred.Remove(trackId);
        UpdateSelectionStars();
        await ReloadAsync(); // число треков «Отбора» в панели; строки «Отбора» те же — список не перестраивается
    }
}

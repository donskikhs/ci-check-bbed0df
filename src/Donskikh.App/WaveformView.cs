using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>
/// Волна трека с позицией и перемоткой (как <c>WaveformScrubber</c> на Mac): сыгранная часть — цветом
/// акцента, остальное — серым. Щелчок или перетаскивание — переход; пока держат, позиция следует за мышью.
/// Без волны (ещё считается или не удалась) — тонкая линия, перемотка работает так же.
/// </summary>
public sealed class WaveformView : Control
{
    public static readonly StyledProperty<float[]?> LevelsProperty =
        AvaloniaProperty.Register<WaveformView, float[]?>(nameof(Levels));
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<WaveformView, double>(nameof(Progress));
    public static readonly StyledProperty<IBrush?> PlayedBrushProperty =
        AvaloniaProperty.Register<WaveformView, IBrush?>(nameof(PlayedBrush), Brushes.YellowGreen);
    public static readonly StyledProperty<IBrush?> RestBrushProperty =
        AvaloniaProperty.Register<WaveformView, IBrush?>(nameof(RestBrush), Brushes.Gray);
    public static readonly StyledProperty<IReadOnlyList<WaveMarker>?> MarkersProperty =
        AvaloniaProperty.Register<WaveformView, IReadOnlyList<WaveMarker>?>(nameof(Markers));
    public static readonly StyledProperty<IReadOnlyList<WaveLoop>?> LoopsProperty =
        AvaloniaProperty.Register<WaveformView, IReadOnlyList<WaveLoop>?>(nameof(Loops));

    private bool _dragging;
    private double _dragProgress;

    static WaveformView()
    {
        AffectsRender<WaveformView>(LevelsProperty, ProgressProperty, PlayedBrushProperty, RestBrushProperty, MarkersProperty, LoopsProperty);
    }

    public WaveformView()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        Focusable = true;
    }

    public float[]? Levels { get => GetValue(LevelsProperty); set => SetValue(LevelsProperty, value); }
    /// <summary>Позиция 0…1.</summary>
    public double Progress { get => GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public IBrush? PlayedBrush { get => GetValue(PlayedBrushProperty); set => SetValue(PlayedBrushProperty, value); }
    public IBrush? RestBrush { get => GetValue(RestBrushProperty); set => SetValue(RestBrushProperty, value); }
    /// <summary>Флажки hot cue с номерами (как на Mac).</summary>
    public IReadOnlyList<WaveMarker>? Markers { get => GetValue(MarkersProperty); set => SetValue(MarkersProperty, value); }
    /// <summary>Сохранённые петли (полоса снизу) и идущая петля (подсветка).</summary>
    public IReadOnlyList<WaveLoop>? Loops { get => GetValue(LoopsProperty); set => SetValue(LoopsProperty, value); }
    /// <summary>Флажки рисуются с отступом сверху под номер: волна ниже на эту высоту (0 — без флажков).</summary>
    private double FlagSpace => Markers is { Count: > 0 } && Bounds.Height >= 24 ? 10 : 0;

    /// <summary>Пользователь выбрал место (0…1) — щелчком или отпустив после перетаскивания.</summary>
    public event Action<double>? SeekRequested;
    /// <summary>Правый щелчок: место на волне (0–1) — меню меток.</summary>
    public event Action<double>? CueMenuRequested;
    private double? _hover;
    /// <summary>Место под указателем (0–1) или null.</summary>
    public double? Hover => _hover;

    /// <summary>
    /// Курсор на место <paramref name="progress"/>, если он сдвинулся хотя бы на полточки экрана. Перерисовка волны — самое дорогое
    /// в окне: 30 раз в секунду она занимала половину ядра без видеокарты, а за секунду курсор проходит 2–4 точки (24.12).
    /// </summary>
    public void MoveCursor(double progress)
    {
        if (CursorMoved(this, Progress, progress)) Progress = progress;
    }

    internal static bool CursorMoved(Control view, double from, double to) =>
        from != to && (to is 0 or 1 || Math.Abs(to - from) * Pixels(view) >= 0.5);

    internal static double Pixels(Control view) => view.Bounds.Width * Scale(view);

    /// <summary>Точек экрана на единицу разметки.</summary>
    internal static double Scale(Visual view) => TopLevel.GetTopLevel(view)?.RenderScaling ?? 1;

    /// <summary>Пользователь держит волну (перетаскивает) — позицию по таймеру не двигать.</summary>
    public bool IsDragging => _dragging;

    private readonly WaveBars _bars = new(), _incomingBars = new();

    /// <summary>Сколько раз строились столбики (для теста: не каждый кадр).</summary>
    internal int BarsBuilt => _bars.Built;
    /// <summary>Сколько раз рисовались картинки волны (для теста).</summary>
    internal int PicturesDrawn => _bars.Pictures;

    private IncomingWave? _incoming;

    /// <summary>Идёт переход: волна нового трека проявляется поверх уходящей; null — перехода нет.</summary>
    public IncomingWave? Incoming
    {
        get => _incoming;
        set { if (_incoming != value) { _incoming = value; InvalidateVisual(); } }
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        var progress = Math.Clamp(_dragging ? _dragProgress : Progress, 0, 1);
        var played = PlayedBrush ?? Brushes.YellowGreen;
        var rest = RestBrush ?? Brushes.Gray;
        const double top = 0; // флажки меток — поверх волны, как на Mac: волна не опускается
        var mid = top + (h - top) / 2;

        // Прозрачный фон — чтобы щелчок попадал и между столбиками.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        using (context.PushOpacity(_incoming?.OutgoingOpacity ?? 1))
        {
            if (Levels is { Length: > 0 } levels)
                using (context.PushTransform(Matrix.CreateTranslation(0, top)))
                    _bars.Draw(context, levels, w, h - top, 2, progress, rest, played, Scale(this));
            else
            {
                context.FillRectangle(rest, new Rect(0, mid - 1, w, 2));
                context.FillRectangle(played, new Rect(0, mid - 1, w * progress, 2));
            }
            DrawLoops(context, w, h, top);
            DrawMarkers(context, w, h);
            // Метка позиции.
            context.FillRectangle(Brushes.White, new Rect(Math.Clamp(w * progress - 1, 0, w - 2), top, 2, h - top));
        }
        if (_incoming is { } incoming) _incomingBars.DrawIncoming(context, incoming, top, w, h - top, 2, rest, played, Scale(this));
        // Линия под указателем (как на Mac).
        if (_hover is { } hover && !_dragging && Levels is { Length: > 0 })
            context.FillRectangle(HoverBrush, new Rect(Math.Clamp(w * hover, 0, w - 1), top, 1, h - top));
    }

    private static readonly IBrush HoverBrush = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255));

    private void DrawLoops(DrawingContext context, double w, double h, double top)
    {
        if (Loops is not { Count: > 0 } loops) return;
        foreach (var loop in loops)
        {
            var x = loop.Start * w;
            var width = Math.Max(2, (loop.End - loop.Start) * w);
            if (loop.Active)
                context.FillRectangle(new SolidColorBrush(loop.Color, 0.25), new Rect(x, top, width, h - top));
            // Полоса петли внизу волны (как на Mac).
            context.FillRectangle(new SolidColorBrush(loop.Color), new Rect(x, h - 3, width, 3));
        }
    }

    private static readonly Typeface FlagFont = new(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);

    private void DrawMarkers(DrawingContext context, double w, double h)
    {
        if (Markers is not { Count: > 0 } markers) return;
        var flag = FlagSpace > 0;
        foreach (var m in markers)
        {
            var x = Math.Clamp(m.Position * w, 0, w - 1);
            var brush = new SolidColorBrush(m.Color);
            context.FillRectangle(brush, new Rect(x, 0, 1.5, h));
            if (!flag) continue;
            var text = new FormattedText(m.Number.ToString(), System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, FlagFont, 8, Brushes.White);
            var box = new Rect(Math.Min(x, w - text.Width - 4), 0, text.Width + 4, 10);
            context.FillRectangle(brush, box);
            context.DrawText(text, new Point(box.X + 2, box.Y + (10 - text.Height) / 2));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            CueMenuRequested?.Invoke(ToProgress(e.GetPosition(this)));
            e.Handled = true;
            return;
        }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragging = true;
        _dragProgress = ToProgress(e.GetPosition(this));
        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _hover = ToProgress(e.GetPosition(this));
        if (!_dragging) { InvalidateVisual(); return; }
        _dragProgress = ToProgress(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = null;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        var target = ToProgress(e.GetPosition(this));
        Progress = target;
        SeekRequested?.Invoke(target);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var delta = e.Key switch { Key.Left => -0.02, Key.Right => 0.02, _ => 0 };
        if (delta == 0) return;
        Progress = Math.Clamp(Progress + delta, 0, 1);
        SeekRequested?.Invoke(Progress);
        e.Handled = true;
    }

    private double ToProgress(Point p) => Bounds.Width <= 0 ? 0 : Math.Clamp(p.X / Bounds.Width, 0, 1);
}

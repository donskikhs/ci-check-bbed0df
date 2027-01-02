using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>
/// Волна среднего и мини-плеера с метками (как <c>PlaybackProgressView</c> на Mac): сыгранная часть — акцентом,
/// цветные флажки hot cue с номерами 1–8, полосы сохранённых петель внизу, активная петля — подсветкой.
/// Щелчок или перетаскивание — переход; правый щелчок по флажку — меню метки (его строит окно).
/// </summary>
public sealed class CompactWaveView : Control
{
    private float[]? _levels;
    private double _progress;
    private IReadOnlyList<CuePoint> _cues = [];
    private double _duration;
    private (double Start, double End)? _activeLoop;
    private bool _dragging;
    private double _dragProgress;
    private readonly WaveBars _bars = new(), _incomingBars = new();
    private IncomingWave? _incoming;

    public CompactWaveView()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        ClipToBounds = false;
    }

    public IBrush PlayedBrush { get; set; } = Brushes.YellowGreen;
    public IBrush RestBrush { get; set; } = new SolidColorBrush(Color.FromArgb(0x38, 0xEC, 0xEF, 0xF1));

    /// <summary>Высота флажка с номером (0 — без номеров).</summary>
    public double FlagHeight { get; set; } = 11;

    public float[]? Levels
    {
        get => _levels;
        set { if (!ReferenceEquals(_levels, value)) { _levels = value; InvalidateVisual(); } }
    }

    /// <summary>Идёт переход: волна нового трека проявляется поверх уходящей; null — перехода нет.</summary>
    public IncomingWave? Incoming
    {
        get => _incoming;
        set { if (_incoming != value) { _incoming = value; InvalidateVisual(); } }
    }

    /// <summary>Позиция 0…1.</summary>
    public double Progress
    {
        get => _progress;
        set { if (WaveformView.CursorMoved(this, _progress, value)) { _progress = value; InvalidateVisual(); } }
    }

    /// <summary>Метки и петли трека и его длительность (секунды) — для флажков.</summary>
    public void SetCues(IReadOnlyList<CuePoint> cues, double duration, (double Start, double End)? activeLoop)
    {
        _cues = cues;
        _duration = duration;
        _activeLoop = activeLoop;
        InvalidateVisual();
    }

    /// <summary>Сколько флажков меток нарисовано в последний раз (для тестов).</summary>
    internal int FlagsDrawn { get; private set; }

    public bool IsDragging => _dragging;

    public event Action<double>? SeekRequested;

    private double X(double seconds, double w) => _duration > 0 ? Math.Clamp(seconds / _duration, 0, 1) * w : -1;

    /// <summary>Метка под точкой (для правого щелчка): ближайший флажок в пределах 6 точек.</summary>
    internal CuePoint? CueAt(Point p)
    {
        var w = Bounds.Width;
        return _cues.Where(c => c.Kind == CueKind.Hot)
            .Select(c => (Cue: c, Dx: Math.Abs(X(c.Start, w) + 5 - p.X)))
            .Where(t => t.Dx <= 8).OrderBy(t => t.Dx).Select(t => t.Cue).FirstOrDefault();
    }

    // Номера и кисти флажков — один раз, а не каждый кадр (волна перерисовывается с каждым шагом позиции).
    private readonly Dictionary<(int, double), FormattedText> _numbers = [];
    private readonly Dictionary<string, IBrush> _brushes = [];

    private FormattedText Number(int slot, double size)
    {
        if (!_numbers.TryGetValue((slot, size), out var text))
            _numbers[(slot, size)] = text = new FormattedText((slot + 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), size, Brushes.White);
        return text;
    }

    private IBrush Brush(string hex)
    {
        if (!_brushes.TryGetValue(hex, out var brush)) _brushes[hex] = brush = CompactIcons.Hex(hex).ToImmutable();
        return brush;
    }

    private const double LoopBand = 3;

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        using (context.PushOpacity(_incoming?.OutgoingOpacity ?? 1)) RenderTrack(context, w, h);
        if (_incoming is { } incoming)
            _incomingBars.DrawIncoming(context, incoming, FlagHeight, w, Math.Max(4, h - FlagHeight - LoopBand), 1, RestBrush, PlayedBrush, WaveformView.Scale(this));
    }

    private void RenderTrack(DrawingContext context, double w, double h)
    {
        var flag = FlagHeight;
        var top = flag;
        var barsH = Math.Max(4, h - flag - LoopBand);
        var progress = Math.Clamp(_dragging ? _dragProgress : _progress, 0, 1);

        // Активная петля — подсветка под волной.
        if (_activeLoop is { } loop && _duration > 0)
        {
            var x1 = X(loop.Start, w);
            var x2 = X(loop.End, w);
            context.FillRectangle(new SolidColorBrush(Color.Parse("#27AAE1"), 0.22), new Rect(x1, top, Math.Max(2, x2 - x1), barsH));
        }

        if (_levels is { Length: > 0 } levels)
        {
            using (context.PushTransform(Matrix.CreateTranslation(0, top)))
                _bars.Draw(context, levels, w, barsH, 1, progress, RestBrush, PlayedBrush, WaveformView.Scale(this));
        }
        else
        {
            var mid = top + barsH / 2;
            context.FillRectangle(RestBrush, new Rect(0, mid - 1, w, 2));
            context.FillRectangle(PlayedBrush, new Rect(0, mid - 1, w * progress, 2));
        }

        // Сохранённые петли — полосы внизу.
        foreach (var cue in _cues.Where(c => c.Kind == CueKind.Loop && c.End is not null))
        {
            var x1 = X(cue.Start, w);
            var x2 = X(cue.End!.Value, w);
            if (x1 < 0) continue;
            context.FillRectangle(Brush(cue.DisplayColor), new Rect(x1, h - LoopBand, Math.Max(2, x2 - x1), LoopBand));
        }

        // Флажки hot cue: линия на всю высоту и квадрат с номером сверху.
        var flags = 0;
        foreach (var cue in _cues.Where(c => c.Kind == CueKind.Hot).OrderBy(c => c.Start))
        {
            var x = X(cue.Start, w);
            if (x < 0) continue;
            var brush = Brush(cue.DisplayColor);
            context.FillRectangle(brush, new Rect(x, 0, 1.5, h - LoopBand));
            if (flag > 0)
            {
                var size = flag;
                context.FillRectangle(brush, new Rect(x, 0, size, size));
                var text = Number(cue.Slot, size - 2);
                context.DrawText(text, new Point(x + (size - text.Width) / 2, (size - text.Height) / 2));
            }
            flags++;
        }
        FlagsDrawn = flags;

        // Позиция.
        context.FillRectangle(Brushes.White, new Rect(Math.Clamp(w * progress - 1, 0, w - 2), top, 2, barsH));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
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
        if (!_dragging) return;
        _dragProgress = ToProgress(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        var target = ToProgress(e.GetPosition(this));
        _progress = target;
        InvalidateVisual();
        SeekRequested?.Invoke(target);
        e.Handled = true;
    }

    private double ToProgress(Point p) => Bounds.Width <= 0 ? 0 : Math.Clamp(p.X / Bounds.Width, 0, 1);
}

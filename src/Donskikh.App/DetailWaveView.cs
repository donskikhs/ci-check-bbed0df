using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Donskikh.Core.Mixing;

namespace Donskikh.App;

/// <summary>
/// Волна для «Границ и меток» (Mac 1.1.14): подробная (400 точек/с), увеличение ×1…×128, сетка долей (такты ярче),
/// линии 8-тактовых фраз, затенение вне границ, ручки начала и конца, метки 1–8 (тянутся мышью и прилипают к долям;
/// Alt — свободно), курсор. Внизу — полоса частей трека: щелчок выделяет часть, границу между частями можно тянуть
/// (прилипает к тактам; Alt — свободно).
/// В режиме обзора (<see cref="IsOverview"/>) — весь трек с рамкой видимой части; щелчок переносит рамку.
/// </summary>
public sealed class DetailWaveView : Control
{
    public float[] Levels { get; set; } = [];
    public double Duration { get; set; }
    public double Zoom { get; private set; } = 1;
    public double Offset { get; private set; }
    public (double First, double Period)? Grid { get; set; }
    public double? Start { get; set; }
    public double? End { get; set; }
    public double CursorTime { get; set; }
    public bool IsOverview { get; set; }
    /// <summary>Рамка видимой части подробной волны (для обзора).</summary>
    public (double From, double Length)? Viewport { get; set; }
    public List<(int Slot, double Time, Color Color)> Cues { get; } = [];
    /// <summary>Части трека подряд (null — строения нет) и выделенная часть.</summary>
    public IReadOnlyList<TrackSections.Section>? Sections { get; set; }
    public int? SelectedSection { get; set; }
    /// <summary>Строение трека — для линий фраз и привязки границ частей к тактам.</summary>
    public MixStructure? Structure { get; set; }

    public const double MaxZoom = 128;
    public const double StripHeight = 14;

    /// <summary>Что-то передвинули мышью (метка, граница, курсор) или сменили видимую часть.</summary>
    public event Action? Edited;
    public event Action<double>? OverviewClicked;

    private enum Drag { None, Cue, Start, End, Cursor, Boundary }
    private Drag _drag;
    private int _dragSlot;
    private int _dragBoundary;

    public double VisibleSeconds => Duration / Zoom;

    public void SetView(double zoom, double offset)
    {
        Zoom = Math.Clamp(zoom, 1, MaxZoom);
        Offset = Math.Clamp(offset, 0, Math.Max(0, Duration - VisibleSeconds));
        InvalidateVisual();
    }

    private double X(double t) => (t - Offset) / Math.Max(VisibleSeconds, 1e-6) * Bounds.Width;
    private double T(double x) => Offset + x / Math.Max(Bounds.Width, 1) * VisibleSeconds;

    /// <summary>«К долям» (0.23.0, как на Mac): метки, ручки и границы частей прилипают к долям и тактам; выключено — свободно, как с Alt.</summary>
    public bool SnapEnabled { get; set; } = true;

    /// <summary>Ближайшая доля сетки (без сетки — как есть).</summary>
    public double Snap(double t) => Grid is { Period: > 0.05 } g ? g.First + Math.Round((t - g.First) / g.Period) * g.Period : t;

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        context.FillRectangle(new SolidColorBrush(Color.FromRgb(0x16, 0x18, 0x1B)), new Rect(Bounds.Size));
        if (Duration <= 0 || w <= 0) return;
        var mid = h / 2;
        // Волна: по столбику на точку экрана — пик уровней, попавших в неё.
        if (Levels.Length > 0)
        {
            var wave = new SolidColorBrush(Color.FromRgb(0x5E, 0x9C, 0xC9));
            var perSecond = Levels.Length / Duration;
            for (var x = 0; x < (int)w; x++)
            {
                var a = (int)(T(x) * perSecond);
                var b = Math.Max(a + 1, (int)(T(x + 1) * perSecond));
                float peak = 0;
                for (var i = Math.Max(0, a); i < Math.Min(Levels.Length, b); i++) peak = Math.Max(peak, Levels[i]);
                var bar = Math.Max(1, peak * (h / 2 - 2));
                context.FillRectangle(wave, new Rect(x, mid - bar, 1, bar * 2));
            }
        }
        // Сетка долей: такты (каждая 4-я доля) ярче; при мелком шаге — только такты.
        if (Grid is { Period: > 0.05 } g && !IsOverview)
        {
            var beatPx = g.Period / VisibleSeconds * w;
            var first = Math.Ceiling((Offset - g.First) / g.Period);
            var beatPen = new Pen(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), 1);
            var barPen = new Pen(new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)), 1);
            for (var n = first; ; n++)
            {
                var t = g.First + n * g.Period;
                if (t > Offset + VisibleSeconds) break;
                var isBar = ((long)n % 4 + 4) % 4 == 0;
                if (!isBar && beatPx < 6) continue;
                var x = Math.Round(X(t)) + 0.5;
                context.DrawLine(isBar ? barPen : beatPen, new Point(x, 0), new Point(x, h));
            }
        }
        // Начала 8-тактовых фраз — голубые линии (если их не слишком много).
        if (!IsOverview)
        {
            var phrasePen = new Pen(new SolidColorBrush(Color.FromArgb(150, 0x6F, 0xD3, 0xF2)), 1.5);
            foreach (var t in TrackSections.PhraseStarts(Structure, Offset, Offset + VisibleSeconds, 64))
            {
                var x = Math.Round(X(t)) + 0.5;
                context.DrawLine(phrasePen, new Point(x, 0), new Point(x, h));
            }
        }
        DrawSections(context, w, h);
        // Вне границ — затемнено; ручки начала и конца.
        var shade = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
        var handle = new Pen(new SolidColorBrush(Color.FromRgb(0xF2, 0xC1, 0x4E)), 2);
        if (Start is { } s && X(s) > 0) context.FillRectangle(shade, new Rect(0, 0, Math.Min(w, X(s)), h));
        if (End is { } e && X(e) < w) context.FillRectangle(shade, new Rect(Math.Max(0, X(e)), 0, w - Math.Max(0, X(e)), h));
        foreach (var t in new[] { Start ?? 0, End ?? Duration })
        {
            var x = X(t);
            if (x < -2 || x > w + 2) continue;
            context.DrawLine(handle, new Point(x, 0), new Point(x, h));
        }
        // Метки: линия и флажок с номером.
        foreach (var (slot, time, color) in Cues)
        {
            var x = X(time);
            if (x < -10 || x > w + 10) continue;
            var brush = new SolidColorBrush(color);
            context.DrawLine(new Pen(brush, 1.5), new Point(x, 0), new Point(x, h));
            if (IsOverview) continue;
            context.FillRectangle(brush, new Rect(x, 0, 16, 14));
            var text = new FormattedText((slot + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, Typeface.Default, 10, Brushes.Black);
            context.DrawText(text, new Point(x + 4, 1));
        }
        // Курсор и рамка обзора.
        var cx = X(CursorTime);
        if (cx >= 0 && cx <= w) context.DrawLine(new Pen(Brushes.White, 1), new Point(cx, 0), new Point(cx, h));
        if (Viewport is { } v)
            context.DrawRectangle(new Pen(Brushes.White, 1.5), new Rect(X(v.From), 1, Math.Max(3, v.Length / Duration * w), h - 2));
    }

    public static Color SectionColor(TrackSections.Kind kind) => kind switch
    {
        TrackSections.Kind.Intro => Color.FromRgb(0x3F, 0x9E, 0x7A),
        TrackSections.Kind.Breakdown => Color.FromRgb(0x7A, 0x5C, 0xC4),
        TrackSections.Kind.Buildup => Color.FromRgb(0xD9, 0x8A, 0x2E),
        TrackSections.Kind.Drop => Color.FromRgb(0xD6, 0x45, 0x45),
        TrackSections.Kind.Outro => Color.FromRgb(0x3A, 0x7F, 0xB8),
        _ => Color.FromRgb(0x6B, 0x73, 0x7E),
    };

    /// <summary>Полоса частей внизу: цвет по виду, подпись, если влезает; выделенная — в белой рамке.</summary>
    private void DrawSections(DrawingContext context, double w, double h)
    {
        if (Sections is not { Count: > 0 } sections) return;
        var top = h - (IsOverview ? 5 : StripHeight);
        for (var i = 0; i < sections.Count; i++)
        {
            var part = sections[i];
            var a = Math.Max(0, X(part.Start));
            var b = Math.Min(w, X(part.End));
            if (b <= 0 || a >= w || b - a < 0.5) continue;
            var rect = new Rect(a, top, b - a, h - top);
            context.FillRectangle(new SolidColorBrush(SectionColor(part.Kind), 0.9), rect);
            if (i > 0) context.DrawLine(new Pen(Brushes.Black, 1), new Point(Math.Round(a) + 0.5, top), new Point(Math.Round(a) + 0.5, h));
            if (IsOverview) continue;
            var title = new FormattedText(TrackSections.Title(part.Kind), System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, Typeface.Default, 10, Brushes.White);
            if (title.Width + 6 <= b - a)
                using (context.PushClip(rect)) context.DrawText(title, new Point(a + 3, top + 1));
            if (SelectedSection == i) context.DrawRectangle(new Pen(Brushes.White, 1.5), rect.Deflate(0.75));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var p = e.GetPosition(this);
        if (IsOverview) { OverviewClicked?.Invoke(T(p.X)); e.Handled = true; return; }
        // Полоса частей — кроме мест у ручек начала и конца звучания: их можно схватить и на полосе (аудит 08.12).
        var nearHandle = Math.Abs(X(Start ?? 0) - p.X) <= 5 || Math.Abs(X(End ?? Duration) - p.X) <= 5;
        if (Sections is { Count: > 0 } sections && p.Y >= Bounds.Height - StripHeight && !nearHandle)
        {
            _drag = Drag.None;
            for (var i = 1; i < sections.Count; i++)
                if (Math.Abs(X(sections[i].Start) - p.X) <= 5) { _drag = Drag.Boundary; _dragBoundary = i; break; }
            if (_drag == Drag.None && TrackSections.IndexAt(Math.Clamp(T(p.X), 0, Duration), sections) is { } index)
            {
                SelectedSection = index;
                CursorTime = sections[index].Start;
                InvalidateVisual();
                Edited?.Invoke();
            }
            else if (_drag == Drag.Boundary)
            {
                SelectedSection = _dragBoundary;
                e.Pointer.Capture(this);
            }
            e.Handled = true;
            return;
        }
        _drag = Drag.Cursor;
        foreach (var (slot, time, _) in Cues)
            if (Math.Abs(X(time) - p.X) <= 6 || p.Y <= 14 && p.X >= X(time) && p.X <= X(time) + 16) { _drag = Drag.Cue; _dragSlot = slot; break; }
        if (_drag == Drag.Cursor && Math.Abs(X(Start ?? 0) - p.X) <= 5) _drag = Drag.Start;
        else if (_drag == Drag.Cursor && Math.Abs(X(End ?? Duration) - p.X) <= 5) _drag = Drag.End;
        e.Pointer.Capture(this);
        Move(p.X, e.KeyModifiers);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag != Drag.None) Move(e.GetPosition(this).X, e.KeyModifiers);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _drag = Drag.None;
        e.Pointer.Capture(null);
    }

    private void Move(double x, KeyModifiers modifiers)
    {
        var t = Math.Clamp(T(x), 0, Duration);
        var free = modifiers.HasFlag(KeyModifiers.Alt) || !SnapEnabled;
        switch (_drag)
        {
            case Drag.Cue:
                var i = Cues.FindIndex(c => c.Slot == _dragSlot);
                if (i >= 0) Cues[i] = (_dragSlot, Math.Clamp(free ? t : Snap(t), 0, Duration - 0.01), Cues[i].Color);
                break;
            case Drag.Start: Start = Math.Min(free ? t : Snap(t), (End ?? Duration) - 1); if (Start <= 0.01) Start = null; break;
            case Drag.End: End = Math.Max(free ? t : Snap(t), (Start ?? 0) + 1); if (End >= Duration - 0.01) End = null; break;
            case Drag.Boundary when Sections is { } parts && _dragBoundary > 0 && _dragBoundary < parts.Count:
                var lo = parts[_dragBoundary - 1].Start + TrackSections.MinLength;
                var hi = parts[_dragBoundary].End - TrackSections.MinLength;
                if (hi >= lo) Sections = TrackSections.MovingBoundary(parts, _dragBoundary, TrackSections.SnapToBar(t, Structure, lo, hi, !free));
                break;
            default: CursorTime = t; break;
        }
        InvalidateVisual();
        Edited?.Invoke();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (IsOverview) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            var anchor = T(e.GetPosition(this).X);
            var zoom = Zoom * (e.Delta.Y > 0 ? 2 : 0.5);
            var visible = Duration / Math.Clamp(zoom, 1, MaxZoom);
            SetView(zoom, anchor - e.GetPosition(this).X / Math.Max(Bounds.Width, 1) * visible);
        }
        else SetView(Zoom, Offset - (e.Delta.Y + e.Delta.X) * VisibleSeconds * 0.1);
        Edited?.Invoke();
        e.Handled = true;
    }
}

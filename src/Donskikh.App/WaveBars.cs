using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Donskikh.App;

/// <summary>Волна нового трека во время перехода: его уровни, место в нём (0–1) и сколько перехода прошло (0–1).</summary>
public sealed record IncomingWave(float[] Levels, double Progress, double Mix)
{
    /// <summary>Уходящий трек бледнеет, новый проявляется — к концу перехода его волна уже на месте.</summary>
    public double OutgoingOpacity => 1 - 0.8 * Math.Clamp(Mix, 0, 1);
    public double Opacity => 0.3 + 0.7 * Math.Clamp(Mix, 0, 1);
}

/// <summary>
/// Столбики волны строятся один раз на трек и размер (Mac 1.1.14, «ноутбук греется»): кадр — две готовые картинки
/// (сыгранная часть — обрезкой), а не пересчёт по столбику.
/// </summary>
internal sealed class WaveBars
{
    private const double BarWidth = 2, BarGap = 1;
    /// <summary>Громкие места выше тихих заметнее (Mac <c>WaveformScrubber.contrast</c>).</summary>
    private const double Contrast = 1.8;
    private StreamGeometry? _bars;
    private float[]? _levels;
    private Size _size;

    /// <summary>Сколько раз строились столбики (для теста: не каждый кадр).</summary>
    public int Built { get; private set; }

    /// <param name="inset">На сколько самый высокий столбик ниже отведённой высоты.</param>
    public StreamGeometry Get(float[] levels, double w, double h, double inset)
    {
        var size = new Size(w, h);
        if (_bars != null && ReferenceEquals(_levels, levels) && _size == size) return _bars;
        var count = Math.Max(1, (int)(w / (BarWidth + BarGap)));
        var bars = new Audio.Waveform(levels).Resampled(count);
        var step = w / count;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            for (var i = 0; i < count; i++)
            {
                var barH = Math.Max(1.5, Math.Pow(bars[i], Contrast) * (h - inset));
                var r = new Rect(i * step, h / 2 - barH / 2, Math.Max(1, step - BarGap), barH);
                g.BeginFigure(r.TopLeft, true);
                g.LineTo(r.TopRight);
                g.LineTo(r.BottomRight);
                g.LineTo(r.BottomLeft);
                g.EndFigure(true);
            }
        }
        (_bars, _levels, _size) = (geometry, levels, size);
        Built++;
        return geometry;
    }

    private RenderTargetBitmap? _restPicture, _playedPicture;
    private (StreamGeometry, IBrush, IBrush, double)? _pictureOf;

    /// <summary>Сколько раз рисовались картинки волны (для теста: не каждый кадр).</summary>
    internal int Pictures { get; private set; }

    /// <summary>
    /// Волна и сыгранная часть; рисовать в координатах полосы волны (0…h). Сотни столбиков рисуются один раз в две картинки
    /// (серая и цветная), кадр только выводит их: волна во всю ширину окна брала у процессора 34 % ядра вместо 19 (замер 02.01.2027).
    /// </summary>
    public void Draw(DrawingContext context, float[] levels, double w, double h, double inset, double progress, IBrush rest, IBrush played, double scale)
    {
        var bars = Get(levels, w, h, inset);
        var key = (bars, rest, played, scale);
        if (_pictureOf != key || _restPicture == null || _playedPicture == null)
        {
            _restPicture?.Dispose();
            _playedPicture?.Dispose();
            _restPicture = Picture(bars, rest, w, h, scale);
            _playedPicture = Picture(bars, played, w, h, scale);
            _pictureOf = key;
            Pictures++;
        }
        context.DrawImage(_restPicture, new Rect(_restPicture.Size));
        if (progress <= 0) return;
        using (context.PushClip(new Rect(0, 0, w * progress, h))) context.DrawImage(_playedPicture, new Rect(_playedPicture.Size));
    }

    private static RenderTargetBitmap Picture(Geometry bars, IBrush brush, double w, double h, double scale)
    {
        var size = new PixelSize(Math.Max(1, (int)Math.Ceiling(w * scale)), Math.Max(1, (int)Math.Ceiling(h * scale)));
        var picture = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        using var g = picture.CreateDrawingContext();
        g.DrawGeometry(brush, null, bars);
        return picture;
    }

    /// <summary>Волна нового трека поверх побледневшей уходящей, с меткой места.</summary>
    public void DrawIncoming(DrawingContext context, IncomingWave wave, double top, double w, double h, double inset, IBrush rest, IBrush played, double scale)
    {
        using (context.PushOpacity(wave.Opacity))
        using (context.PushTransform(Matrix.CreateTranslation(0, top)))
        {
            var progress = Math.Clamp(wave.Progress, 0, 1);
            Draw(context, wave.Levels, w, h, inset, progress, rest, played, scale);
            context.FillRectangle(Brushes.White, new Rect(Math.Clamp(w * progress - 1, 0, Math.Max(0, w - 2)), 0, 2, h));
        }
    }
}

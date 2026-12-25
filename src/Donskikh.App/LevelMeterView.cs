using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>
/// Индикатор уровня (как <c>LevelMeterView</c> на Mac): две полоски L/R, шкала −60…0 dBFS, RMS — заливка,
/// пик — риска с удержанием 1,5 с; около 0 dBFS — красный (перегрузка).
/// </summary>
public sealed class LevelMeterView : Control
{
    private readonly float[] _rms = new float[2];
    private readonly float[] _peakHold = new float[2];
    private readonly DateTime[] _peakTime = new DateTime[2];

    public IBrush Fill { get; set; } = Brushes.YellowGreen;

    public void Update(float rmsL, float rmsR, float peakL, float peakR)
    {
        var now = DateTime.UtcNow;
        Set(0, rmsL, peakL, now);
        Set(1, rmsR, peakR, now);
        // Рисуется, только когда полоски видно сдвинулись: раньше — 12 раз в секунду и в тишине на паузе.
        var w = WaveformView.Pixels(this);
        var shown = (Px(_rms[0]), Px(_rms[1]), Px(_peakHold[0]), Px(_peakHold[1]), _rms[0] > 0.97f, _rms[1] > 0.97f, _peakHold[0] > 0.99f, _peakHold[1] > 0.99f);
        if (shown == _shown) return;
        _shown = shown;
        Redrawn++;
        InvalidateVisual();
        int Px(float level) => (int)Math.Round(level * w);
    }

    private (int, int, int, int, bool, bool, bool, bool) _shown;
    /// <summary>Сколько раз просили перерисовать (для теста).</summary>
    internal int Redrawn { get; private set; }

    private void Set(int c, float rms, float peak, DateTime now)
    {
        var target = Norm(rms);
        // Быстро вверх, плавно вниз — как у стрелочного индикатора.
        _rms[c] = target > _rms[c] ? target : _rms[c] + (target - _rms[c]) * 0.25f;
        var p = Norm(peak);
        if (p >= _peakHold[c] || (now - _peakTime[c]).TotalSeconds > 1.5) { _peakHold[c] = p; _peakTime[c] = now; }
    }

    /// <summary>Линейный уровень → 0…1 по шкале −60…0 дБ.</summary>
    public static float Norm(float linear) => linear <= 0 ? 0 : Math.Clamp((20 * MathF.Log10(linear) + 60) / 60, 0, 1);

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        var bar = (h - 2) / 2;
        var bg = new SolidColorBrush(Color.Parse("#262626"));
        for (var c = 0; c < 2; c++)
        {
            var y = c * (bar + 2);
            context.FillRectangle(bg, new Rect(0, y, w, bar));
            context.FillRectangle(_rms[c] > 0.97f ? Brushes.OrangeRed : Fill, new Rect(0, y, w * _rms[c], bar));
            if (_peakHold[c] > 0)
                context.FillRectangle(_peakHold[c] > 0.99f ? Brushes.Red : Brushes.White, new Rect(Math.Max(0, w * _peakHold[c] - 2), y, 2, bar));
        }
    }
}

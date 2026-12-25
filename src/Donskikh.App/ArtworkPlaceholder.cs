using Avalonia;
using Avalonia.Media;
using Donskikh.Core.Library;

namespace Donskikh.App;

/// <summary>Кисть цветной заглушки обложки (как на Mac) — фон под картинкой: пока обложки нет, виден градиент.</summary>
internal static class ArtworkPlaceholder
{
    public static IBrush Brush(string seed)
    {
        var (top, bottom) = ArtworkSeed.Colors(seed);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.FromUInt32(0xFF000000 | top), 0), new GradientStop(Color.FromUInt32(0xFF000000 | bottom), 1) },
        };
    }

    /// <summary>Значок ноты на заглушке — белый 85 %, как на Mac.</summary>
    public static readonly IBrush NoteBrush = new SolidColorBrush(Color.FromArgb(217, 255, 255, 255));
}

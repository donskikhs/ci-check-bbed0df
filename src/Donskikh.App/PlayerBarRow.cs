using Avalonia;
using Avalonia.Controls;

namespace Donskikh.App;

/// <summary>
/// Верхняя строка панели плеера (Mac <c>PlayerBarRow</c>): трек слева, кнопки ровно посередине, значки справа. Не помещаются —
/// кнопки сдвигаются влево, а название трека уступает место.
/// </summary>
public sealed class PlayerBarRow : Panel
{
    private const double Gap = 12;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 3) return base.MeasureOverride(availableSize);
        Children[1].Measure(Size.Infinity);
        Children[2].Measure(Size.Infinity);
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : Children[1].DesiredSize.Width + Children[2].DesiredSize.Width + 300;
        Children[0].Measure(new Size(TitleWidth(width), availableSize.Height));
        return new Size(width, Children.Max(c => c.DesiredSize.Height));
    }

    private double TransportLeft(double width)
    {
        var (buttons, tools) = (Children[1].DesiredSize.Width, Children[2].DesiredSize.Width);
        return Math.Max(0, Math.Min((width - buttons) / 2, width - tools - Gap - buttons));
    }

    private double TitleWidth(double width) => Math.Max(0, TransportLeft(width) - Gap);

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 3) return base.ArrangeOverride(finalSize);
        var (buttons, tools) = (Children[1].DesiredSize.Width, Children[2].DesiredSize.Width);
        Children[0].Arrange(new Rect(0, 0, TitleWidth(finalSize.Width), finalSize.Height));
        Children[1].Arrange(new Rect(TransportLeft(finalSize.Width), 0, buttons, finalSize.Height));
        Children[2].Arrange(new Rect(Math.Max(0, finalSize.Width - tools), 0, tools, finalSize.Height));
        return finalSize;
    }
}

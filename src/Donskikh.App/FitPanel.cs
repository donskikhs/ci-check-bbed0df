using Avalonia;
using Avalonia.Controls;

namespace Donskikh.App;

/// <summary>
/// Панель, которая не просит больше места, чем ей дали: таблица с широкими колонками иначе раздвигала окно
/// (шапка и панель плеера уезжали за край на экране 1024). Таблица внутри прокручивается вбок.
/// </summary>
public sealed class FitPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        return new Size(double.IsFinite(availableSize.Width) ? Math.Min(size.Width, availableSize.Width) : size.Width,
            double.IsFinite(availableSize.Height) ? Math.Min(size.Height, availableSize.Height) : size.Height);
    }
}

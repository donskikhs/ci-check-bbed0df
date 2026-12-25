using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>
/// Выбор цвета метки: настоящие цветные кружки 22 px, выбранный — в обводке (как <c>CueColorPalette</c> на Mac 1.1.15).
/// Раньше было подменю с кодами «#hex» — тестер и автор 09.12 просили кружки.
/// </summary>
public static class CueColorPalette
{
    /// <summary>Цвета палитры: стандартные цвета меток и цвет петли.</summary>
    public static IReadOnlyList<string> Colors { get; } = CuePoint.DefaultColors.Append(CuePoint.LoopColor).ToList();

    internal static IBrush Brush(string hex) =>
        uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var v)
            ? new SolidColorBrush(Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v)) : Brushes.Gray;

    /// <summary>Ряд кружков; щелчок по кружку вызывает <paramref name="onPick"/> с кодом цвета.</summary>
    public static StackPanel Create(string selected, Action<string> onPick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12) };
        var outline = (IBrush?)Application.Current?.FindResource("TextPrimary") ?? Brushes.White;
        foreach (var hex in Colors)
        {
            var color = hex;
            var circle = new Button
            {
                Width = 22, Height = 22, Padding = new Thickness(0), CornerRadius = new CornerRadius(11), Background = Brush(color),
                BorderBrush = outline, BorderThickness = new Thickness(string.Equals(color, selected, StringComparison.OrdinalIgnoreCase) ? 2.5 : 0),
                Tag = color,
            };
            ToolTip.SetTip(circle, "#" + color);
            Avalonia.Automation.AutomationProperties.SetName(circle, L.T("Цвет") + " #" + color);
            circle.Click += (_, _) => onPick(color);
            row.Children.Add(circle);
        }
        return row;
    }

    /// <summary>Окошко с кружками над <paramref name="anchor"/>; закрывается после выбора.</summary>
    public static Flyout ShowAt(Control anchor, string selected, Action<string> onPick)
    {
        var flyout = new Flyout { Placement = PlacementMode.Top };
        flyout.Content = Create(selected, hex => { flyout.Hide(); onPick(hex); });
        flyout.ShowAt(anchor);
        return flyout;
    }
}

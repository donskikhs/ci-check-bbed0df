using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>
/// Значки и кнопки среднего и мини-плеера (как <c>WindowIconButton</c> на Mac): 22×22, серые, во включённом
/// состоянии — цветом акцента. Свои фигуры — здесь, чтобы не трогать общий словарь значков главного окна.
/// </summary>
internal static class CompactIcons
{
    public const string Pin = "M14.5,2.5 L21.5,9.5 L20,11 L18.6,9.6 L15,13.2 L15.6,17.4 L14,19 L10.2,15.2 L4.6,20.8 L3.2,20.8 L3.2,19.4 L8.8,13.8 L5,10 L6.6,8.4 L10.8,9 L14.4,5.4 L13,4 Z";
    public const string Photo = "M4,5 H20 A1,1 0 0 1 21,6 V18 A1,1 0 0 1 20,19 H4 A1,1 0 0 1 3,18 V6 A1,1 0 0 1 4,5 Z M5,7 V15.5 L9,11.5 L13,15.5 L15,13.5 L19,17.5 V7 Z M15.5,8 A1.6,1.6 0 1 1 15.49,8 Z";
    public const string Grid = "M3,6 H8 V11 H3 Z M9.5,6 H14.5 V11 H9.5 Z M16,6 H21 V11 H16 Z M3,13 H8 V18 H3 Z M9.5,13 H14.5 V18 H9.5 Z M16,13 H21 V18 H16 Z";
    public const string Window = "M3,4 H21 V20 H3 Z M5,8 V18 H19 V8 Z M5,5.2 V6.8 H7 V5.2 Z M8,5.2 V6.8 H10 V5.2 Z";
    public const string Pip = "M3,4 H21 V13 H19 V6 H5 V18 H11 V20 H3 Z M13,14 H21 V20 H13 Z";
    public const string Expand = "M14,3 H21 V10 H19 V6.4 L14.7,10.7 L13.3,9.3 L17.6,5 H14 Z M3,14 H5 V17.6 L9.3,13.3 L10.7,14.7 L6.4,19 H10 V21 H3 Z";
    public const string Search = "M10,3 A7,7 0 1 1 9.99,3 Z M10,5 A5,5 0 1 0 10.01,5 Z M14.6,13.2 L21,19.6 L19.6,21 L13.2,14.6 Z";
    public const string ChevronLeft = "M15,5 L16.5,6.5 L11,12 L16.5,17.5 L15,19 L8,12 Z";
    public const string ChevronRight = "M9,5 L16,12 L9,19 L7.5,17.5 L13,12 L7.5,6.5 Z";
    public const string Plus = "M11,5 H13 V11 H19 V13 H13 V19 H11 V13 H5 V11 H11 Z";
    public const string Ellipsis = "M6,10.4 A1.6,1.6 0 1 1 5.99,10.4 Z M12,10.4 A1.6,1.6 0 1 1 11.99,10.4 Z M18,10.4 A1.6,1.6 0 1 1 17.99,10.4 Z";
    public const string Minimize = "M5,11.25 H19 V12.75 H5 Z";
    public const string Gear = "M10.3,2.5 H13.7 L14.2,5.2 A7.2,7.2 0 0 1 16.2,6.35 L18.8,5.45 L20.5,8.4 L18.4,10.2 A7.2,7.2 0 0 1 18.4,13.8 L20.5,15.6 L18.8,18.55 L16.2,17.65 A7.2,7.2 0 0 1 14.2,18.8 L13.7,21.5 H10.3 L9.8,18.8 A7.2,7.2 0 0 1 7.8,17.65 L5.2,18.55 L3.5,15.6 L5.6,13.8 A7.2,7.2 0 0 1 5.6,10.2 L3.5,8.4 L5.2,5.45 L7.8,6.35 A7.2,7.2 0 0 1 9.8,5.2 Z M12,8.6 A3.4,3.4 0 1 0 12.01,8.6 Z";
    public const string Close = "M6,5 L12,11 L18,5 L19,6 L13,12 L19,18 L18,19 L12,13 L6,19 L5,18 L11,12 L5,6 Z";
    public const string Merge = "M11,21 V13.5 L6,8.5 V11 H4 V5 H10 V7 H7.5 L12,11.5 L16.5,7 H14 V5 H20 V11 H18 V8.5 L13,13.5 V21 Z";
    public const string Speaker = "M3,9 H7 L12,5 V19 L7,15 H3 Z M15,8.5 A5,5 0 0 1 15,15.5 L14,14.5 A3.6,3.6 0 0 0 14,9.5 Z";
    public const string Device = "M4,5 H20 V16 H4 Z M6,7 V14 H18 V7 Z M9,18 H15 V20 H9 Z";
    public const string Clear = "M12,3 A9,9 0 1 1 11.99,3 Z M8.5,7.4 L7.4,8.5 L10.9,12 L7.4,15.5 L8.5,16.6 L12,13.1 L15.5,16.6 L16.6,15.5 L13.1,12 L16.6,8.5 L15.5,7.4 L12,10.9 Z";

    private static readonly Dictionary<string, Geometry> Cache = [];

    public static Geometry Geometry(string data)
    {
        if (!Cache.TryGetValue(data, out var g)) Cache[data] = g = StreamGeometry.Parse(data);
        return g;
    }

    public static object? Res(string key) => Application.Current!.Resources.TryGetValue(key, out var v) ? v : null;

    public static IBrush Accent => Res("Accent") as IBrush ?? Brushes.YellowGreen;
    public static IBrush Secondary => Res("TextSecondary") as IBrush ?? Brushes.Gray;

    public static PathIcon Icon(string data, double size = 14) =>
        new() { Data = Geometry(data), Width = size, Height = size };

    /// <summary>Кнопка-значок 22×22 без рамки; <see cref="SetOn"/> красит значок акцентом.</summary>
    public static Button Button(string data, string tip, Action action, double size = 14)
    {
        var button = new Button
        {
            Content = data.Length > 0 ? Icon(data, size) : null, Width = 24, Height = 24, Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = Secondary,
        };
        button.Classes.Add("compactIcon");
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    public static void SetOn(Control button, bool on)
    {
        if (button is TemplatedControl t) t.Foreground = on ? Accent : Secondary;
    }

    public static IBrush Hex(string hex) =>
        uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var v)
            ? new SolidColorBrush(Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v)) : Brushes.Gray;

    /// <summary>Капсула (BPM, формат): текст цветом и полупрозрачная подложка того же цвета.</summary>
    public static Border Capsule(string text, Color? color)
    {
        var fg = color is { } c ? new SolidColorBrush(c) : Secondary;
        var bg = color is { } c2 ? new SolidColorBrush(c2, 0.14) : new SolidColorBrush(Colors.White, 0.07);
        return new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2), Background = bg,
            Child = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeight.Medium, Foreground = fg },
        };
    }

    /// <summary>Плашка тональности цветом круга Camelot (как <c>KeyBadge</c> на Mac).</summary>
    public static Border? KeyBadge(string? camelot, string displayKey, double fontSize = 11)
    {
        if (string.IsNullOrEmpty(displayKey)) return null;
        var wheel = Core.Camelot.WheelColorFor(camelot);
        IBrush bg = Brushes.DimGray;
        if (wheel is { } w)
        {
            var (r, g, b) = w.ToRgb();
            bg = new SolidColorBrush(Color.FromRgb(r, g, b));
        }
        return new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1), Background = bg, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = displayKey, FontSize = fontSize, FontWeight = FontWeight.SemiBold, Foreground = Brushes.Black },
        };
    }
}

using Avalonia.Media;

namespace Donskikh.App;

/// <summary>Значки списка (0.22.0): прослушка, фильтр, «Отбор», звёздочка, поиск — сетка 24×24, как остальные значки.</summary>
internal static class ListIcons
{
    public static readonly Geometry Headphones = Geometry.Parse(
        "M12,3 A8,8 0 0 0 4,11 V18 A2,2 0 0 0 6,20 H8 V13 H6 V11 A6,6 0 0 1 18,11 V13 H16 V20 H18 A2,2 0 0 0 20,18 V11 A8,8 0 0 0 12,3 Z");
    public static readonly Geometry StopCircle = Geometry.Parse("F0 M12,2 A10,10 0 1 1 11.99,2 Z M8.5,8.5 V15.5 H15.5 V8.5 Z");
    public static readonly Geometry Filter = Geometry.Parse("M3,5 H21 V6.5 L14.5,13.5 V20 L9.5,17.5 V13.5 L3,6.5 Z");
    public static readonly Geometry FilterOutline = Geometry.Parse("F0 M3,5 H21 V6.5 L14.5,13.5 V20 L9.5,17.5 V13.5 L3,6.5 Z M5.6,7 L11.5,13 V16.3 L12.5,16.8 V13 L18.4,7 Z");
    public static readonly Geometry FilterCircle = Geometry.Parse("F0 M12,2 A10,10 0 1 1 11.99,2 Z M12,3.5 A8.5,8.5 0 1 0 12.01,3.5 Z M6.5,8 H17.5 V9.5 H6.5 Z M8.5,11.3 H15.5 V12.8 H8.5 Z M10.3,14.6 H13.7 V16.1 H10.3 Z");
    public static readonly Geometry FilterCircleFill = Geometry.Parse("F0 M12,2 A10,10 0 1 1 11.99,2 Z M6.5,8 H17.5 V9.5 H6.5 Z M8.5,11.3 H15.5 V12.8 H8.5 Z M10.3,14.6 H13.7 V16.1 H10.3 Z");
    public static readonly Geometry Sort = Geometry.Parse("M7.5,3.5 L12,8.2 L10.9,9.3 L8.3,6.6 V20 H6.7 V6.6 L4.1,9.3 L3,8.2 Z M16.5,20.5 L12,15.8 L13.1,14.7 L15.7,17.4 V4 H17.3 V17.4 L19.9,14.7 L21,15.8 Z");
    public static readonly Geometry SortCircle = Geometry.Parse("F0 M12,2 A10,10 0 1 1 11.99,2 Z M9,6.5 L12,9.7 L11.1,10.6 L9.6,9 V16.5 H8.4 V9 L6.9,10.6 L6,9.7 Z M15,17.5 L12,14.3 L12.9,13.4 L14.4,15 V7.5 H15.6 V15 L17.1,13.4 L18,14.3 Z");
    public static readonly Geometry Star = Geometry.Parse(
        "F0 M12,2 L14.9,8.6 L22,9.3 L16.6,14 L18.2,21 L12,17.3 L5.8,21 L7.4,14 L2,9.3 L9.1,8.6 Z M12,6.3 L10.4,10.2 L6.2,10.6 L9.4,13.4 L8.4,17.5 L12,15.3 L15.6,17.5 L14.6,13.4 L17.8,10.6 L13.6,10.2 Z");
    public static readonly Geometry StarFill = Geometry.Parse("M12,2 L14.9,8.6 L22,9.3 L16.6,14 L18.2,21 L12,17.3 L5.8,21 L7.4,14 L2,9.3 L9.1,8.6 Z");
    public static readonly Geometry Search = Geometry.Parse("F0 M10,3 A7,7 0 1 1 9.99,3 Z M10,5 A5,5 0 1 0 10.01,5 Z M15.4,16.8 L16.8,15.4 L21.5,20.1 L20.1,21.5 Z");
    public static readonly Geometry Warning = Geometry.Parse("F0 M12,3 L22,20 H2 Z M11,9 V15 H13 V9 Z M11,16.5 V18.5 H13 V16.5 Z");
    public static readonly Geometry Selection = Geometry.Parse(
        "M3,5 H7 V7 H3 Z M3,11 H7 V13 H3 Z M3,17 H7 V19 H3 Z " +
        "M9,5 H10 V7 H9 Z M11,4 H12 V8 H11 Z M13,3 H14 V9 H13 Z M15,4.5 H16 V7.5 H15 Z M17,3.5 H18 V8.5 H17 Z M19,5 H20 V7 H19 Z " +
        "M9,10.5 H10 V13.5 H9 Z M11,9.5 H12 V14.5 H11 Z M13,10.5 H14 V13.5 H13 Z M15,9 H16 V15 H15 Z M17,10 H18 V14 H17 Z M19,11 H20 V13 H19 Z " +
        "M9,17 H10 V19 H9 Z M11,15.5 H12 V20.5 H11 Z M13,16.5 H14 V19.5 H13 Z M15,17 H16 V19 H15 Z M17,15 H18 V21 H17 Z M19,16.5 H20 V19.5 H19 Z");
    public static readonly Geometry Close = Geometry.Parse("M6.4,5 L12,10.6 L17.6,5 L19,6.4 L13.4,12 L19,17.6 L17.6,19 L12,13.4 L6.4,19 L5,17.6 L10.6,12 L5,6.4 Z");
}

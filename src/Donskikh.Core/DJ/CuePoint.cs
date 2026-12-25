namespace Donskikh.Core.DJ;

public enum CueKind { Hot, Loop }

/// <summary>Откуда метка: поставлена в плеере или прочитана из тегов файла (Serato).</summary>
public enum CueOrigin { User, Serato }

/// <summary>
/// Метка внутри трека: hot cue (точка мгновенного перехода) или сохранённая петля — как <c>CuePoint</c> на Mac:
/// 8 ячеек каждого вида, цвет и необязательное имя. Время — секунды от начала трека (у трека CUE — от начала отрезка).
/// </summary>
public sealed record CuePoint
{
    public const int SlotCount = 8;
    /// <summary>Цвета ячеек по умолчанию — как в Serato DJ Pro.</summary>
    public static readonly string[] DefaultColors = ["CC0000", "CC8800", "0000CC", "CCCC00", "00CC00", "CC00CC", "00CCCC", "8800CC"];
    public const string LoopColor = "27AAE1";

    public long Id { get; init; }
    public long TrackId { get; init; }
    public CueKind Kind { get; init; }
    /// <summary>Ячейка 0…7 (кнопки 1…8).</summary>
    public int Slot { get; init; }
    public double Start { get; init; }
    /// <summary>Конец петли; у hot cue — null.</summary>
    public double? End { get; init; }
    public string? Name { get; init; }
    /// <summary>Цвет «RRGGBB»; null — цвет ячейки по умолчанию.</summary>
    public string? Color { get; init; }
    public CueOrigin Origin { get; init; } = CueOrigin.User;

    public double? Length => End - Start;

    public string DisplayColor => Color ?? (Kind == CueKind.Loop ? LoopColor : DefaultColors[Math.Clamp(Slot, 0, SlotCount - 1)]);

    public static string KindText(CueKind kind) => kind == CueKind.Hot ? "hot" : "loop";
    public static CueKind? ParseKind(string text) => text switch { "hot" => CueKind.Hot, "loop" => CueKind.Loop, _ => null };

    /// <summary>Метка годится для трека длиной <paramref name="duration"/>: время конечное, внутри трека, петля не короче 10 мс.</summary>
    public bool IsValid(double duration)
    {
        if (Slot is < 0 or >= SlotCount || !double.IsFinite(Start) || Start < 0) return false;
        if (duration > 0 && Start >= duration) return false;
        if (Kind == CueKind.Hot) return End == null;
        if (End is not { } end || !double.IsFinite(end) || end - Start < 0.01) return false;
        return duration <= 0 || end <= duration + 0.001;
    }
}

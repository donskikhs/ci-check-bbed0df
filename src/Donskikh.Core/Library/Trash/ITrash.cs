namespace Donskikh.Core.Library;

/// <param name="Moved">Корзина подтвердила, что подтверждённый файл у неё.</param>
/// <param name="Location">Где файл лежит в Корзине, если известно (и когда ушёл другой файл — <see cref="TrashReason.OtherFile"/>).</param>
public sealed record TrashMove(bool Moved, string? Location = null, TrashReason Reason = TrashReason.Other, string? Detail = null);

/// <summary>Почему файл остаётся.</summary>
public sealed record TrashObstacle(TrashReason Reason, string? Detail = null);

/// <summary>Корзина системы. Безвозвратного удаления нет: не может сохранить файл — оставляет на месте и говорит почему.</summary>
public interface ITrash
{
    /// <summary>До подтверждения: почему этот файл в Корзину точно не пойдёт; null — препятствий не видно.</summary>
    (TrashReason Reason, string? Detail)? Check(string path);

    /// <summary>
    /// Перенести один файл. Не в потоке окна. Перед этим Корзина может ждать (файл занят), поэтому подтверждённое сверяет
    /// она сама, после всех ожиданий и непосредственно перед переносом (W10 №1, №2, №18).
    /// </summary>
    /// <param name="expected">Отпечаток, который подтвердил человек: другой файл под тем же именем не трогать.</param>
    /// <param name="last">Последняя проверка: отмена, листы CUE. Не null — файл остаётся.</param>
    TrashMove Move(string path, FileIdentity expected, Func<TrashObstacle?> last);
}

/// <summary>Сборка для разработки (Mac, Linux): настоящие файлы не трогаются.</summary>
public sealed class UnavailableTrash : ITrash
{
    public (TrashReason Reason, string? Detail)? Check(string path) => (TrashReason.Other, Localizer.T("Корзина работает только в Windows"));
    public TrashMove Move(string path, FileIdentity expected, Func<TrashObstacle?> last) => new(false, Detail: Localizer.T("Корзина работает только в Windows"));
}

public static class SystemTrash
{
    public static ITrash Create() => OperatingSystem.IsWindows() ? new WindowsTrash() : new UnavailableTrash();
}

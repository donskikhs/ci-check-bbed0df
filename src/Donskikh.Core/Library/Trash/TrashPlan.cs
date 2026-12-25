using Donskikh.Core.Models;

namespace Donskikh.Core.Library;

/// <summary>Запись медиатеки глазами Корзины: по ней видно, какой файл звучит и из какого листа CUE она взята.</summary>
public sealed record TrashRow(long Id, string FilePath, string? MediaPath, string? CuePath, double? CueStart = null, double? CueEnd = null)
{
    public static TrashRow Of(Track t) => new(t.Id, t.FilePath, t.MediaPath, t.CuePath, t.CueStart, t.CueEnd);

    /// <summary>Файл на диске, из которого звучит запись.</summary>
    public string SoundPath => MediaPath ?? FilePath;
}

public enum TrashItemKind
{
    File,
    /// <summary>Образ CUE целиком (все его треки выбраны).</summary>
    CueImage,
    /// <summary>Лист .cue — только вместе со всеми своими образами.</summary>
    CueSheet,
}

/// <summary>Почему файл не попал в Корзину.</summary>
public enum TrashReason
{
    NoPermission, NoTrash, TrashDisabled, TooBig, Network, CloudOnly, Busy, NotFound,
    CueSingleTrack, CueSheetKept, CueSheetIncomplete, CueSheetUnreadable,
    /// <summary>Файл или записи изменились после показа окна — подтвердить заново.</summary>
    Changed,
    /// <summary>Файл ушёл, но запись за это время изменилась — она оставлена.</summary>
    RecordChanged,
    /// <summary>Файла нет на месте, но Корзина не подтвердила, что он у неё.</summary>
    Unconfirmed,
    /// <summary>В последний миг файл подменили, и ушла замена; <c>Detail</c> — где она лежит.</summary>
    OtherFile,
    Cancelled, Other,
}

/// <param name="TrackCount">Сколько треков остались из-за этого файла (у листа .cue — 0).</param>
public sealed record TrashFailure(string Path, int TrackCount, TrashReason Reason, string? Detail = null)
{
    public string Text => Reason switch
    {
        TrashReason.NoPermission => Localizer.T("нет права на удаление файла"),
        TrashReason.NoTrash => Localizer.T("на этом диске нет Корзины — файл не удалён"),
        TrashReason.TrashDisabled => Localizer.T("Корзина для этого диска отключена в её свойствах — файл не удалён"),
        TrashReason.TooBig => Localizer.T("файл не помещается в Корзину — он не удалён"),
        TrashReason.Network => Localizer.T("файл на сетевом диске, там нет Корзины — он не удалён"),
        TrashReason.CloudOnly => Localizer.T("файл хранится только в облаке — сначала скачайте его на этот компьютер"),
        TrashReason.Busy => Localizer.T("файл открыт в другой программе"),
        TrashReason.NotFound => Localizer.T("файла нет на месте"),
        TrashReason.CueSingleTrack => Localizer.T("трек из образа CUE: в одном файле весь альбом — его можно только удалить из медиатеки"),
        TrashReason.CueSheetKept => Localizer.T("не все образы этого листа CUE ушли в Корзину — лист оставлен"),
        TrashReason.CueSheetIncomplete => Localizer.T("в листе CUE у этого образа есть треки, которые не выбраны или не добавлены в медиатеку — образ оставлен"),
        TrashReason.CueSheetUnreadable when Detail != null => Localizer.F("лист CUE или папка не читается, и нельзя проверить, не нужен ли им этот файл: {0}", Detail),
        TrashReason.CueSheetUnreadable => Localizer.T("лист CUE этого образа не прочитан полностью — нельзя проверить, что выбраны все его треки"),
        TrashReason.Changed => Localizer.T("файл или его записи изменились после подтверждения — оставлены на месте"),
        TrashReason.RecordChanged => Localizer.T("файл в Корзине, но его запись изменилась — она оставлена в медиатеке"),
        TrashReason.Unconfirmed => Localizer.T("файла нет на месте, но Корзина не подтвердила, что он в ней — запись оставлена в медиатеке"),
        TrashReason.OtherFile => Localizer.F("в последний момент файл заменили, и в Корзину попала замена — верните её из Корзины Windows; запись оставлена в медиатеке. Место в Корзине: {0}", Detail ?? "?"),
        TrashReason.Cancelled => Localizer.T("перенос остановлен — файл не тронут"),
        _ => Detail ?? Localizer.T("Корзина не приняла файл"),
    };
}

/// <summary>Файл, от которого зависит решение: сам трек или лист CUE. null — файла не было.</summary>
public sealed record TrashGuard(string Path, FileIdentity? Identity);

/// <summary>Один файл, который уйдёт в Корзину.</summary>
public sealed class TrashItem
{
    /// <summary>Путь, как он записан в медиатеке.</summary>
    public required string Path { get; init; }
    /// <summary>Тот же файл буквами диска — его и получает Корзина.</summary>
    public required string DiskPath { get; init; }
    public required TrashItemKind Kind { get; init; }
    /// <summary>Записи, которые уходят вместе с файлом (у листа .cue — пусто: они уходят с образом).</summary>
    public required IReadOnlyList<long> TrackIds { get; init; }
    public long Size { get; init; }
    /// <summary>Для листа .cue — образы (<see cref="Path"/>), которые должны уйти раньше него.</summary>
    public IReadOnlyList<string> RequiresImages { get; init; } = [];
    /// <summary>Все записи медиатеки за файлом в момент показа окна: удаляются только они и только неизменные.</summary>
    public required IReadOnlyList<TrashRow> Rows { get; init; }
    /// <summary>Отпечатки, подтверждённые человеком; первый — сам файл.</summary>
    public required IReadOnlyList<TrashGuard> Guards { get; init; }

    /// <summary>Подтверждённое совпадает с текущим: тот же файл, те же записи, те же листы.</summary>
    public bool Confirms(TrashItem current) =>
        Path == current.Path && Kind == current.Kind && Same(TrackIds, current.TrackIds) && Same(Rows, current.Rows)
        && Same(Guards, current.Guards) && Same(RequiresImages, current.RequiresImages);

    private static bool Same<T>(IEnumerable<T> a, IEnumerable<T> b) => a.ToHashSet().SetEquals(b);
}

/// <summary>Что уйдёт в Корзину и что нет — считается до подтверждения (Mac 1.1.16–1.1.17).</summary>
public sealed class TrashPlan
{
    public List<TrashItem> Items { get; init; } = [];
    public List<TrashFailure> Refused { get; init; } = [];
    /// <summary>Выбранные треки: по ним план строится заново при подтверждении.</summary>
    public IReadOnlyList<long> SelectedIds { get; init; } = [];
    /// <summary>План предложен повторно: список изменился после прошлого подтверждения.</summary>
    public string? Notice { get; init; }

    public bool IsEmpty => Items.Count == 0;
    public int TrackCount => Items.Sum(i => i.TrackIds.Count);
    public long TotalSize => Items.Sum(i => i.Size);
    public int CueImageCount => Items.Count(i => i.Kind == TrashItemKind.CueImage);

    /// <summary>Подтверждённое, которое совпадает с планом, построенным сейчас, и то, что изменилось.</summary>
    public (TrashPlan Plan, List<TrashItem> Changed) VerifiedAgainst(TrashPlan current)
    {
        var same = Items.ToLookup(i => current.Items.Any(i.Confirms));
        return (new TrashPlan { Items = same[true].ToList(), Refused = Refused, SelectedIds = SelectedIds, Notice = Notice }, same[false].ToList());
    }
}

/// <summary>Итог переноса.</summary>
public sealed class TrashOutcome
{
    /// <summary>Треки, чьи файлы ушли.</summary>
    public List<long> TrashedTrackIds { get; } = [];
    /// <summary>Исходный путь → место в Корзине (null — Корзина не назвала).</summary>
    public Dictionary<string, string?> TrashedFiles { get; } = [];
    public List<TrashFailure> Failures { get; } = [];
    /// <summary>Треки, чьи файлы или записи изменились после подтверждения.</summary>
    public List<long> ChangedTrackIds { get; } = [];
    /// <summary>Записи, действительно удалённые из медиатеки.</summary>
    public IReadOnlyList<long> RemovedTrackIds { get; internal set; } = [];
    /// <summary>Защитная копия медиатеки не получилась — не тронуто ничего.</summary>
    public string? BackupError { get; internal set; }
    /// <summary>Файлы ушли, а записи удалить не вышло.</summary>
    public string? DatabaseError { get; internal set; }

    public string Summary
    {
        get
        {
            var failed = Failures.Sum(f => Math.Max(f.TrackCount, 1));
            return failed == 0 ? Localizer.F("В Корзину: {0}", TrashedTrackIds.Count)
                : Localizer.F("В Корзину: {0}, не удалось: {1}", TrashedTrackIds.Count, failed);
        }
    }

    public static string Reasons(IReadOnlyCollection<TrashFailure> failures, int limit = 8)
    {
        var text = string.Join('\n', failures.Take(limit).Select(f => $"«{Path.GetFileName(f.Path)}» — {f.Text}"));
        return failures.Count > limit ? text + Localizer.F("\n…и ещё {0}", failures.Count - limit) : text;
    }
}

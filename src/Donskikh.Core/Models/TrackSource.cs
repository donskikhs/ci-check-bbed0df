namespace Donskikh.Core.Models;

/// <summary>Откуда берутся треки таблицы — пункты боковой панели (как <c>TrackSource</c> на Mac).</summary>
public abstract record TrackSource
{
    public sealed record AllTracks : TrackSource;
    public sealed record RecentlyAdded : TrackSource;
    public sealed record RecentlyPlayed : TrackSource;
    public sealed record Favorites : TrackSource;
    public sealed record History : TrackSource;
    public sealed record Duplicates : TrackSource;
    public sealed record Missing : TrackSource;
    public sealed record Folder(long FolderId) : TrackSource;
    public sealed record Subfolder(long FolderId, string Path) : TrackSource;
    public sealed record Playlist(long PlaylistId) : TrackSource;
    /// <summary>«Обзор»: сводка медиатеки (таблица не показывается).</summary>
    public sealed record Overview : TrackSource;
    /// <summary>«Альбомы»: сетка обложек; <see cref="Album"/> — треки одного альбома списком.</summary>
    public sealed record Albums : TrackSource;
    public sealed record Album(string Key, string Title) : TrackSource;
    /// <summary>«Статистика»: страница прослушиваний в окне (таблица не показывается).</summary>
    public sealed record Statistics : TrackSource;
    /// <summary>«Все папки»: таблица папок медиатеки со статусом (таблица треков не показывается).</summary>
    public sealed record AllFolders : TrackSource;
    /// <summary>«Загрузки»: свежие аудиофайлы вне медиатеки (таблица треков не показывается).</summary>
    public sealed record Downloads : TrackSource;

    /// <summary>Сколько последних треков показывают «Недавно добавленные» и «Недавно воспроизведённые».</summary>
    public const int RecentLimit = 500;
    /// <summary>Сколько записей показывает «История воспроизведения».</summary>
    public const int HistoryLimit = 1000;
}

/// <summary>Строка таблицы: трек и то, что зависит от источника (время в истории, группа дубликатов).</summary>
public sealed record TrackRow(Track Track, double? PlayedAt = null, int? DuplicateGroup = null, long? EntryId = null, int? Position = null)
{
    /// <summary>
    /// Меняется на месте: после анализа строка получает свежие данные, а таблица не строится заново
    /// (отчёт e8d84a: каждые несколько секунд — 38 МБ мусора на 21 000 строк).
    /// </summary>
    public Track Track { get; set; } = Track;

    /// <summary>Плейлист, которому принадлежит запись: сам открытый или вложенный в него.</summary>
    public long? PlaylistId { get; init; }

    /// <summary>Строка равна только себе: трек в ней меняется, а сравнивать все поля ради поиска в списке — долго.</summary>
    public bool Equals(TrackRow? other) => ReferenceEquals(this, other);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

    public string PlayedAtText => PlayedAt is { } t
        ? DateTimeOffset.FromUnixTimeMilliseconds((long)(t * 1000)).LocalDateTime.ToString("dd.MM.yyyy HH:mm") : "";
    public string GroupText => DuplicateGroup?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
}

/// <summary>
/// Плейлист: только ссылки на треки медиатеки (как на Mac). Вложенные плейлисты — как подкреты Serato:
/// показывают свои треки и треки вложенных. Умный — с правилами (<see cref="SmartRulesJson"/>).
/// </summary>
public sealed record Playlist(long Id, string Name, double CreatedAt, double ModifiedAt, int SortIndex, long? ParentId,
    string? SmartRulesJson, int TrackCount)
{
    public bool IsSmart => SmartRulesJson != null;
}

/// <summary>Папка медиатеки.</summary>
public sealed record LibraryFolder(long Id, string Path, double DateAdded, double? DateScanned, string ScanStatus, int SortIndex)
{
    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : Path;
}

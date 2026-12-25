namespace Donskikh.Core.Library;

/// <summary>Что на месте файла, перенос которого оборвался.</summary>
public enum TrashPlace
{
    /// <summary>Папка на месте и читается, файла в ней нет.</summary>
    Gone,
    /// <summary>Подтверждённый файл не ушёл.</summary>
    Same,
    /// <summary>Под этим именем другой файл.</summary>
    Other,
    /// <summary>Диск не подключён (или под этой буквой другой) — об отсутствии файла это не говорит.</summary>
    DiskUnavailable,
    /// <summary>Нет самой папки или она не читается: её могли переименовать — запись остаётся.</summary>
    Unclear,
}

internal static class TrashJournal
{
    public static TrashPlace Look(string path, FileIdentity? expected)
    {
        if (FileIdentity.Read(path) is { } there) return there == expected ? TrashPlace.Same : TrashPlace.Other;
        if (PathCanon.IsRemote(path) || Path.GetDirectoryName(path) is not { } folder || Path.GetPathRoot(path) is not { } root) return TrashPlace.Unclear;
        // Корзина папку не трогает. Папки нет — либо нет диска, либо её переименовали.
        var holder = FileIdentity.ReadFolder(folder);
        if ((holder ?? FileIdentity.ReadFolder(root)) is not { } at || at.Volume != expected?.Volume) return TrashPlace.DiskUnavailable;
        return holder != null && LibraryImporter.CanList(folder) && !File.Exists(path) ? TrashPlace.Gone : TrashPlace.Unclear;
    }
}

using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Каким был звук трека на диске, когда его читали: размер и время файла, у трека CUE — и листа (по нему отсчитан отрезок
/// образа). Итог фоновой работы (анализ, качество) пишется, только если к самой записи в базу ничего не сменилось: пока
/// итог ждёт очереди базы, файл могут заменить, а запись о нём останется прежней (W10 №15).
/// </summary>
internal readonly record struct SoundFileState(long Length, DateTime Modified, long SheetLength, DateTime SheetModified)
{
    /// <summary>null — файла нет или он недоступен.</summary>
    public static SoundFileState? Of(Track track)
    {
        try
        {
            var sound = new FileInfo(track.AudioPath);
            if (!sound.Exists) return null;
            var sheet = track.IsCueTrack ? new FileInfo(track.CuePath!) : null;
            return new(sound.Length, sound.LastWriteTimeUtc,
                sheet is { Exists: true } ? sheet.Length : -1, sheet is { Exists: true } ? sheet.LastWriteTimeUtc : default);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

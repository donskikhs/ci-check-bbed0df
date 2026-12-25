using Donskikh.Core.Models;
using Donskikh.Core.Playlists;

namespace Donskikh.Core.Library;

/// <summary>
/// Дочитывание ISRC у треков, добавленных до схемы 026 (неизменённые файлы проверка папок не перечитывает) — как
/// <c>TrackRepository.backfillISRC</c> на Mac: только для переданных треков (кандидаты поиска «тот же трек»), массового
/// прохода по медиатеке нет. Читает диск — вызывать вне потока окна и вне очереди базы; запись —
/// <see cref="Database.LibraryRepository.SaveIsrc"/>.
/// </summary>
public static class IsrcBackfill
{
    /// <summary>Найденный код и снимок строки, для которой он прочитан: строка сменилась — код не пишется.</summary>
    public sealed record Found(long TrackId, string Isrc, double? FileModified, long FileSize);

    public static IReadOnlyList<Found> Read(IEnumerable<Track> tracks, CancellationToken ct = default)
    {
        var result = new List<Found>();
        foreach (var t in tracks)
        {
            ct.ThrowIfCancellationRequested();
            if (t.Isrc != null || t.IsMissing) continue;
            // Сетевой файл открывается сам, только если он из папки медиатеки (её добавил человек).
            if (t.FolderId == null && (NetworkPath.IsNetwork(t.AudioPath) || t.CuePath is { } cue && NetworkPath.IsNetwork(cue))) continue;
            try
            {
                // Файл изменился после записи строки — его целиком перечитает проверка папок; код из нового файла
                // к старой строке не дописываем.
                if (!SameAsStored(t)) continue;
                var code = t.IsCueTrack ? FromCue(t) : MetadataReader.ReadIsrc(t.FilePath);
                if (code != null && SameAsStored(t)) result.Add(new Found(t.Id, code, t.FileModified, t.FileSize));
            }
            catch (Exception ex) when (Tagging.IsReadFailure(ex) || ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                AppLog.Warn($"ISRC не дочитан: {Path.GetFileName(t.AudioPath)}: {ex.Message}");
            }
        }
        return result;
    }

    /// <summary>У трека из CUE код — только из листа: код в тегах образа относится к образу целиком.</summary>
    private static string? FromCue(Track t) =>
        Isrc.Normalize(CueSheet.Read(t.CuePath!).Tracks.FirstOrDefault(x => x.Number == t.TrackNumber)?.Isrc);

    private static bool SameAsStored(Track t)
    {
        var audio = new FileInfo(t.AudioPath);
        if (!audio.Exists || audio.Length != t.FileSize) return false;
        var modified = Unix(audio);
        if (t.IsCueTrack)
        {
            var cue = new FileInfo(t.CuePath!);
            if (!cue.Exists) return false;
            modified = CueImport.Version(Unix(cue), modified)!.Value;
        }
        return t.FileModified is { } stored && Math.Abs(stored - modified) < 0.002;
    }

    private static double Unix(FileInfo f) => new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0;
}

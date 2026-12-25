using Donskikh.Core.Models;
using Donskikh.Core.Playlists;

namespace Donskikh.Core.Library;

/// <summary>
/// Треки CUE при проверке папки — перенос <c>CueImport.swift</c>. Каждый трек — виртуальная запись
/// «образ#cueNN» с размером образа и «датой» — суммой дат образа и CUE: меняется, когда меняется любой из двух
/// файлов, в любом порядке дат (W6, 14.12: позднейшая из двух дат не менялась, если CUE правили, а образ новее).
/// Изменённый CUE или образ перечитывается, пропавший помечается «отсутствует». Аудиофайл, «закрытый» CUE, в медиатеку целиком не попадает.
/// </summary>
public static class CueImport
{
    public sealed record Entry(DiskFile Disk, string MediaPath, string CuePath, CueSheet Sheet, CueSheet.Track Track);

    /// <summary>Аудиофайлы папки: по полному пути и по пути без расширения.</summary>
    public sealed class AudioFiles
    {
        internal PathIndex<string> ByPath { get; } = new();
        internal PathIndex<string> ByStem { get; } = new();

        public AudioFiles(IEnumerable<string> paths)
        {
            foreach (var p in paths.Distinct(FolderPath.Comparer))
            {
                ByPath.Add(p, p);
                ByStem.Add(Stem(p), p);
            }
        }

        internal static string Stem(string path) => Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path));
    }

    public sealed class Plan
    {
        public List<Entry> Entries { get; } = [];
        /// <summary>Аудиофайлы, на которые ссылаются CUE (пути как на диске: «й» другой формы рядом — другой файл).</summary>
        public HashSet<string> CoveredMedia { get; } = new(FolderPath.Comparer);
        public List<string> Warnings { get; } = [];
        /// <summary>
        /// Образы CUE, которые сейчас не прочитать (занят, нет доступа): их образ не добавляется целиком,
        /// а уже известные треки не помечаются «нет файла» — до следующей проверки (аудит 01.12).
        /// </summary>
        public HashSet<string> HeldMedia { get; } = new(FolderPath.Comparer);
    }

    /// <summary>Путь — трек CUE («…#cueNN»), а не настоящий файл.</summary>
    public static bool IsVirtualPath(string path)
    {
        var i = path.LastIndexOf("#cue", StringComparison.Ordinal);
        if (i < 0) return false;
        var tail = path[(i + 4)..];
        return tail.Length is >= 1 and <= 2 && tail.All(char.IsAsciiDigit);
    }

    /// <summary>Настоящий файл: у «образ#cueNN» — образ.</summary>
    public static string MediaOf(string path) => IsVirtualPath(path) ? path[..path.LastIndexOf("#cue", StringComparison.Ordinal)] : path;

    public static string VirtualPath(string media, int number) => $"{media}#cue{number:00}";

    /// <summary>Разбирает CUE папки и сопоставляет с её аудиофайлами. Читает диск — не в потоке окна.</summary>
    public static Plan Build(IEnumerable<string> cueFiles, IEnumerable<string> audioFiles, Func<string, long> folderOf)
    {
        var plan = new Plan();
        var audio = new AudioFiles(audioFiles);
        var used = new HashSet<string>();
        foreach (var cue in cueFiles)
        {
            CueSheet sheet;
            try { sheet = CueSheet.Read(cue); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                plan.Warnings.Add($"{Path.GetFileName(cue)}: {ex.Message}");
                // Образ с тем же именем, что у CUE, придерживается: временная ошибка чтения — не повод
                // добавить весь образ одним треком и потерять треки CUE.
                foreach (var a in audio.ByStem.All(AudioFiles.Stem(cue)))
                {
                    plan.HeldMedia.Add(a);
                    plan.CoveredMedia.Add(a);
                }
                continue;
            }
            catch (InvalidDataException ex)
            {
                plan.Warnings.Add($"{Path.GetFileName(cue)}: {ex.Message}");
                continue;
            }
            if (sheet.Tracks.Count == 0) { plan.Warnings.Add($"{Path.GetFileName(cue)}: нет треков"); continue; }
            var cueModified = Modified(cue);
            var mediaFor = new Dictionary<string, string>();
            foreach (var name in sheet.Files)
            {
                if (Resolve(name, cue, sheet.Files.Count, audio) is { } media) mediaFor[name] = media;
            }
            // Одной строкой на CUE: у тестера 286 строк при каждом запуске вытесняли из отчёта всё остальное (e3e198).
            if (sheet.Files.Where(f => !mediaFor.ContainsKey(f)).ToList() is { Count: > 0 } missing)
                plan.Warnings.Add($"{Path.GetFileName(cue)}: не найден файл «{missing[0]}»" + (missing.Count > 1 ? $" и ещё {missing.Count - 1}" : ""));
            foreach (var track in sheet.Tracks)
            {
                if (!mediaFor.TryGetValue(track.Start.File, out var media)) continue;
                var path = VirtualPath(media, track.Number);
                // Один образ в двух CUE («Album.cue» и «Album (UTF-8).cue») — берётся первый.
                if (!used.Add(path)) continue;
                var info = new FileInfo(media);
                var mediaModified = Modified(media);
                plan.Entries.Add(new Entry(new DiskFile(path, folderOf(media), info.Exists ? info.Length : 0,
                    Version(cueModified, mediaModified), new[] { cueModified, mediaModified }.Where(d => d != null).Max()),
                    media, cue, sheet, track));
                plan.CoveredMedia.Add(media);
            }
        }
        return plan;
    }

    /// <summary>
    /// Аудиофайл для FILE: точное имя рядом с CUE → то же имя с другим расширением («CDImage.wav» в CUE,
    /// а рядом «CDImage.flac») → для CUE с одним файлом — аудиофайл с именем самого CUE.
    /// </summary>
    public static string? Resolve(string name, string cuePath, int fileCount, AudioFiles audio)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(cuePath))!;
        var candidate = Path.GetFullPath(Path.Combine(dir, name.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
        if (audio.ByPath.TryGet(candidate, out var exact)) return exact;
        if (audio.ByStem.All(AudioFiles.Stem(candidate)) is [var same]) return same;
        return fileCount == 1 && audio.ByStem.All(AudioFiles.Stem(Path.GetFullPath(cuePath))) is [var byCue] ? byCue : null;
    }

    /// <summary>Запись медиатеки для трека CUE; null — трек начинается за концом файла (CUE не от этого образа).</summary>
    public static Track? Metadata(Entry entry, Track media)
    {
        var start = entry.Track.Start.Seconds;
        double? fileDuration = media.Duration > 0 ? media.Duration : null;
        if (fileDuration is { } fd && start >= fd) return null;
        var end = new[] { entry.Track.End, fileDuration }.Where(v => v != null).Min();
        var sheet = entry.Sheet;
        return media with
        {
            Id = 0,
            FilePath = entry.Disk.Path,
            Title = entry.Track.Title ?? $"Трек {entry.Track.Number}",
            Artist = entry.Track.Performer ?? sheet.Performer ?? media.Artist,
            Album = sheet.Title ?? media.Album,
            AlbumArtist = sheet.Performer ?? media.AlbumArtist,
            Genre = sheet.Genre ?? media.Genre,
            Year = sheet.Year ?? media.Year,
            TrackNumber = entry.Track.Number,
            DiscNumber = sheet.DiscNumber ?? media.DiscNumber,
            Duration = end is { } e ? Math.Max(e - start, 0) : 0,
            FileModified = entry.Disk.FileModified,
            MediaPath = entry.MediaPath,
            CuePath = entry.CuePath,
            CueStart = start,
            // Конец хранится, только если он задан в CUE: последний трек играет до конца файла.
            CueEnd = entry.Track.End,
            // Теги образа (BPM, тональность, ReplayGain всего файла) к отдельным трекам не относятся;
            // ReplayGain — из CUE (REM REPLAYGAIN_*), как на Mac.
            Isrc = Isrc.Normalize(entry.Track.Isrc),
            Bpm = null, MusicalKey = null, CamelotKey = null, Comment = null,
            RgTrackGain = entry.Track.ReplayGainTrackGain, RgTrackPeak = entry.Track.ReplayGainTrackPeak,
            RgAlbumGain = sheet.ReplayGainAlbumGain, RgAlbumPeak = sheet.ReplayGainAlbumPeak,
        };
    }

    /// <summary>
    /// «Дата» трека CUE для сверки: сумма дат CUE и образа (секунды). Неразличимы только замены, при которых оба
    /// файла сохранили дату с точностью до секунды и образ — размер (так же, как для обычных файлов).
    /// </summary>
    public static double? Version(double? cueModified, double? mediaModified) =>
        cueModified is { } c && mediaModified is { } m ? c + m : cueModified ?? mediaModified;

    private static double? Modified(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0 : null;
    }
}

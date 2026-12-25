using Donskikh.Audio.Conversion;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Трек из CUE-образа для переноса наружу (Проводник, Telegram, почта, DJ-программа) — его отрезок, сохранённый во временный
/// WAV без потерь, как <c>TrackFileExport</c> на Mac: иначе вместо песни ушёл бы весь альбом. Имя — «Исполнитель - Название.wav»;
/// каждый перенос — в своей папке (два трека с одинаковым названием не затрут друг друга). Старые копии убираются при запуске.
/// </summary>
public static class CueTrackExport
{
    /// <summary>Сколько треков CUE за один перенос (каждый — отдельная запись WAV перед началом перетаскивания).</summary>
    public const int MaxPerDrag = 20;

    public static string TemporaryDirectory => Path.Combine(Path.GetTempPath(), "DONSKIKH Drag");

    /// <summary>Имя файла: «Исполнитель - Название.wav», без запрещённых в Windows знаков.</summary>
    public static string FileName(Track track)
    {
        var parts = new[] { track.Artist, track.Title }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim());
        var name = string.Join(" - ", parts);
        if (name.Length == 0) name = Path.GetFileNameWithoutExtension(track.AudioPath);
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        name = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (name.Length > 120) name = name[..120].TrimEnd(' ', '.');
        return (name.Length == 0 ? "Track" : name) + ".wav";
    }

    /// <summary>Отрезок трека CUE во временный WAV (разрядность — как у образа: 24 бита для 24-битных, иначе 16).</summary>
    public static string Export(Track track, string? directory = null, CancellationToken ct = default)
    {
        if (!track.IsCueTrack) throw new ArgumentException("Не трек из CUE", nameof(track));
        if (!File.Exists(track.AudioPath)) throw new FileNotFoundException("Нет файла образа", track.AudioPath);
        var folder = Path.Combine(directory ?? TemporaryDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, FileName(track));
        var format = AudioConverter.SourceBits(track.AudioPath) > 16 ? ConversionFormat.Wav24 : ConversionFormat.Wav16;
        AudioConverter.Convert(track.AudioPath, track.CueStart ?? 0, track.CueEnd, target, format, ct: ct);
        return target;
    }

    /// <summary>Убирает копии прошлых переносов старше суток (вызывается при запуске; брошенное в Проводник — уже скопировано).</summary>
    public static void CleanOld(string? directory = null, TimeSpan? age = null)
    {
        var root = directory ?? TemporaryDirectory;
        if (!Directory.Exists(root)) return;
        var limit = DateTime.UtcNow - (age ?? TimeSpan.FromDays(1));
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(folder) < limit) Directory.Delete(folder, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                AppLog.Info($"Временная копия переноса не удалена: {e.Message}");
            }
        }
    }
}

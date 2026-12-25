namespace Donskikh.Core.Library;

/// <summary>
/// Расширения, которые принимает медиатека: как <c>AudioFileType</c> macOS-версии и форматы, привычные на Windows
/// (OGG, Opus, WMA, APE, WavPack): их читает FFmpeg, теги — TagLibSharp. Видео (MP4, MOV, MKV, WebM, 3GP, AVI, WMV, FLV, TS, MPG) — играет звук
/// основной дорожки; выбрать другую звуковую дорожку, как на Mac, пока нельзя (декодер берёт основную сам).
/// </summary>
public static class AudioFormats
{
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".wav", ".wave", ".aif", ".aiff", ".aifc", ".aac", ".adts", ".m4a", ".m4b",
        ".ogg", ".oga", ".opus", ".wma", ".ape", ".wv", ".w64",
        ".mp4", ".m4v", ".mov", ".mkv", ".mka", ".webm",
        ".3gp", ".3g2", ".avi", ".wmv", ".asf", ".flv", ".ts", ".mts", ".m2ts", ".mpg", ".mpeg",
    };

    /// <summary>Видео: в медиатеке — ради звука (клипы, записи сетов).</summary>
    public static bool IsVideo(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".mkv" or ".webm"
            or ".3gp" or ".3g2" or ".avi" or ".wmv" or ".asf" or ".flv" or ".ts" or ".mts" or ".m2ts" or ".mpg" or ".mpeg";

    /// <summary>
    /// Контейнеры, которых TagLibSharp не знает (FLV, TS, W64, ADTS) или длину которых считает неверно (MPG: 2,46 с
    /// вместо 2,01): теги из них не читаются, длину и частоту звука сообщает декодер (<see cref="MetadataReader.SoundProbe"/>).
    /// </summary>
    public static bool NeedsSoundProbe(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".flv" or ".ts" or ".mts" or ".m2ts" or ".mpg" or ".mpeg"
            or ".w64" or ".adts";

    /// <summary>
    /// Не видео, а исходник TypeScript (или перевод Qt): расширения .ts и .mts у них общие с MPEG-TS. Отсеивается только
    /// то, что точно текст: в потоке всегда есть управляющие байты (номера программ, таблицы), в тексте их нет. Разметку
    /// пакетов здесь не проверяем — размер бывает 188, 192 (камеры) и 204 (эфир), запись начинается с любого места или
    /// обрывается на первом пакете, и годный файл молча пропадал (W10 №16). Открыть ли его, решает декодер.
    /// Файл не открылся — считаем видео: ошибку покажет чтение.
    /// </summary>
    public static bool IsTypeScriptSource(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".ts" or ".mts")) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[4096];
            var n = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            // UTF-16: нулевые байты есть и в тексте — узнаётся по метке в начале и латинскому знаку за ней.
            if (n >= 4 && (head[0], head[1], head[3]) is (0xFF, 0xFE, 0) || n >= 4 && (head[0], head[1], head[2]) is (0xFE, 0xFF, 0)) return true;
            return !head.AsSpan(0, n).ContainsAnyInRange((byte)0, (byte)8) && !head.AsSpan(0, n).ContainsAnyInRange((byte)14, (byte)31);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static bool IsSupported(string path) => Extensions.Contains(Path.GetExtension(path));

    /// <summary>Имя формата, если кодек не уточнён по содержимому файла.</summary>
    public static string DefaultFormatName(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp3" => "MP3",
        ".flac" => "FLAC",
        ".wav" or ".wave" => "WAV",
        ".aif" or ".aiff" or ".aifc" => "AIFF",
        ".aac" or ".adts" => "AAC",
        ".m4a" => "M4A",
        ".m4b" => "M4B",
        ".ogg" or ".oga" => "OGG",
        ".opus" => "OPUS",
        ".wma" => "WMA",
        ".ape" => "APE",
        ".wv" => "WV",
        ".w64" => "W64",
        ".mp4" or ".m4v" => "MP4",
        ".mov" => "MOV",
        ".mkv" or ".mka" => "MKV",
        ".webm" => "WEBM",
        ".3gp" => "3GP",
        ".3g2" => "3G2",
        ".avi" => "AVI",
        ".wmv" or ".asf" => "WMV",
        ".flv" => "FLV",
        ".ts" or ".mts" or ".m2ts" => "TS",
        ".mpg" or ".mpeg" => "MPG",
        _ => "?",
    };
}

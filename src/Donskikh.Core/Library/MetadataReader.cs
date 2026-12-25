using Donskikh.Core.Models;

namespace Donskikh.Core.Library;

/// <summary>
/// Теги и технические свойства файла через TagLibSharp (ID3v2, Vorbis/FLAC, MP4, RIFF, AIFF).
/// Если теги прочитать нельзя — трек всё равно добавляется: название из имени файла.
/// </summary>
public static class MetadataReader
{
    /// <summary>Длина (секунды), частота и каналы звука по декодеру; null — не открылся. Подключает приложение: ядро о FFmpeg не знает.</summary>
    public static Func<string, (double Duration, int SampleRate, int Channels)?>? SoundProbe { get; set; }

    /// <summary>
    /// Теги файла на чтение. MOV, 3GP и 3G2 — тот же контейнер ISO, что MP4, но TagLibSharp не знает этих расширений;
    /// ASF — контейнер WMA/WMV.
    /// </summary>
    public static TagLib.File OpenTags(string path, TagLib.ReadStyle style = TagLib.ReadStyle.Average) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mov" or ".3gp" or ".3g2" => TagLib.File.Create(path, "video/mp4", style),
        ".asf" => TagLib.File.Create(path, "video/x-ms-asf", style),
        _ => TagLib.File.Create(path, style),
    };

    public static Track Read(string path, long? folderId, double now)
    {
        var info = new FileInfo(path);
        var fileModified = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0;
        var fallbackTitle = Path.GetFileNameWithoutExtension(path);
        var format = AudioFormats.DefaultFormatName(path);

        if (AudioFormats.NeedsSoundProbe(path))
        {
            // Занятый или недоступный файл — ошибка наверх, как ниже: запасной трек затёр бы известную длину.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
            var sound = SoundProbe?.Invoke(path);
            return Untagged() with
            {
                Duration = sound?.Duration ?? 0,
                SampleRate = sound?.SampleRate is > 0 and var rate ? rate : null,
                Channels = sound?.Channels is > 0 and var channels ? channels : null,
            };
        }

        Track Untagged() => new()
        {
            FilePath = path,
            FolderId = folderId,
            Title = fallbackTitle,
            Format = format,
            FileSize = info.Length,
            DateAdded = now,
            FileModified = fileModified,
        };

        try
        {
            using var file = OpenTags(path);
            var tag = file.Tag;
            var props = file.Properties;

            // ALAC и AAC внутри M4A различаются кодеком (как в macOS-версии).
            // TagLibSharp: «MPEG-4 Audio (alac)» / «MPEG-4 Audio (mp4a)»; в списке бывают null.
            if (format == "M4A")
            {
                var codec = props?.Codecs?.FirstOrDefault(c => c != null)?.Description ?? "";
                if (codec.Contains("alac", StringComparison.OrdinalIgnoreCase)) format = "ALAC";
                else if (codec.Contains("mp4a", StringComparison.OrdinalIgnoreCase) ||
                         codec.Contains("AAC", StringComparison.OrdinalIgnoreCase)) format = "AAC";
            }

            // TagLibSharp отдаёт битрейт в кбит/с, но для ADTS-AAC — в бит/с.
            int? bitrate = props?.AudioBitrate switch
            {
                null or <= 0 => null,
                > 20_000 and var bps => bps,
                var kbps => kbps * 1000,
            };

            var key = NullIfBlank(tag.InitialKey);
            var serato = DJ.SeratoTags.ReadBeatGrid(file);
            return new Track
            {
                FilePath = path,
                FolderId = folderId,
                Title = NullIfBlank(tag.Title) ?? fallbackTitle,
                Artist = NullIfBlank(tag.FirstPerformer),
                Album = NullIfBlank(tag.Album),
                AlbumArtist = NullIfBlank(tag.FirstAlbumArtist),
                Genre = NullIfBlank(tag.FirstGenre),
                Year = tag.Year > 0 ? (int)tag.Year : null,
                TrackNumber = tag.Track > 0 ? (int)tag.Track : null,
                DiscNumber = tag.Disc > 0 ? (int)tag.Disc : null,
                Duration = props?.Duration.TotalSeconds ?? 0,
                Bitrate = bitrate,
                SampleRate = props?.AudioSampleRate > 0 ? props.AudioSampleRate : null,
                Channels = props?.AudioChannels > 0 ? props.AudioChannels : null,
                Format = format,
                FileSize = info.Length,
                Bpm = tag.BeatsPerMinute > 0 ? tag.BeatsPerMinute : null,
                MusicalKey = key,
                CamelotKey = Camelot.FromKey(key),
                DateAdded = now,
                FileModified = fileModified,
                Comment = NullIfBlank(tag.Comment),
                Composer = NullIfBlank(tag.FirstComposer),
                Grouping = NullIfBlank(tag.Grouping),
                Label = NullIfBlank(tag.Publisher),
                Remixer = NullIfBlank(tag.RemixedBy),
                RgTrackGain = Gain(tag.ReplayGainTrackGain),
                RgTrackPeak = Peak(tag.ReplayGainTrackPeak),
                RgAlbumGain = Gain(tag.ReplayGainAlbumGain),
                RgAlbumPeak = Peak(tag.ReplayGainAlbumPeak),
                SeratoBpm = serato?.Bpm,
                SeratoFirstBeat = serato?.FirstBeat,
                Isrc = ReadIsrc(file),
            };
        }
        // Файл занят другой программой или нет доступа — это не «плохой файл»: ошибка уходит наверх (проверка папки
        // считает его непрочитанным и не трогает запись) — иначе запасной трек затирал настоящие теги (аудит 01.12, P1).
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && !CanOpen(path)) { throw; }
        catch (Exception ex) when (Tagging.IsReadFailure(ex))
        {
            return Untagged();
        }
    }

    /// <summary>Только ISRC файла (дочитывание у старых треков); ошибки чтения — наверх.</summary>
    public static string? ReadIsrc(string path)
    {
        using var file = OpenTags(path, TagLib.ReadStyle.None);
        return ReadIsrc(file);
    }

    /// <summary>
    /// ID3v2 TSRC (MP3, WAV, AIFF), Vorbis ISRC (FLAC, OGG, Opus), MP4 «----:com.apple.iTunes:ISRC» (регистр у редакторов
    /// тегов разный), ASF WM/ISRC (WMA), APE ISRC. Первый верный код: испорченный в одном теге не закрывает другой.
    /// </summary>
    private static string? ReadIsrc(TagLib.File file)
    {
        IEnumerable<string?> Values()
        {
            yield return file.GetTag(TagLib.TagTypes.Id3v2, false)?.ISRC;
            if (file.GetTag(TagLib.TagTypes.Xiph, false) is TagLib.Ogg.XiphComment xiph)
                foreach (var v in xiph.GetField("ISRC")) yield return v;
            if (file.GetTag(TagLib.TagTypes.Apple, false) is TagLib.Mpeg4.AppleTag apple)
                foreach (var name in new[] { "ISRC", "isrc" })
                    foreach (var v in apple.GetDashBoxes("com.apple.iTunes", name) ?? []) yield return v;
            if (file.GetTag(TagLib.TagTypes.Asf, false) is TagLib.Asf.Tag asf) yield return asf.GetDescriptorString("WM/ISRC", "ISRC");
            if (file.GetTag(TagLib.TagTypes.Ape, false) is TagLib.Ape.Tag ape) yield return ape.GetItem("ISRC")?.ToString();
        }
        return Values().Select(Isrc.Normalize).FirstOrDefault(v => v != null);
    }

    // TagLibSharp читает ReplayGain из ID3v2 (TXXX), Vorbis/FLAC, MP4 и APE; нет значения — NaN.
    private static double? Gain(double v) => double.IsFinite(v) && v is >= -60 and <= 60 ? v : null;
    private static double? Peak(double v) => double.IsFinite(v) && v is > 0 and <= 10 ? v : null;

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Файл сейчас открывается на чтение (обрезанный файл открывается, занятый или без доступа — нет).</summary>
    private static bool CanOpen(string path)
    {
        try { using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

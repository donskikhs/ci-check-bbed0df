using System.Globalization;

namespace Donskikh.Core.Tags;

public enum TagField { Title, Artist, Album, AlbumArtist, Genre, Year, TrackNumber, DiscNumber, Bpm, Key, Comment, Composer, Grouping }

/// <summary>
/// Правка тегов (как <c>TagEdit</c> на Mac): меняются только поля из <see cref="Values"/> (пустая строка — стереть),
/// обложка — оставить / заменить / убрать. Для нескольких треков сразу — одна правка на все.
/// </summary>
public sealed class TagEdit
{
    public Dictionary<TagField, string?> Values { get; } = [];
    /// <summary>null — обложку не трогать; пустой массив — убрать; иначе — новая картинка (JPEG/PNG).</summary>
    public byte[]? Artwork { get; set; }
    public bool HasChanges => Values.Count > 0 || Artwork != null;
}

/// <summary>
/// Запись тегов в файл через TagLibSharp (ID3v2 в MP3/WAV/AIFF, Vorbis в FLAC/OGG, MP4 в M4A, APE, WMA).
/// Безопасно, как <c>AtomicFileRewriter</c> на Mac (<see cref="SafeRewrite"/>): правится копия рядом с файлом, затем копия атомарно
/// заменяет оригинал — при сбое (диск полон, файл занят) оригинал остаётся целым. Чужие теги и кадры
/// (метки Serato, ReplayGain, обложки других типов) не трогаются.
/// </summary>
public static class TagWriter
{
    /// <summary>Можно ли записать теги в этот файл (иначе правка — только в медиатеке).</summary>
    public static bool CanWrite(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".flac" or ".m4a" or ".m4b" or ".mp4" or ".aif" or ".aiff"
            or ".aifc" or ".wav" or ".ogg" or ".oga" or ".opus" or ".wma" or ".ape" or ".wv";

    public static bool CanWriteArtwork(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".flac" or ".m4a" or ".m4b" or ".mp4" or ".aif" or ".aiff";

    /// <returns>Какую версию файла правили и какая получилась; null — менять было нечего.</returns>
    public static (FileStamp Source, FileStamp Result)? Write(string path, TagEdit edit)
    {
        if (!edit.HasChanges) return null;
        if (!CanWrite(path)) throw new NotSupportedException($"Теги в «{Path.GetExtension(path)}» не записываются");
        return SafeRewrite.Run(path, temp =>
        {
            DJ.SeratoMarkup.RefuseSplitFlac(temp);
            using var file = TagLib.File.Create(temp);
            var tag = file.Tag;
            // Для MP3 — ID3v2.4 (UTF-8), как пишут DJ-программы. В других форматах ID3 не создаём.
            if (Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase) &&
                file.GetTag(TagLib.TagTypes.Id3v2, true) is TagLib.Id3v2.Tag id3) id3.Version = 4;
            foreach (var (field, raw) in edit.Values) Apply(tag, field, string.IsNullOrWhiteSpace(raw) ? null : raw.Trim());
            if (edit.Artwork is { } art)
            {
                var others = tag.Pictures.Where(p => p.Type != TagLib.PictureType.FrontCover).ToList();
                if (art.Length > 0)
                    others.Insert(0, new TagLib.Picture(new TagLib.ByteVector(art))
                    {
                        Type = TagLib.PictureType.FrontCover,
                        MimeType = art.Length > 3 && art[0] == 0x89 && art[1] == 0x50 ? "image/png" : "image/jpeg",
                    });
                tag.Pictures = [.. others];
            }
            file.Save();
        });
    }

    private static void Apply(TagLib.Tag tag, TagField field, string? value)
    {
        switch (field)
        {
            case TagField.Title: tag.Title = value; break;
            case TagField.Artist: tag.Performers = value == null ? [] : [value]; break;
            case TagField.Album: tag.Album = value; break;
            case TagField.AlbumArtist: tag.AlbumArtists = value == null ? [] : [value]; break;
            case TagField.Genre: tag.Genres = value == null ? [] : [value]; break;
            case TagField.Year: tag.Year = Number(value, field); break;
            case TagField.TrackNumber: tag.Track = Number(value, field); break;
            case TagField.DiscNumber: tag.Disc = Number(value, field); break;
            case TagField.Bpm:
                tag.BeatsPerMinute = value == null ? 0
                    : double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var bpm) && bpm is > 0 and < 1000
                        ? (uint)Math.Round(bpm) : throw new FormatException($"BPM — число: «{value}»");
                break;
            case TagField.Key: tag.InitialKey = value; break;
            case TagField.Comment: tag.Comment = value; break;
            case TagField.Composer: tag.Composers = value == null ? [] : [value]; break;
            case TagField.Grouping: tag.Grouping = value; break;
        }
    }

    private static uint Number(string? value, TagField field) =>
        value == null ? 0 : uint.TryParse(value, out var n) ? n : throw new FormatException($"{field}: нужно целое число, а не «{value}»");
}

/// <summary>
/// Правка тегов треков медиатеки: в файл (если формат позволяет) и в базу. Трек CUE и форматы без
/// записи тегов — только в медиатеке (как на Mac). Возвращает, сколько файлов записано и что не удалось.
/// </summary>
public static class TagEditing
{
    public sealed record Result(int WrittenToFiles, int LibraryOnly, IReadOnlyList<string> Errors);

    public static Result Apply(Database.LibraryRepository repo, IReadOnlyList<Models.Track> tracks, TagEdit edit)
    {
        int files = 0, libraryOnly = 0;
        var errors = new List<string>();
        foreach (var track in tracks)
        {
            try
            {
                if (!track.IsCueTrack && TagWriter.CanWrite(track.FilePath) && File.Exists(track.FilePath))
                {
                    // Метки Serato уже прочитаны — после нашей записи они те же: перечитывание вернуло бы удалённые на панели.
                    // Сверяется та версия, которую правили: метки, появившиеся в файле перед самой правкой, ещё не прочитаны.
                    if (TagWriter.Write(track.FilePath, edit) is { } w) repo.MoveSeratoStamp(track.Id, w.Source, w.Result);
                    var fresh = Library.MetadataReader.Read(track.FilePath, track.FolderId, track.DateAdded);
                    // Файл изменили мы сами, звук тот же: анализ BPM/тональности и рассчитанная громкость
                    // сохраняются (как на Mac 1.1.8) — сначала отметка «файл такой», затем теги из файла.
                    repo.SetFileStamp(track.Id, fresh.FileModified ?? 0, fresh.FileSize);
                    repo.UpsertTrack(fresh);
                    repo.SetArtworkPath(track.Id, null); // обложка перечитается
                    files++;
                }
                else
                {
                    repo.UpdateTags(track.Id, edit.Values);
                    libraryOnly++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException
                                           or TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
            {
                AppLog.Error($"Теги не записаны: {track.FilePath}", ex);
                errors.Add($"{Path.GetFileName(track.AudioPath)}: {ex.Message}");
            }
        }
        return new Result(files, libraryOnly, errors);
    }
}

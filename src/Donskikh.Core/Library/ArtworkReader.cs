namespace Donskikh.Core.Library;

/// <summary>
/// Обложка трека, как <c>ArtworkService</c> на Mac: сначала картинка из тегов (передняя обложка, затем
/// любая), иначе файл рядом — cover/folder/front.jpg|png. Возвращает байты картинки или null.
/// </summary>
public static class ArtworkReader
{
    private static readonly string[] SideFiles =
        ["cover.jpg", "cover.png", "folder.jpg", "folder.png", "front.jpg", "front.png", "albumart.jpg"];

    public static byte[]? Read(string audioPath)
    {
        try
        {
            using var file = TagLib.File.Create(audioPath);
            var pictures = file.Tag.Pictures;
            var picture = pictures.FirstOrDefault(p => p.Type == TagLib.PictureType.FrontCover) ?? pictures.FirstOrDefault();
            if (picture?.Data?.Data is { Length: > 0 } bytes) return bytes;
        }
        catch (Exception ex) when (Tagging.IsReadFailure(ex))
        {
        }

        var dir = Path.GetDirectoryName(audioPath);
        if (dir == null || !Directory.Exists(dir)) return null;
        foreach (var name in SideFiles)
        {
            var candidate = Directory.EnumerateFiles(dir)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
            if (candidate == null) continue;
            try { return File.ReadAllBytes(candidate); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }
}

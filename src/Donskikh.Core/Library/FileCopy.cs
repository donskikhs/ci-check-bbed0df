namespace Donskikh.Core.Library;

/// <summary>
/// Треки, брошенные на папку медиатеки, копируются в неё (как <c>copyTracksToFolder</c> на Mac): одноимённый файл
/// не затирается — копия получает «(copy 1)», «(copy 2)»…; файл, уже лежащий в этой папке, не копируется.
/// </summary>
public static class FileCopy
{
    public sealed record Result(IReadOnlyList<string> Copied, int Skipped, IReadOnlyList<string> Errors);

    public static Result CopyInto(IEnumerable<string> sources, string targetFolder, CancellationToken ct = default)
    {
        Directory.CreateDirectory(targetFolder);
        var copied = new List<string>();
        var errors = new List<string>();
        var skipped = 0;
        foreach (var source in sources.Distinct(FolderPath.Comparer))
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(source)) { skipped++; continue; }
            var name = Path.GetFileName(source);
            if (FolderPath.Comparer.Equals(Path.GetFullPath(Path.Combine(targetFolder, name)), Path.GetFullPath(source))) { skipped++; continue; }
            var destination = FreeName(targetFolder, name);
            try
            {
                File.Copy(source, destination, overwrite: false);
                copied.Add(destination);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{name}: {ex.Message}");
            }
        }
        return new Result(copied, skipped, errors);
    }

    /// <summary>Свободное имя: «Трек.mp3», занято — «Трек (copy 1).mp3», «Трек (copy 2).mp3»…</summary>
    public static string FreeName(string folder, string fileName)
    {
        var destination = Path.Combine(folder, fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var n = 1; File.Exists(destination) || Directory.Exists(destination); n++)
            destination = Path.Combine(folder, $"{stem} (copy {n}){ext}");
        return destination;
    }
}

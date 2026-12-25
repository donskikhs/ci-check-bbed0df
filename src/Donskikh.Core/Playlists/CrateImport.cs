using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.Core.Playlists;

/// <summary>
/// «Импорт кретов Serato…» (как <c>importSeratoCrates</c> на Mac): из каждого крета — плейлист с теми же треками
/// (название и вложенность — из имени файла: «Родитель%%Вложенный.crate»), либо записи крета — в конец
/// выбранного обычного плейлиста. Треки ищутся в медиатеке по пути; файла нет в медиатеке, но он есть на диске —
/// добавляется; нет на диске — «недоступен».
/// </summary>
public static class CrateImport
{
    public sealed record Result(long PlaylistId, int Found, int Added, int Unavailable);

    public static Result Import(LibraryRepository repo, string crateFile, IReadOnlyList<Track> all, long? appendTo = null)
    {
        var paths = SeratoCrates.PlaylistFiles(crateFile);
        var matcher = new PlaylistPathMatcher(all.Select(t => (t.Id, t.FilePath)));
        var importer = new LibraryImporter(repo.Database);
        var ids = new List<long>();
        int found = 0, added = 0, unavailable = 0;
        foreach (var path in paths)
        {
            if (matcher.Match(path) is { } id) { ids.Add(id); found++; continue; }
            if (File.Exists(path) && AudioFormats.IsSupported(path) && importer.ImportFiles([path]) is [var newId])
            {
                ids.Add(newId);
                added++;
                continue;
            }
            unavailable++;
        }

        long target;
        if (appendTo is { } chosen) target = chosen;
        else
        {
            var names = SeratoCrates.PlaylistPath(crateFile);
            if (names.Length == 0) names = [Path.GetFileNameWithoutExtension(crateFile)];
            var existing = repo.Playlists();
            long? parent = null;
            target = 0;
            for (var depth = 0; depth < names.Length; depth++)
            {
                var name = names[depth];
                var leaf = depth == names.Length - 1;
                if (!leaf && existing.FirstOrDefault(p => p.Name == name && p.ParentId == parent && !p.IsSmart) is { } folder)
                {
                    parent = folder.Id;
                    continue;
                }
                var created = repo.CreatePlaylist(name, parent);
                if (leaf) target = created; else parent = created;
            }
        }
        repo.AppendToPlaylist(target, ids);
        return new Result(target, found, added, unavailable);
    }
}

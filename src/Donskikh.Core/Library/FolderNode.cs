namespace Donskikh.Core.Library;

/// <summary>
/// Подпапка папки медиатеки (как на диске) — перенос <c>FolderNode</c> с Mac. Узлы строятся по путям
/// треков, поэтому пустые подпапки (без музыки) не показываются.
/// </summary>
public sealed record FolderNode(long FolderId, string Path, string Name, int TrackCount, IReadOnlyList<FolderNode> Children)
{
    public static IReadOnlyList<FolderNode> Tree(long folderId, string rootPath, IEnumerable<string> filePaths)
    {
        var root = new Builder();
        foreach (var path in filePaths)
        {
            if (FolderPath.Rest(rootPath, path) is not { } rest) continue;
            var parts = rest.Split('/', '\\');
            var node = root;
            for (var i = 0; i < parts.Length - 1; i++) // без имени файла
            {
                if (parts[i].Length == 0) continue;
                if (!node.Children.TryGetValue(parts[i], out var child)) node.Children[parts[i]] = child = new Builder();
                child.Count++;
                node = child;
            }
        }
        return Make(folderId, root, FolderPath.Stored(rootPath).TrimEnd('/', '\\'));
    }

    private static List<FolderNode> Make(long folderId, Builder builder, string basePath) =>
        builder.Children
            .Select(kv =>
            {
                var path = basePath + System.IO.Path.DirectorySeparatorChar + kv.Key;
                return new FolderNode(folderId, path, kv.Key, kv.Value.Count, Make(folderId, kv.Value, path));
            })
            .OrderBy(n => n.Name, NaturalComparer.Instance)
            .ToList();

    private sealed class Builder
    {
        public int Count;
        public Dictionary<string, Builder> Children { get; } = new(FolderPath.Comparer);
    }
}

/// <summary>Сравнение «как в Проводнике/Finder»: числа по значению (Сет 2 раньше Сет 10), без учёта регистра.</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (x == null || y == null) return string.Compare(x, y, StringComparison.Ordinal);
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;
                var a = x[si..i].TrimStart('0');
                var b = y[sj..j].TrimStart('0');
                if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
                var c = string.CompareOrdinal(a, b);
                if (c != 0) return c;
            }
            else
            {
                var c = string.Compare(x[i].ToString(), y[j].ToString(), StringComparison.CurrentCultureIgnoreCase);
                if (c != 0) return c;
                i++;
                j++;
            }
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}

using System.Diagnostics;

namespace Donskikh.Core.Library;

/// <summary>
/// Записи медиатеки по физическому файлу (Mac M28): кандидаты — по имени файла, совпадение решает
/// <see cref="PathCanon.Key"/>, поэтому запись находится под любым написанием пути.
/// </summary>
public sealed class TrashRowIndex
{
    /// <param name="Loose">Добавлена отдельным файлом: только она может указывать на ссылку с другим именем.</param>
    public readonly record struct Source(TrashRow Row, bool Loose);

    /// <summary>Ключи одного имени («01.flac» у тысяч альбомов) считаются раз на это время: ссылку на папку могли поменять.</summary>
    private static readonly TimeSpan KeyLifetime = TimeSpan.FromSeconds(2);

    private readonly Dictionary<string, List<Source>> _byFile = [], _bySheet = [];
    private readonly Dictionary<(bool Sheet, string Name), (long At, Dictionary<string, List<TrashRow>> Rows)> _keyed = [];
    private readonly object _gate = new();

    /// <summary>Метка базы: пока она та же, записи не перечитываются.</summary>
    public string Token { get; private set; }

    private readonly HashSet<long> _removed = [];

    /// <summary>Корзина сама убрала эти записи, и больше в базе ничего не менялось: всё остальное перечитывать незачем.</summary>
    internal void Removed(IEnumerable<long> ids, string token)
    {
        _removed.UnionWith(ids);
        Token = token;
    }

    public TrashRowIndex(IEnumerable<Source> rows, string token)
    {
        Token = token;
        var canon = new PathCanon();
        foreach (var source in rows)
        {
            Add(_byFile, source.Row.SoundPath, source, canon);
            if (source.Row.CuePath is { } sheet) Add(_bySheet, sheet, source, canon);
        }
    }

    private static void Add(Dictionary<string, List<Source>> map, string path, Source source, PathCanon canon)
    {
        foreach (var name in Names(path, source.Loose, canon))
            if (map.TryGetValue(name, out var list)) list.Add(source); else map[name] = [source];
    }

    /// <summary>Записи, которые звучат из <paramref name="files"/> или взяты из листов <paramref name="sheets"/>.</summary>
    public List<TrashRow> Rows(IEnumerable<string> files, IEnumerable<string> sheets)
    {
        var canon = new PathCanon();
        var found = new SortedDictionary<long, TrashRow>();
        void Collect(IEnumerable<string> paths, bool sheet)
        {
            foreach (var path in paths.Distinct())
            {
                var key = canon.Key(path);
                foreach (var name in Names(path, following: true, canon))
                    if (Keys(sheet, name).TryGetValue(key, out var rows))
                        foreach (var row in rows.Where(r => !_removed.Contains(r.Id))) found[row.Id] = row;
            }
        }
        Collect(files, false);
        Collect(sheets, true);
        return [.. found.Values];
    }

    private Dictionary<string, List<TrashRow>> Keys(bool sheet, string name)
    {
        lock (_gate)
        {
            if (_keyed.TryGetValue((sheet, name), out var known) && Stopwatch.GetElapsedTime(known.At) < KeyLifetime) return known.Rows;
            var canon = new PathCanon();
            var rows = new Dictionary<string, List<TrashRow>>();
            foreach (var source in (sheet ? _bySheet : _byFile).GetValueOrDefault(name) ?? [])
            {
                var key = canon.Key(sheet ? source.Row.CuePath! : source.Row.SoundPath, source.Loose);
                if (rows.TryGetValue(key, out var list)) list.Add(source.Row); else rows[key] = [source.Row];
            }
            _keyed[(sheet, name)] = (Stopwatch.GetTimestamp(), rows);
            return rows;
        }
    }

    private static HashSet<string> Names(string path, bool following, PathCanon canon)
    {
        var names = new HashSet<string> { PathCanon.Loose(Path.GetFileName(path)) };
        if (following) names.Add(PathCanon.Loose(Path.GetFileName(canon.Physical(path))));
        return names;
    }
}

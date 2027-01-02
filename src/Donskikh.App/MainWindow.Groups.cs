using System.Globalization;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Models;
using Track = Donskikh.Core.Models.Track;

namespace Donskikh.App;

/// <summary>
/// Разделы внутри плейлиста (чат 24.12, «группировка, как в AIMP»; автор: «подпапки в плейлистах»). Подпапка — вложенный
/// плейлист: его треки и раньше шли в списке родителя, теперь у них есть заголовок, раздел сворачивается, в него можно
/// перетащить. Второй вид — по папкам на диске. Только показ: порядок и состав плейлиста от него не меняются.
/// </summary>
public partial class MainWindow
{
    internal enum PlaylistGrouping { Subfolders, DiskFolders, None }

    /// <summary>Раздел списка; <see cref="PlaylistId"/> — у подпапки.</summary>
    internal sealed record RowGroup(string Key, string Title, long? PlaylistId = null)
    {
        public override string ToString() => Title; // так заголовок пишет таблица
    }

    private const string GroupingSettingKey = "win.playlistGroups";
    private PlaylistGrouping _grouping;
    /// <summary>Свёрнутые разделы: до закрытия плеера, для каждого плейлиста свои.</summary>
    private readonly HashSet<string> _collapsedGroups = [];

    internal PlaylistGrouping Grouping => _grouping;

    private bool IsRegularPlaylistOpen => _source is TrackSource.Playlist(var id) && !IsSmartPlaylist(id);
    private bool GroupsByDisk => _grouping == PlaylistGrouping.DiskFolders && IsRegularPlaylistOpen;

    private async Task LoadGroupingAsync()
    {
        if (_library == null) return;
        _grouping = await _library.Run(r => r.Setting(GroupingSettingKey)) switch
        {
            "folders" => PlaylistGrouping.DiskFolders, "none" => PlaylistGrouping.None, _ => PlaylistGrouping.Subfolders,
        };
    }

    internal void SetGrouping(PlaylistGrouping grouping)
    {
        _grouping = grouping;
        var value = grouping switch { PlaylistGrouping.DiskFolders => "folders", PlaylistGrouping.None => "none", _ => "sub" };
        _ = _library?.Run(r => r.SetSetting(GroupingSettingKey, value));
        ApplyView(keepScroll: true);
    }

    private void SetupGroups()
    {
        var menu = new ContextMenu();
        GroupButton.Click += (_, _) =>
        {
            menu.Items.Clear();
            void Add(string header, PlaylistGrouping value)
            {
                var item = new MenuItem { Header = header, ToggleType = MenuItemToggleType.Radio, IsChecked = _grouping == value };
                item.Click += (_, _) => SetGrouping(value);
                menu.Items.Add(item);
            }
            Add(L.T("По подпапкам плейлиста"), PlaylistGrouping.Subfolders);
            Add(L.T("По папкам на диске"), PlaylistGrouping.DiskFolders);
            Add(L.T("Без разделов"), PlaylistGrouping.None);
            if (_source is TrackSource.Playlist(var id) && !_djRoots.ContainsKey(id)) // раздел DJ-программы ведёт синхронизация
            {
                menu.Items.Add(new Separator());
                AddItem(menu, L.T("Новая подпапка…"), () => _ = CreatePlaylistAsync(id, [], open: false)); // остаёмся здесь: новый раздел сразу виден, в него бросают
            }
            menu.Open(GroupButton);
        };
        TrackGrid.LoadingRowGroup += (_, e) => { e.RowGroupHeader.IsItemCountVisible = false; e.RowGroupHeader.IsPropertyNameVisible = false; };
        // Раздел сворачивают стрелкой, двойным щелчком или клавишами — всегда у видимого заголовка: по ним и запоминаем.
        void Note(object? sender, RoutedEventArgs e) => Dispatcher.UIThread.Post(NoteCollapsedGroups, DispatcherPriority.Background);
        TrackGrid.AddHandler(PointerReleasedEvent, Note, RoutingStrategies.Bubble, handledEventsToo: true);
        TrackGrid.AddHandler(PointerPressedEvent, Note, RoutingStrategies.Bubble, handledEventsToo: true);
        TrackGrid.AddHandler(KeyUpEvent, Note, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private string CollapsedKey(RowGroup group) => _selectedKey + "|" + group.Key;

    internal void NoteCollapsedGroups()
    {
        foreach (var header in TrackGrid.GetVisualDescendants().OfType<DataGridRowGroupHeader>().Where(h => h.IsVisible))
        {
            if (header.DataContext is not DataGridCollectionViewGroup { Key: RowGroup group } shown
                || header.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault() is not { } arrow) continue;
            // У пустого раздела стрелка всегда «свёрнута» — первый брошенный в него трек иначе сразу спрятался бы.
            if (arrow.IsChecked == false && shown.ItemCount > 0) _collapsedGroups.Add(CollapsedKey(group)); else _collapsedGroups.Remove(CollapsedKey(group));
        }
    }

    /// <summary>Разделы видимых строк по порядку; пусто — делить нечего.</summary>
    private Dictionary<TrackRow, RowGroup> GroupsOf(IReadOnlyList<TrackRow> rows)
    {
        if (!IsRegularPlaylistOpen || _grouping == PlaylistGrouping.None) return [];
        var current = ((TrackSource.Playlist)_source).PlaylistId;
        Func<TrackRow, string> key = GroupsByDisk ? r => r.Track.FolderText : r => (r.PlaylistId ?? current).ToString(CultureInfo.InvariantCulture);
        var parts = rows.GroupBy(key).ToList();
        if (!GroupsByDisk && _rows.All(r => (r.PlaylistId ?? current) == current) && EmptySubfolders().Count == 0) return []; // подпапок нет
        var result = new Dictionary<TrackRow, RowGroup>(rows.Count);
        foreach (var part in parts)
        {
            var playlist = GroupsByDisk ? (long?)null : part.First().PlaylistId ?? current;
            var name = playlist is { } id ? id == current ? L.T("Без подпапки") : SubfolderName(id, current) : DiskFolderName(part.Key);
            var total = TimeSpan.FromSeconds(part.Sum(r => Math.Max(0, r.Track.Duration)));
            var time = total.TotalHours >= 1 ? $"{(int)total.TotalHours}:{total:mm\\:ss}" : total.ToString(@"m\:ss", CultureInfo.InvariantCulture);
            var group = new RowGroup(part.Key, $"{name}  ·  {Plural(part.Count(), "трек", "трека", "треков")}  ·  {time}", playlist);
            foreach (var row in part) result[row] = group;
        }
        return result;
    }

    /// <summary>«Банкет / Медленные» — путь подпапки внутри открытого плейлиста.</summary>
    private string SubfolderName(long id, long root)
    {
        var names = new List<string>();
        for (var at = _playlists.FirstOrDefault(p => p.Id == id); at != null && at.Id != root && names.Count < 32;
             at = _playlists.FirstOrDefault(p => p.Id == at.ParentId)) names.Insert(0, at.Name);
        return string.Join(" / ", names);
    }

    private static string DiskFolderName(string path) => Path.GetFileName(path.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : path;

    private sealed class ByGroup(IReadOnlyDictionary<TrackRow, RowGroup> groups) : DataGridGroupDescription
    {
        public override object GroupKeyFromItem(object item, int level, CultureInfo culture) => groups[(TrackRow)item];
    }

    /// <summary>Подпапки без треков: их раздел тоже показывается, иначе только что созданную подпапку нечем наполнить (голосовое 26.12).</summary>
    private List<RowGroup> EmptySubfolders()
    {
        if (!IsRegularPlaylistOpen || _grouping != PlaylistGrouping.Subfolders || _visible.Count != _rows.Count) return []; // при поиске лишние
        var root = ((TrackSource.Playlist)_source).PlaylistId;
        var parents = _playlists.Where(p => p.ParentId != null).Select(p => p.ParentId!.Value).ToHashSet();
        var filled = _rows.Where(r => r.PlaylistId != null).Select(r => r.PlaylistId!.Value).ToHashSet();
        return Descendants(root).Where(p => !filled.Contains(p.Id) && !parents.Contains(p.Id))
            .Select(p => new RowGroup(p.Id.ToString(CultureInfo.InvariantCulture), $"{SubfolderName(p.Id, root)}  ·  {L.T("пусто, перетащите сюда треки")}", p.Id)).ToList();
    }

    private void AddGroups(DataGridCollectionView view, Dictionary<TrackRow, RowGroup> groups, IEnumerable<TrackRow> rows)
    {
        var empty = EmptySubfolders();
        if (groups.Count == 0 && empty.Count == 0) return;
        var by = new ByGroup(groups);
        // Порядок разделов — как в плейлисте, даже когда внутри треки отсортированы по колонке.
        var keys = rows.Select(r => groups[r]).Distinct().ToList();
        if (empty.Count > 0)
        {
            // Пустой раздел стоит на своём месте среди подпапок, а не в конце.
            var places = Descendants(((TrackSource.Playlist)_source).PlaylistId).Select((p, i) => (p.Id, i)).ToDictionary(p => p.Id, p => p.i);
            int Place(RowGroup g) => g.PlaylistId is { } id && places.TryGetValue(id, out var at) ? at : -1;
            foreach (var group in empty)
            {
                var before = keys.FindIndex(k => Place(k) > Place(group));
                keys.Insert(before < 0 ? keys.Count : before, group);
            }
        }
        by.GroupKeys.AddRange(keys);
        view.GroupDescriptions.Add(by);
    }

    /// <summary>После перечитывания списка свёрнутое остаётся свёрнутым.</summary>
    private void RestoreCollapsedGroups(DataGridCollectionView view)
    {
        if (view.Groups == null || _collapsedGroups.Count == 0) return;
        foreach (var group in view.Groups.OfType<DataGridCollectionViewGroup>().ToList())
            if (group.Key is RowGroup g && _collapsedGroups.Contains(CollapsedKey(g))) TrackGrid.CollapseRowGroup(group, false);
    }

    private IReadOnlyDictionary<TrackRow, RowGroup> _shownGroups = new Dictionary<TrackRow, RowGroup>();
    internal IReadOnlyDictionary<TrackRow, RowGroup> ShownGroups => _shownGroups;

    /// <summary>Строка в свёрнутом разделе: прокрутка к ней сама раскрыла бы его.</summary>
    private bool IsInCollapsedGroup(TrackRow row) =>
        _collapsedGroups.Count > 0 && _shownGroups.TryGetValue(row, out var group) && _collapsedGroups.Contains(CollapsedKey(group));

    /// <summary>Подпапка, на заголовок которой навели.</summary>
    private static long? SubfolderUnder(Avalonia.Input.DragEventArgs e) => SubfolderAt(e.Source);

    private static long? SubfolderAt(object? source) =>
        (source as Avalonia.Visual)?.FindAncestorOfType<DataGridRowGroupHeader>(includeSelf: true)?.DataContext
            is DataGridCollectionViewGroup { Key: RowGroup { PlaylistId: { } id } } ? id : null;

    /// <summary>Подпапка, по заголовку которой щёлкнули правой кнопкой.</summary>
    private long? _menuSubfolder;

    /// <summary>
    /// Меню заголовка подпапки (отчёт 2a8158: «созданную подпапку нельзя удалить или переименовать»): раньше здесь
    /// открывалось меню трека, а нужные пункты были только у вложенного плейлиста в боковой панели.
    /// </summary>
    internal bool BuildSubfolderMenu(ContextMenu menu, long id)
    {
        if (_source is not TrackSource.Playlist(var root) || id == root || _djRoots.ContainsKey(root)) return false;
        if (_playlists.FirstOrDefault(p => p.Id == id) is not { } folder) return false;
        menu.Items.Clear();
        if (Find(PlaylistTree.ItemsSource as IEnumerable<SidebarNode> ?? [], $"playlist:{id}") is { } node)
            AddItem(menu, L.T("Воспроизвести"), () => PlayPlaylist(node), enabled: node.Count > 0);
        AddItem(menu, L.T("Переименовать…"), () => _ = RenamePlaylistAsync(id, folder.Name));
        menu.Items.Add(new Separator());
        AddItem(menu, L.T("Убрать подпапку, треки оставить"), () => _ = DissolveSubfolderAsync(root, id));
        AddItem(menu, L.T("Удалить подпапку с треками…"), () => _ = DeletePlaylistAsync(id, folder.Name));
        return true;
    }

    /// <summary>Подпапки больше нет, а её треки и вложенные подпапки — на уровень выше.</summary>
    internal Task DissolveSubfolderAsync(long root, long id)
    {
        var parent = _playlists.FirstOrDefault(p => p.Id == id)?.ParentId ?? root;
        return ChangePlaylistsAsync(r => r.DissolvePlaylist(id, parent));
    }

    /// <summary>Пункт «Переложить в подпапку» в меню трека.</summary>
    private void AddSubfolderItems(ContextMenu menu, long playlistId, IReadOnlyList<TrackRow> rows)
    {
        if (rows.Count == 0) return;
        var ids = InListOrder(rows.Select(r => r.EntryId!.Value).ToList());
        var move = new MenuItem { Header = L.T("Переложить в подпапку") };
        AddItem(move, L.T("Новая подпапка…"), () => _ = MoveToNewSubfolderAsync(playlistId, ids));
        var inside = Descendants(playlistId);
        if (inside.Count > 0) move.Items.Add(new Separator());
        foreach (var p in inside) AddItem(move, SubfolderName(p.Id, playlistId), () => _ = ChangePlaylistsAsync(r => r.MoveEntriesTo(p.Id, ids, null)));
        if (rows.Any(r => (r.PlaylistId ?? playlistId) != playlistId))
            AddItem(move, L.T("Без подпапки"), () => _ = ChangePlaylistsAsync(r => r.MoveEntriesTo(playlistId, ids, null)));
        menu.Items.Add(move);
    }

    internal async Task MoveToNewSubfolderAsync(long playlistId, IReadOnlyList<long> entryIds, string? nameForTest = null)
    {
        var name = (nameForTest ?? await InputWindow.Ask(this, L.T("Новая подпапка"), L.T("Название подпапки:"), "", L.T("Создать")))?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        await ChangePlaylistsAsync(r => r.MoveEntriesTo(r.CreatePlaylist(name, playlistId), entryIds, null));
    }

    private List<Playlist> Descendants(long root)
    {
        var found = new List<Playlist>();
        void Add(long parent, int depth)
        {
            if (depth > 32) return;
            foreach (var p in _playlists.Where(p => p.ParentId == parent && !p.IsSmart).OrderBy(p => p.SortIndex)) { found.Add(p); Add(p.Id, depth + 1); }
        }
        Add(root, 0);
        return found;
    }

    /// <summary>Записи — в порядке списка, а не в том, в каком их выделяли.</summary>
    private List<long> InListOrder(IReadOnlyCollection<long> entryIds)
    {
        var wanted = entryIds.ToHashSet();
        return _rows.Where(r => r.EntryId is { } e && wanted.Contains(e)).Select(r => r.EntryId!.Value).ToList();
    }
}

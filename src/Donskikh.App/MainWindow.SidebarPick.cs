using Avalonia.Controls;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Несколько папок или плейлистов в панели (Ctrl и Shift, как ⌘ и ⇧ на Mac): открыт тот, на который нажали последним;
/// Delete, «Переместить выше/ниже» и меню — для всех выделенных.
/// </summary>
public partial class MainWindow
{
    private static List<SidebarNode> Picked(TreeView tree) => tree.SelectedItems.OfType<SidebarNode>().DistinctBy(n => n.Key).ToList();

    private void OnTreeSelection(TreeView tree, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        if (NodeToOpen(_selectedKey, e.AddedItems.OfType<SidebarNode>().ToList(), Picked(tree), tree.ItemsSource as IEnumerable<SidebarNode> ?? []) is { } node)
            OnSidebarSelection(node, tree);
    }

    /// <summary>
    /// Что открыть после смены выделения (<c>SidebarView.opened</c> на Mac): пункт, который добавили; открытый остаётся,
    /// пока он выделен; сняли его, а выделенных несколько — верхний из них.
    /// </summary>
    internal static SidebarNode? NodeToOpen(string opened, IReadOnlyList<SidebarNode> added, IReadOnlyList<SidebarNode> picked, IEnumerable<SidebarNode> tree)
    {
        if (added.Count == 1) return added[0];
        if (picked.Any(n => n.Key == opened)) return null;
        var candidates = (added.Count > 0 ? added : picked).Select(n => n.Key).ToHashSet();
        return Flat(tree).FirstOrDefault(n => candidates.Contains(n.Key));
    }

    private static IEnumerable<SidebarNode> Flat(IEnumerable<SidebarNode> nodes) => nodes.SelectMany(n => Flat(n.Children).Prepend(n));

    /// <summary>Панель построена заново (анализ, проверка папок) — выделенные остаются выделенными.</summary>
    private static void RestorePicked(TreeView tree, IReadOnlyList<SidebarNode> nodes, IReadOnlyList<string> keys, string opened)
    {
        if (keys.Count < 2 || !keys.Contains(opened)) return;
        foreach (var key in keys)
            if (key != opened && Find(nodes, key) is { } node) tree.SelectedItems.Add(node);
    }

    /// <summary>Выделенные папки медиатеки (без подпапок), сверху вниз.</summary>
    internal List<long> PickedRootFolders()
    {
        var keys = Picked(FolderTree).Select(n => n.Key).ToHashSet();
        return (FolderTree.ItemsSource as IEnumerable<SidebarNode> ?? [])
            .Where(n => n is { IsRootFolder: true, FolderId: not null } && keys.Contains(n.Key)).Select(n => n.FolderId!.Value).ToList();
    }

    /// <summary>Выделенные плейлисты сверху вниз: без разделов DJ-программ и без вложенных в выделенные.</summary>
    internal List<(long Id, string Name)> PickedPlaylists()
    {
        var keys = Picked(PlaylistTree).Select(n => n.Key).ToHashSet();
        IEnumerable<SidebarNode> Top(IEnumerable<SidebarNode> nodes) =>
            nodes.SelectMany(n => keys.Contains(n.Key) && n.DJSource == null ? [n] : Top(n.Children));
        return Top(PlaylistTree.ItemsSource as IEnumerable<SidebarNode> ?? []).Where(n => n.PlaylistId != null).Select(n => (n.PlaylistId!.Value, n.Title)).ToList();
    }

    private async Task DeletePlaylistsAsync(IReadOnlyList<(long Id, string Name)> playlists)
    {
        if (playlists.Count == 0) return;
        if (playlists.Count == 1) { await DeletePlaylistAsync(playlists[0].Id, playlists[0].Name); return; }
        var nested = playlists.Sum(p => CountNested(p.Id));
        var text = nested == 0
            ? L.F("Удалить выбранные плейлисты ({0})?\n\nТреки останутся в медиатеке. Перед удалением плеер сохранит резервную копию медиатеки.", playlists.Count)
            : L.F("Удалить выбранные плейлисты ({0}) вместе с вложенными ({1})?\n\nТреки останутся в медиатеке. Перед удалением плеер сохранит резервную копию медиатеки.", playlists.Count, nested);
        if (!await MessageWindow.Show(this, L.T("Удалить плейлисты"), text, primary: L.T("Удалить"), secondary: L.T("Отмена"))) return;
        if (!await ProtectedChangeAsync(r => { foreach (var p in playlists) r.DeletePlaylistWithNested(p.Id); })) return;
        AppLog.Info($"Плейлисты удалены: {playlists.Count}, вложенных {nested}");
    }

    private void AddMoveItems(ItemsControl menu)
    {
        AddItem(menu, L.T("Переместить выше"), () => _ = MoveInSidebarAsync(-1), enabled: CanMoveInSidebar(-1));
        AddItem(menu, L.T("Переместить ниже"), () => _ = MoveInSidebarAsync(1), enabled: CanMoveInSidebar(1));
    }

    private bool CanMoveInSidebar(int delta) => SidebarMove(delta) is { } move && !move.Next.SequenceEqual(move.Order);

    private async Task MoveInSidebarAsync(int delta)
    {
        if (SidebarMove(delta) is not { } move || move.Next.SequenceEqual(move.Order)) return;
        await ChangePlaylistsAsync(r => { if (move.Folders) r.ReorderFolders(move.Next); else r.ReorderPlaylists(move.Next); });
    }

    /// <summary>Выделенные папки или плейлисты одного уровня — на место выше или ниже, вместе; null — двигать нечего.</summary>
    private (bool Folders, List<long> Order, List<long> Next)? SidebarMove(int delta)
    {
        if (PickedRootFolders() is { Count: > 0 } folders)
        {
            var order = RootFolders().Select(r => r.Id).ToList();
            return (true, order, MoveBlock(order, folders, delta));
        }
        var playlists = PickedPlaylists().Select(p => p.Id).ToList();
        // Открыт из «Закреплённых»: в списке папок и плейлистов он не выделен, но двигается он.
        if (playlists.Count == 0 && PinnedList.SelectedItem is SidebarNode pin)
        {
            if (pin is { IsRootFolder: true, FolderId: { } folder })
            {
                var order = RootFolders().Select(r => r.Id).ToList();
                return (true, order, MoveBlock(order, [folder], delta));
            }
            if (pin is { PlaylistId: { } pinned, DJSource: null }) playlists.Add(pinned);
        }
        if (playlists.Count == 0 || _playlists.FirstOrDefault(p => p.Id == playlists[0]) is not { } first) return null;
        var siblings = _playlists.Where(p => p.ParentId == first.ParentId).Select(p => p.Id).ToList();
        if (!playlists.All(siblings.Contains)) return null;
        // Разделы DJ-программ стоят в своих местах: обычные плейлисты двигаются мимо них.
        var own = siblings.Where(id => !_djRoots.ContainsKey(id)).ToList();
        var moved = new Queue<long>(MoveBlock(own, playlists, delta));
        return (false, siblings, siblings.Select(id => _djRoots.ContainsKey(id) ? id : moved.Dequeue()).ToList());
    }

    /// <summary>Выделенные вместе — на место выше или ниже первого из них (как на Mac).</summary>
    internal static List<long> MoveBlock(IReadOnlyList<long> order, IReadOnlyCollection<long> moving, int delta)
    {
        var block = order.Where(moving.Contains).ToList();
        var rest = order.Where(id => !moving.Contains(id)).ToList();
        if (block.Count == 0) return order.ToList();
        rest.InsertRange(Math.Clamp(order.ToList().IndexOf(block[0]) + Math.Sign(delta), 0, rest.Count), block);
        return rest;
    }

    // ── Названия в меню ───────────────────────────────────────────────────────

    /// <summary>Обычные плейлисты для меню — с путём («Свадьба › Танцы»): одинаковые имена в разных папках не путаются.</summary>
    internal IReadOnlyList<(Donskikh.Core.Models.Playlist Playlist, string Path)> PlaylistTargets(Func<Donskikh.Core.Models.Playlist, bool>? where = null)
    {
        var byId = _playlists.ToDictionary(p => p.Id);
        string PathOf(Donskikh.Core.Models.Playlist p)
        {
            var names = new List<string> { p.Name };
            var seen = new HashSet<long> { p.Id };
            for (var parent = p.ParentId; parent is { } id && seen.Add(id) && byId.TryGetValue(id, out var up); parent = up.ParentId) names.Insert(0, up.Name);
            return string.Join(" › ", names);
        }
        return _playlists.Where(p => !p.IsSmart && where?.Invoke(p) != false).Select(p => (p, PathOf(p))).ToList();
    }

    /// <summary>Плейлист и всё, что в него вложено.</summary>
    internal HashSet<long> PlaylistSubtree(long id)
    {
        var tree = new HashSet<long> { id };
        for (var before = 0; before != tree.Count;)
        {
            before = tree.Count;
            foreach (var p in _playlists) if (p.ParentId is { } parent && tree.Contains(parent)) tree.Add(p.Id);
        }
        return tree;
    }
}

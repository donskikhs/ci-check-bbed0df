using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Порядок в боковой панели перетаскиванием (как на Mac): папки, плейлисты одного уровня, закреплённые.
/// Delete в панели: плейлист — удалить, папка — убрать из медиатеки, закреплённое — открепить (с вопросом, как в меню).
/// </summary>
public partial class MainWindow
{
    internal sealed record PlaylistDrag(long PlaylistId);
    internal sealed record PinDrag(string Key);

    private static readonly DataFormat<PlaylistDrag> PlaylistFormat = DataFormat.CreateInProcessFormat<PlaylistDrag>("donskikh-playlist");
    private static readonly DataFormat<PinDrag> PinFormat = DataFormat.CreateInProcessFormat<PinDrag>("donskikh-pin");
    private PointerPressedEventArgs? _orderPress;
    private SidebarNode? _orderNode;
    private Control? _orderSource;
    private Point _orderStart;

    private void SetupSidebarOrder()
    {
        foreach (var source in new Control[] { PlaylistTree, PinnedList })
        {
            source.AddHandler(PointerPressedEvent, OnOrderPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            source.AddHandler(PointerMovedEvent, OnOrderPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
            source.AddHandler(PointerReleasedEvent, (_, _) => _orderPress = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        TrackGrid.AddHandler(PointerPressedEvent, OnGroupPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        TrackGrid.AddHandler(PointerMovedEvent, OnOrderPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        TrackGrid.AddHandler(PointerReleasedEvent, (_, _) => _orderPress = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.SetAllowDrop(PinnedList, true);
        PinnedList.AddHandler(DragDrop.DragOverEvent, OnPinDragOver);
        PinnedList.AddHandler(DragDrop.DropEvent, OnPinDrop);
        foreach (var list in new Control[] { FolderTree, PlaylistTree, PinnedList })
            list.AddHandler(KeyDownEvent, OnSidebarKeyDown, RoutingStrategies.Bubble);
    }

    /// <summary>Новый порядок: <paramref name="moved"/> ставится на место <paramref name="target"/> (ниже — после, выше — перед).</summary>
    internal static List<T> MoveTo<T>(IReadOnlyList<T> order, T moved, T target)
    {
        var list = order.ToList();
        var from = list.IndexOf(moved);
        var to = list.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return list;
        list.RemoveAt(from);
        list.Insert(to, moved); // после удаления индекс цели сдвигается — элемент встаёт после цели при движении вниз
        return list;
    }

    internal async Task MoveFolderToAsync(long moved, long target)
    {
        var order = RootFolders().Select(r => r.Id).ToList();
        var next = MoveTo(order, moved, target);
        if (next.SequenceEqual(order)) return;
        await ChangePlaylistsAsync(r => r.ReorderFolders(next));
    }

    /// <summary>Плейлисты — только среди соседей одного уровня (в другую папку плейлистов — пунктом меню).</summary>
    internal async Task MovePlaylistToAsync(long moved, long target)
    {
        if (SiblingPlaylists(PlaylistTree.ItemsSource as IEnumerable<SidebarNode>, moved, target) is not { } siblings) return;
        var next = MoveTo(siblings, moved, target);
        if (next.SequenceEqual(siblings)) return;
        await ChangePlaylistsAsync(r => r.ReorderPlaylists(next));
    }

    private static List<long>? SiblingPlaylists(IEnumerable<SidebarNode>? level, long a, long b)
    {
        var nodes = level?.ToList() ?? [];
        var ids = nodes.Where(n => n.PlaylistId != null).Select(n => n.PlaylistId!.Value).ToList();
        if (ids.Contains(a) && ids.Contains(b)) return ids;
        foreach (var n in nodes)
            if (SiblingPlaylists(n.Children, a, b) is { } found) return found;
        return null;
    }

    internal async Task MovePinToAsync(string moved, string target)
    {
        if (_pins == null) return;
        var next = MoveTo(_pins, moved, target);
        if (next.SequenceEqual(_pins)) return;
        _pins = next;
        await SavePinsAsync();
    }

    // ── Начало перетаскивания плейлиста или закреплённого ────────────────────

    /// <summary>Заголовок подпапки в списке, за который взялись (голосовое 26.12: «разделы нельзя менять местами»).</summary>
    private void OnGroupPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _orderPress = null;
        _menuSubfolder = e.GetCurrentPoint(this).Properties.IsRightButtonPressed ? SubfolderAt(e.Source) : null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.ClickCount > 1 || SubfolderAt(e.Source) is not { } id) return;
        if (Find(PlaylistTree.ItemsSource as IEnumerable<SidebarNode> ?? [], $"playlist:{id}") is not { } node) return;
        _orderPress = e;
        _orderNode = node;
        _orderSource = TrackGrid;
        _orderStart = e.GetPosition(this);
    }

    /// <summary>Раздел тащат на другой раздел (на заголовок или на любую его строку): что и на чьё место; null — нельзя.</summary>
    private (long Moved, long Target)? GroupMoveUnder(object? sender, DragEventArgs e)
    {
        if (sender != TrackGrid || PlaylistDragOf(e) is not { } drag) return null;
        var target = SubfolderAt(e.Source)
            ?? ((e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext as TrackRow)?.PlaylistId;
        return target is { } id && id != drag.PlaylistId
               && SiblingPlaylists(PlaylistTree.ItemsSource as IEnumerable<SidebarNode>, drag.PlaylistId, id) != null ? (drag.PlaylistId, id) : null;
    }

    private void OnOrderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _orderPress = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.ClickCount > 1) return;
        var visual = e.Source as Visual;
        var node = (visual?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext
                    ?? visual?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext) as SidebarNode;
        if (node == null || (sender == PlaylistTree && node.PlaylistId == null)) return;
        _orderPress = e;
        _orderNode = node;
        _orderSource = sender as Control;
        _orderStart = e.GetPosition(this);
    }

    private void OnOrderPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_orderPress is not { } press || _orderNode is not { } node || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _orderStart.X) < DragThreshold && Math.Abs(p.Y - _orderStart.Y) < DragThreshold) return;
        _orderPress = null;
        var data = new DataTransfer();
        var item = new DataTransferItem();
        if (_orderSource == PinnedList) item.Set(PinFormat, new PinDrag(node.Key));
        else item.Set(PlaylistFormat, new PlaylistDrag(node.PlaylistId!.Value));
        data.Add(item);
        _ = DoOrderDragAsync(press, data);
    }

    private static async Task DoOrderDragAsync(PointerPressedEventArgs press, DataTransfer data)
    {
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move); }
        catch (Exception ex) { AppLog.Warn($"Перетаскивание в панели не удалось: {ex.Message}"); }
    }

    private static PlaylistDrag? PlaylistDragOf(DragEventArgs e) => e.DataTransfer.TryGetValue(PlaylistFormat);

    /// <summary>Можно ли бросить перетаскиваемое на узел панели для смены порядка (папки и плейлисты).</summary>
    private bool OrderDropAllowed(object? sender, DragEventArgs e, SidebarNode? node)
    {
        if (sender == FolderTree && FolderDragOf(e) is { SubPath: null } folder)
            return node is { IsRootFolder: true, FolderId: { } target } && target != folder.FolderId;
        if (sender == PlaylistTree && PlaylistDragOf(e) is { } playlist)
            return node?.PlaylistId is { } target && target != playlist.PlaylistId
                   && SiblingPlaylists(PlaylistTree.ItemsSource as IEnumerable<SidebarNode>, playlist.PlaylistId, target) != null;
        return false;
    }

    /// <summary>Бросили на узел — сменить порядок. true — это было перетаскивание порядка.</summary>
    private async Task<bool> OrderDropAsync(object? sender, DragEventArgs e, SidebarNode? node)
    {
        if (sender == FolderTree && FolderDragOf(e) is { SubPath: null } folder)
        {
            if (node is { IsRootFolder: true, FolderId: { } target } && target != folder.FolderId) await MoveFolderToAsync(folder.FolderId, target);
            return true;
        }
        if (sender == PlaylistTree && PlaylistDragOf(e) is { } playlist)
        {
            if (node?.PlaylistId is { } target && target != playlist.PlaylistId) await MovePlaylistToAsync(playlist.PlaylistId, target);
            return true;
        }
        return false;
    }

    private void OnPinDragOver(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        e.DragEffects = e.DataTransfer.TryGetValue(PinFormat) is { } pin && PinUnder(e) is { } node && node.Key != pin.Key
            ? DragDropEffects.Move : DragDropEffects.None;
    }

    private async void OnPinDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.DataTransfer.TryGetValue(PinFormat) is { } pin && PinUnder(e) is { } node && node.Key != pin.Key)
            await MovePinToAsync(pin.Key, node.Key);
    }

    private static SidebarNode? PinUnder(DragEventArgs e) =>
        (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as SidebarNode;

    // ── Delete в панели ───────────────────────────────────────────────────────

    private void OnSidebarKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || e.KeyModifiers != KeyModifiers.None) return;
        var node = sender switch
        {
            TreeView tree => tree.SelectedItem as SidebarNode,
            ListBox list => list.SelectedItem as SidebarNode,
            _ => null,
        };
        if (node == null) return;
        e.Handled = true;
        if (sender == FolderTree && Picked(FolderTree).Count > 1 && PickedRootFolders() is var folders) _ = RemoveFoldersAsync(folders);
        else if (sender == PlaylistTree && Picked(PlaylistTree).Count > 1 && PickedPlaylists() is var playlists) _ = DeletePlaylistsAsync(playlists);
        else if (sender == PinnedList) _ = SetPinnedAsync(node.Key, false);
        else if (node.DJSource is { } dj) _ = RemoveDJSectionAsync(dj);
        else if (node.PlaylistId is { } pid) _ = DeletePlaylistAsync(pid, node.Title);
        else if (node is { IsRootFolder: true, FolderId: { } fid }) _ = RemoveFolderAsync(fid, node.Title);
    }
}

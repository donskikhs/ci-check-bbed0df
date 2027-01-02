using Avalonia.Interactivity;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Переключатель вида в шапке: «Список» или «Альбомы» (сетка альбомов медиатеки) — как на Mac.</summary>
public partial class MainWindow
{
    internal readonly SidebarNode AlbumsNode = new("albums", L.T("Альбомы"), "IconAlbums", new TrackSource.Albums());
    private SidebarNode? _beforeAlbums;

    internal void ShowAlbumsView()
    {
        if (_source is not (TrackSource.Albums or TrackSource.Album))
            _beforeAlbums = (LibraryList.SelectedItem ?? AllFoldersList.SelectedItem ?? FolderTree.SelectedItem ?? PlaylistTree.SelectedItem ?? PinnedList.SelectedItem) as SidebarNode;
        _syncingSelection = true;
        LibraryList.SelectedItem = AllFoldersList.SelectedItem = FolderTree.SelectedItem = PlaylistTree.SelectedItem = PinnedList.SelectedItem = null;
        _syncingSelection = false;
        _ = SelectAsync(AlbumsNode);
    }

    internal void ShowListView()
    {
        if (_source is not (TrackSource.Albums or TrackSource.Album)) { SyncViewButtons(); return; }
        var back = _beforeAlbums is { Source: not (TrackSource.Overview or TrackSource.Statistics or TrackSource.AllFolders or TrackSource.Downloads) } b ? b.Key : "all";
        SelectSidebarKey(back);
    }

    private void SelectSidebarKey(string key)
    {
        if (LibraryList.ItemsSource is IEnumerable<SidebarNode> lib && lib.FirstOrDefault(n => n.Key == key) is { } n1) { LibraryList.SelectedItem = n1; return; }
        if (FindNode(FolderTree.ItemsSource, key) is { } n2) { FolderTree.SelectedItem = n2; return; }
        if (FindNode(PlaylistTree.ItemsSource, key) is { } n3) { PlaylistTree.SelectedItem = n3; return; }
        if (LibraryList.ItemsSource is IEnumerable<SidebarNode> all && all.FirstOrDefault(n => n.Key == "all") is { } n4) LibraryList.SelectedItem = n4;
    }

    private static SidebarNode? FindNode(System.Collections.IEnumerable? nodes, string key)
    {
        foreach (var n in nodes?.OfType<SidebarNode>() ?? [])
        {
            if (n.Key == key) return n;
            if (FindNode(n.Children, key) is { } c) return c;
        }
        return null;
    }

    private void SyncViewButtons()
    {
        var albums = _source is TrackSource.Albums;
        ViewAlbumsButton.IsChecked = albums;
        ViewListButton.IsChecked = !albums && !SelectionViewOn;
        if (_selectionToggle != null) _selectionToggle.IsChecked = SelectionViewOn;
    }

    private void OnViewList(object? sender, RoutedEventArgs e)
    {
        if (_selectionView) SetSelectionView(false);
        ShowListView();
    }
    private void OnViewAlbums(object? sender, RoutedEventArgs e) => ShowAlbumsView();
}

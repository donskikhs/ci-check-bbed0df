using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Переключатель вида в шапке: «Список» или «Альбомы» — как на Mac. «Альбомы» — альбомы того, что открыто (плейлиста,
/// папки, «Всех треков»), пункт панели остаётся выбранным; щелчок по альбому показывает его треки списком.
/// </summary>
public partial class MainWindow
{
    private const string AlbumsViewSettingKey = "win.albumsView";
    private bool _albumsView;

    /// <summary>Открыт список треков, а не страница («Обзор», «Статистика», «Все папки», «Загрузки»).</summary>
    private bool IsTrackListOpen => _source is not (TrackSource.Overview or TrackSource.Statistics or TrackSource.AllFolders or TrackSource.Downloads);

    /// <summary>Вместо таблицы показана сетка альбомов открытого списка.</summary>
    internal bool AlbumsShown => _albumsView && IsTrackListOpen && _source is not TrackSource.Album;

    private void SetupViewSwitch()
    {
        // Открыт альбом, а пункт панели прежний: щелчок по нему — назад ко всему списку (сам выбор при этом не меняется).
        foreach (var list in new Control[] { LibraryList, FolderTree, PlaylistTree, PinnedList })
            list.AddHandler(TappedEvent, (_, e) =>
            {
                if (_source is TrackSource.Album && e.KeyModifiers == KeyModifiers.None
                    && (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Control>().Select(c => c.DataContext).OfType<SidebarNode>().FirstOrDefault()?.Key == _selectedKey)
                    _ = CloseAlbumAsync();
            }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void SetAlbumsView(bool on)
    {
        if (_albumsView == on) return;
        _albumsView = on;
        if (_library != null) _ = _library.Run(r => r.SetSetting(AlbumsViewSettingKey, on ? "1" : "0"));
    }

    internal void ShowAlbumsView()
    {
        SetAlbumsView(true);
        if (!IsTrackListOpen) { SelectSidebarKey("all"); return; } // у страницы альбомов нет
        if (_source is TrackSource.Album) { _ = CloseAlbumAsync(); return; }
        ApplyViewMode();
    }

    internal void ShowListView()
    {
        SetAlbumsView(false);
        if (_source is TrackSource.Album) { _ = CloseAlbumAsync(); return; }
        ApplyViewMode();
    }

    private void ApplyViewMode()
    {
        SyncViewButtons();
        UpdateListState();
        UpdateAltView();
    }

    /// <summary>Из альбома — назад ко всему списку, из которого его открыли.</summary>
    internal async Task CloseAlbumAsync()
    {
        if (_source is not TrackSource.Album album) return;
        RememberSort();
        _source = album.Within;
        SyncViewButtons();
        UpdateSectionTitle();
        RestoreSort();
        await LoadRowsAsync();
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
        ViewAlbumsButton.IsChecked = AlbumsShown;
        ViewListButton.IsChecked = !AlbumsShown && !SelectionViewOn;
        if (_selectionToggle != null) _selectionToggle.IsChecked = SelectionViewOn;
    }

    private void OnViewList(object? sender, RoutedEventArgs e)
    {
        if (_selectionView) SetSelectionView(false);
        ShowListView();
    }
    private void OnViewAlbums(object? sender, RoutedEventArgs e) => ShowAlbumsView();
}

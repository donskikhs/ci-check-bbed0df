using Avalonia.Controls;

namespace Donskikh.App;

/// <summary>
/// «Упорядочить по имени» для папок и плейлистов (Mac 1.1.15, просьба автора 06.12): по умолчанию порядок прежний,
/// команда расставляет по алфавиту (числа по значению) и сохраняет; «Вернуть прежний порядок…» — отмена случайной сортировки.
/// </summary>
public partial class MainWindow
{
    private IReadOnlyList<long>? _folderOrderBefore, _playlistOrderBefore;

    private void AddFolderSortItems(ItemsControl menu)
    {
        if (RootFolders().Count < 2) return;
        menu.Items.Add(new Separator());
        AddItem(menu, L.T("Упорядочить папки по имени"), () => _ = SortFoldersByNameAsync());
        if (_folderOrderBefore != null) AddItem(menu, L.T("Вернуть прежний порядок папок"), () => _ = RestoreFolderOrderAsync());
    }

    private void AddPlaylistSortItems(ItemsControl menu)
    {
        if (_playlists.Count < 2) return;
        menu.Items.Add(new Separator());
        AddItem(menu, L.T("Упорядочить плейлисты по имени"), () => _ = SortPlaylistsByNameAsync());
        if (_playlistOrderBefore != null) AddItem(menu, L.T("Вернуть прежний порядок плейлистов"), () => _ = RestorePlaylistOrderAsync());
    }

    internal async Task SortFoldersByNameAsync()
    {
        IReadOnlyList<long>? before = null;
        await ChangePlaylistsAsync(r => before = r.SortFoldersByName());
        if (before != null) _folderOrderBefore = before; // уже по имени — прежний порядок для отмены остаётся
        StatusText.Text = L.T("Папки упорядочены по имени.");
    }

    internal async Task RestoreFolderOrderAsync()
    {
        if (_folderOrderBefore is not { } before) return;
        _folderOrderBefore = null;
        await ChangePlaylistsAsync(r => r.ReorderFolders(before));
        StatusText.Text = L.T("Порядок папок — как был.");
    }

    internal async Task SortPlaylistsByNameAsync()
    {
        IReadOnlyList<long>? before = null;
        await ChangePlaylistsAsync(r => before = r.SortPlaylistsByName());
        if (before != null) _playlistOrderBefore = before; // уже по имени — прежний порядок для отмены остаётся
        StatusText.Text = L.T("Плейлисты упорядочены по имени.");
    }

    internal async Task RestorePlaylistOrderAsync()
    {
        if (_playlistOrderBefore is not { } before) return;
        _playlistOrderBefore = null;
        await ChangePlaylistsAsync(r => r.ReorderPlaylists(before));
        StatusText.Text = L.T("Порядок плейлистов — как был.");
    }
}

using Avalonia.Controls;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// «Закреплённые» вверху боковой панели — папки, подпапки и плейлисты в своём порядке (как избранные на Mac).
/// Хранятся ключами пунктов в настройке медиатеки; пропавший пункт (папку убрали) не показывается.
/// </summary>
public partial class MainWindow
{
    private const string PinsSettingKey = "win.pins";
    private List<string>? _pins;

    internal IReadOnlyList<string> Pins => _pins ?? [];

    private static List<string> ParsePins(string? text) =>
        (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();

    private void BuildPinned(IReadOnlyList<SidebarNode> folders, IReadOnlyList<SidebarNode> playlists)
    {
        var pinned = new List<SidebarNode>();
        foreach (var key in _pins ?? [])
        {
            if ((Find(folders, key) ?? Find(playlists, key)) is not { } original) continue;
            pinned.Add(new SidebarNode(original.Key, original.Title, original.Icon, original.Source, original.Count)
            {
                PlaylistId = original.PlaylistId,
                IsSmart = original.IsSmart,
                FolderPathOnDisk = original.FolderPathOnDisk,
                IsUnavailable = original.IsUnavailable,
            });
        }
        PinnedList.ItemsSource = pinned;
        MarkPlayingPlaylist(force: true); // узлы панели созданы заново
        PinnedList.IsVisible = PinnedHeader.IsVisible = pinned.Count > 0;
        PinnedList.SelectedItem = pinned.FirstOrDefault(n => n.Key == _selectedKey && LibraryList.SelectedItem == null
                                                              && FolderTree.SelectedItem == null && PlaylistTree.SelectedItem == null);
        if (PinnedList.ContextMenu == null)
        {
            PinnedList.ContextMenu = new ContextMenu();
            PinnedList.ContextMenu.Opening += (_, _) => BuildPinnedMenu(PinnedList.ContextMenu);
        }
    }

    private long? _markedPlaylist;

    /// <summary>Пометить в панели плейлист, из которого играет трек.</summary>
    private void MarkPlayingPlaylist(bool force = false)
    {
        var playing = _player?.CurrentTrack == null ? null : _player.QueuePlaylistId;
        if (!force && playing == _markedPlaylist) return;
        _markedPlaylist = playing;
        void Mark(IEnumerable<SidebarNode> nodes)
        {
            foreach (var node in nodes)
            {
                node.IsPlaying = playing != null && node.PlaylistId == playing;
                Mark(node.Children);
            }
        }
        Mark(PlaylistTree.ItemsSource as IEnumerable<SidebarNode> ?? []);
        Mark(PinnedList.ItemsSource as IEnumerable<SidebarNode> ?? []);
    }

    private void OnPinnedSelectionChanged(object? sender, SelectionChangedEventArgs e) => OnSidebarSelection(PinnedList.SelectedItem);

    private void AddPinItem(ItemsControl menu, SidebarNode node)
    {
        var pinned = Pins.Contains(node.Key);
        AddItem(menu, pinned ? L.T("Убрать из избранных") : L.T("Добавить в избранные"), () => _ = SetPinnedAsync(node.Key, !pinned));
    }

    private void BuildPinnedMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (PinnedList.SelectedItem is not SidebarNode node) return;
        var index = Pins.ToList().IndexOf(node.Key);
        AddItem(menu, L.T("Выше"), () => _ = MovePinAsync(node.Key, -1), enabled: index > 0);
        AddItem(menu, L.T("Ниже"), () => _ = MovePinAsync(node.Key, +1), enabled: index >= 0 && index < Pins.Count - 1);
        menu.Items.Add(new Separator());
        AddItem(menu, L.T("Убрать из избранных"), () => _ = SetPinnedAsync(node.Key, false));
    }

    internal async Task SetPinnedAsync(string key, bool pinned)
    {
        _pins ??= [];
        _pins.Remove(key);
        if (pinned) _pins.Add(key);
        await SavePinsAsync();
    }

    internal async Task MovePinAsync(string key, int delta)
    {
        if (_pins == null || _pins.IndexOf(key) is var i && i < 0) return;
        var j = Math.Clamp(i + delta, 0, _pins.Count - 1);
        _pins.RemoveAt(i);
        _pins.Insert(j, key);
        await SavePinsAsync();
    }

    private async Task SavePinsAsync()
    {
        if (_library == null) return;
        var text = string.Join('\n', _pins ?? []);
        await _library.Run(r => r.SetSetting(PinsSettingKey, text));
        await ReloadAsync();
    }
}

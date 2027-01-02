using System.Text;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Playlists;
using Donskikh.Core.Tags;

namespace Donskikh.App;

/// <summary>Плейлисты в окне: меню панели и треков, умные плейлисты, импорт и экспорт, правка тегов.</summary>
public partial class MainWindow
{
    private void SetupPlaylistUi()
    {
        var add = new ContextMenu();
        AddItem(add, L.T("Новый плейлист…"), () => _ = CreatePlaylistAsync(null, []));
        AddItem(add, L.T("Новый умный плейлист…"), () => _ = CreateSmartAsync(null));
        add.Items.Add(new Separator());
        AddItem(add, L.T("Импорт плейлиста (M3U, DONSKIKH)…"), () => _ = ImportPlaylistAsync());
        AddItem(add, L.T("Импорт кретов Serato…"), () => _ = ImportSeratoCratesDialogAsync());
        PlaylistAddButton.Click += (_, _) => add.Open(PlaylistAddButton);

        PlaylistTree.ContextMenu = new ContextMenu();
        PlaylistTree.ContextMenu.Opening += (_, _) => BuildPlaylistMenu(PlaylistTree.ContextMenu);
    }

    private SidebarNode? SelectedPlaylistNode => PlaylistTree.SelectedItem as SidebarNode;

    private void BuildPlaylistMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (SelectedPlaylistNode is not { PlaylistId: { } id } node)
        {
            AddItem(menu, L.T("Новый плейлист…"), () => _ = CreatePlaylistAsync(null, []));
            AddItem(menu, L.T("Новый умный плейлист…"), () => _ = CreateSmartAsync(null));
            AddItem(menu, L.T("Импорт кретов Serato…"), () => _ = ImportSeratoCratesDialogAsync());
            AddPlaylistSortItems(menu);
            return;
        }
        if (PickedPlaylists() is { Count: > 1 } picked)
        {
            AddMoveItems(menu);
            menu.Items.Add(new Separator());
            AddItem(menu, L.F("Удалить выбранные плейлисты ({0})…", picked.Count), () => _ = DeletePlaylistsAsync(picked));
            return;
        }
        AddItem(menu, L.T("Воспроизвести"), () => PlayPlaylist(node));
        if (node.DJSource is { } dj)
        {
            AddPinItem(menu, node);
            menu.Items.Add(new Separator());
            AddItem(menu, L.T("Синхронизировать снова"), () => _ = ResyncDJAsync(dj));
            AddItem(menu, L.T("Убрать раздел…"), () => _ = RemoveDJSectionAsync(dj));
            AddPlaylistSortItems(menu);
            return;
        }
        AddArrangeItems((header, action, enabled) => AddItem(menu, header, action, enabled), id);
        menu.Items.Add(new Separator());
        if (node.IsSmart)
        {
            AddItem(menu, L.T("Изменить правила…"), () => _ = EditSmartAsync(id, node.Title));
            AddItem(menu, L.T("Обновить"), () => _ = ReloadAsync());
        }
        AddItem(menu, L.T("Переименовать…"), () => _ = RenamePlaylistAsync(id, node.Title));
        AddItem(menu, L.T("Экспортировать в M3U8…"), () => _ = ExportM3UAsync(id, node.Title));
        AddItem(menu, L.T("Экспортировать для DONSKIKH…"), () => _ = ExportPortableAsync(id, node.Title, share: false));
        AddItem(menu, L.T("Отправить другу (без путей моего компьютера)…"), () => _ = ExportPortableAsync(id, node.Title, share: true));
        menu.Items.Add(new Separator());
        AddItem(menu, L.T("Новый вложенный плейлист…"), () => _ = CreatePlaylistAsync(id, []));
        var parent = _playlists.FirstOrDefault(p => p.Id == id)?.ParentId;
        var blocked = PlaylistSubtree(id); // в себя и в свои вложенные не вложить, а в нынешнем он уже лежит
        var move = new MenuItem { Header = L.T("Вложить в") };
        AddItem(move, L.T("Верхний уровень"), () => _ = ChangePlaylistsAsync(r => r.SetPlaylistParent(id, null)), enabled: parent != null);
        var targets = PlaylistTargets(p => !blocked.Contains(p.Id) && p.Id != parent);
        if (targets.Count > 0) move.Items.Add(new Separator());
        foreach (var (target, path) in targets)
            AddItem(move, path, () => _ = ChangePlaylistsAsync(r => r.SetPlaylistParent(id, target.Id)));
        menu.Items.Add(move);
        menu.Items.Add(new Separator());
        AddMoveItems(menu);
        AddPlaylistSortItems(menu);
        menu.Items.Add(new Separator());
        AddPinItem(menu, node);
        menu.Items.Add(new Separator());
        if (!node.IsSmart) AddItem(menu, L.T("Очистить плейлист…"), () => _ = ClearPlaylistAsync(id, node.Title), enabled: HasOwnTracks(id));
        AddItem(menu, L.T("Удалить плейлист…"), () => _ = DeletePlaylistAsync(id, node.Title));
    }

    private async void PlayPlaylist(SidebarNode node)
    {
        if (_library == null || _player == null) return;
        var all = _all;
        var rows = await _library.Run(r => r.Rows(node.Source, all));
        var playable = rows.Where(r => !r.Track.IsMissing).ToList();
        if (playable.Count == 0) return;
        var (tracks, start) = Core.Player.QueueFromList.Build(playable.Select(r => r.Track).ToList(), 0);
        _player.PlayList(tracks, start, node.PlaylistId);
        LinkQueueToPanel(node.Source, rows, playable[0]); // очередь идёт за плейлистом и отсюда, а не только из таблицы
    }

    /// <summary>Пункты меню трека «Добавить в плейлист» и место в подпапках.</summary>
    private void AddPlaylistItems(ContextMenu menu, IReadOnlyList<Track> tracks)
    {
        var add = new MenuItem { Header = L.T("Добавить в плейлист") };
        foreach (var (p, path) in PlaylistTargets())
            AddItem(add, path, () => _ = GuardAsync(() => AddToPlaylistAsync(p.Id, tracks.Select(t => t.Id).ToList())));
        if (add.Items.Count > 0) add.Items.Add(new Separator());
        AddItem(add, L.T("Новый плейлист…"), () => _ = CreatePlaylistAsync(null, tracks.Select(t => t.Id).ToList()));
        menu.Items.Add(add);

        if (_source is not TrackSource.Playlist(var playlistId) || IsSmartPlaylist(playlistId)) return;
        var entries = SelectedEntries();
        AddSubfolderItems(menu, playlistId, entries);
        var own = entries.Where(e => _rows.Any(x => x.EntryId == e.EntryId)).ToList();
        if (own.Count != 1 || !ShowsOwnOrder) return;
        AddItem(menu, L.T("Переместить выше"), () => _ = MoveEntryAsync(own[0], -1), enabled: CanMoveEntry(own[0], -1));
        AddItem(menu, L.T("Переместить ниже"), () => _ = MoveEntryAsync(own[0], 1), enabled: CanMoveEntry(own[0], 1));
    }

    /// <summary>Плейлист, чьи записи в таблице: открытый или тот, из которого открыт альбом.</summary>
    private long? PlaylistOfRows => (_source is TrackSource.Album album ? album.Within : _source) is TrackSource.Playlist(var id) ? id : null;

    private List<TrackRow> SelectedEntries() => TrackGrid.SelectedItems.OfType<TrackRow>().Where(r => r.EntryId != null).ToList();

    /// <summary>«Удалить из плейлиста» — первым из трёх удалений; у умного серый: его состав — по правилам.</summary>
    private void AddRemoveFromPlaylistItem(ContextMenu menu)
    {
        if (PlaylistOfRows is not { } playlistId) return;
        var entries = SelectedEntries().Select(r => r.EntryId!.Value).ToList();
        AddItem(menu, L.T("Удалить из плейлиста"), () => _ = ChangePlaylistsAsync(r => r.RemovePlaylistEntries(entries)),
            enabled: entries.Count > 0 && !IsSmartPlaylist(playlistId));
    }

    /// <summary>Место строки среди записей её же плейлиста: в подпапке — среди строк подпапки.</summary>
    private (int Index, int Count) PlaceInOwnPlaylist(TrackRow row)
    {
        var own = _rows.Where(r => r.PlaylistId == row.PlaylistId).ToList();
        return (own.FindIndex(r => r.EntryId == row.EntryId), own.Count);
    }

    private bool CanMoveEntry(TrackRow row, int delta) =>
        PlaceInOwnPlaylist(row) is { Index: >= 0 } at && at.Index + delta >= 0 && at.Index + delta < at.Count;

    /// <summary>На строку выше или ниже внутри своего плейлиста или подпапки.</summary>
    internal async Task MoveEntryAsync(TrackRow row, int delta)
    {
        if (row.PlaylistId is not { } home || !CanMoveEntry(row, delta)) return;
        var index = PlaceInOwnPlaylist(row).Index;
        await ChangePlaylistsAsync(r => r.MovePlaylistEntries(home, [row.EntryId!.Value], delta < 0 ? index - 1 : index + 2));
        if (_visible.FirstOrDefault(r => r.EntryId == row.EntryId) is { } again) TrackGrid.SelectedItem = again;
    }

    private async Task CreatePlaylistAsync(long? parentId, IReadOnlyList<long> trackIds, bool open = true)
    {
        if (_library == null) return;
        var name = await InputWindow.Ask(this, L.T("Новый плейлист"), L.T("Название плейлиста:"), trackIds.Count > 0 ? L.T("Новый плейлист") : "", L.T("Создать"));
        if (name == null) return;
        long id = 0;
        await ChangePlaylistsAsync(r =>
        {
            id = r.CreatePlaylist(name, parentId);
            r.AppendToPlaylist(id, trackIds);
        });
        AppLog.Info($"Плейлист создан: «{name}», треков {trackIds.Count}");
        if (open) await SelectSidebarKeyAsync($"playlist:{id}");
    }

    private Task<int?> CountSmart(SmartPlaylistDefinition d) =>
        _library == null ? Task.FromResult<int?>(null) : _library.Run<int?>(r => r.SmartTrackIds(d).Count);

    private async Task CreateSmartAsync(long? parentId)
    {
        if (_library == null) return;
        var result = await SmartPlaylistWindow.Edit(this, L.T("Умный плейлист"), new SmartPlaylistDefinition(), CountSmart);
        if (result == null) return;
        long id = 0;
        await ChangePlaylistsAsync(r => id = r.CreatePlaylist(result.Name, parentId, result.Definition));
        await SelectSidebarKeyAsync($"playlist:{id}");
    }

    private async Task EditSmartAsync(long id, string name)
    {
        if (_library == null) return;
        var definition = await _library.Run(r => r.SmartDefinition(id)) ?? new SmartPlaylistDefinition();
        var result = await SmartPlaylistWindow.Edit(this, name, definition, CountSmart);
        if (result == null) return;
        await ChangePlaylistsAsync(r =>
        {
            r.SetSmartDefinition(id, result.Definition);
            if (result.Name != name) r.RenamePlaylist(id, result.Name);
        });
    }

    private async Task RenamePlaylistAsync(long id, string name)
    {
        var newName = await InputWindow.Ask(this, L.T("Переименовать"), L.T("Новое название:"), name, L.T("Переименовать"));
        if (newName != null && newName != name) await ChangePlaylistsAsync(r => r.RenamePlaylist(id, newName));
    }

    private async Task DeletePlaylistAsync(long id, string name)
    {
        var nested = CountNested(id);
        var text = nested == 0
            ? L.F("Удалить плейлист «{0}»?\n\nТреки останутся в медиатеке.", name)
            : L.F("Удалить «{0}» вместе с вложенными ({1})?\n\nТреки останутся в медиатеке. Перед удалением плеер сохранит резервную копию медиатеки.", name, nested);
        if (!await MessageWindow.Show(this, L.T("Удалить плейлист"), text, primary: L.T("Удалить"), secondary: L.T("Отмена"))) return;
        // Вместе с вложенными (Mac 1.1.13) — под защитой резервной копии, как удаление из медиатеки.
        if (!await ProtectedChangeAsync(r => r.DeletePlaylistWithNested(id))) return;
        AppLog.Info($"Плейлист удалён: «{name}», вложенных {nested}");
    }

    private int CountNested(long id)
    {
        var count = 0;
        var stack = new Stack<long>([id]);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var child in _playlists.Where(p => p.ParentId == current))
            {
                count++;
                stack.Push(child.Id);
            }
        }
        return count;
    }

    private async Task SelectSidebarKeyAsync(string key)
    {
        _selectedKey = key;
        if (Find((IEnumerable<SidebarNode>?)PlaylistTree.ItemsSource ?? [], key) is { } node)
        {
            _syncingSelection = true;
            LibraryList.SelectedItem = null;
            FolderTree.SelectedItem = null;
            PlaylistTree.SelectedItem = node;
            _syncingSelection = false;
            await SelectAsync(node);
        }
    }

    // ── Импорт и экспорт ──────────────────────────────────────────────────────

    private static readonly FilePickerFileType M3UType = new(L.T("Плейлист M3U")) { Patterns = ["*.m3u8", "*.m3u"] };
    private static readonly FilePickerFileType PortableType = new(L.T("Плейлист DONSKIKH")) { Patterns = ["*." + PortablePlaylist.FileExtension] };

    private async Task ImportPlaylistAsync()
    {
        if (_library == null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Импорт плейлиста"),
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(L.T("Плейлисты")) { Patterns = ["*.m3u8", "*.m3u", "*." + PortablePlaylist.FileExtension] }, M3UType, PortableType],
        });
        foreach (var path in files.Select(f => f.TryGetLocalPath()).OfType<string>())
            await ImportPlaylistFileAsync(path);
    }

    /// <summary>Импорт файла плейлиста: треки ищутся в медиатеке (путь, имя с папкой, теги и длительность).</summary>
    public async Task ImportPlaylistFileAsync(string path)
    {
        if (_library == null) return;
        try
        {
            var all = _all;
            var name = Path.GetFileNameWithoutExtension(path);
            long id;
            int found, total;
            if (path.EndsWith("." + PortablePlaylist.FileExtension, StringComparison.OrdinalIgnoreCase))
            {
                var playlist = PortablePlaylist.FromJson(await File.ReadAllTextAsync(path, Encoding.UTF8));
                name = string.IsNullOrWhiteSpace(playlist.Name) ? name : playlist.Name;
                if (playlist.SmartRules is { } rules)
                {
                    (id, found, total) = await _library.Run(r =>
                    {
                        var pid = r.CreatePlaylist(name, null, rules);
                        return (pid, r.SmartTrackIds(rules).Count, -1);
                    });
                }
                else
                {
                    var matcher = new PortablePlaylistMatcher(all);
                    var ids = playlist.Tracks.Select(t => matcher.Match(t, path)).OfType<long>().ToList();
                    (id, found, total) = await _library.Run(r =>
                    {
                        var pid = r.CreatePlaylist(name);
                        r.AppendToPlaylist(pid, ids);
                        return (pid, ids.Count, playlist.Tracks.Count);
                    });
                }
            }
            else
            {
                var entries = M3UPlaylist.Parse(M3UPlaylist.Decode(await File.ReadAllBytesAsync(path)), path);
                var matcher = new PlaylistPathMatcher(all.Select(t => (t.Id, t.FilePath)));
                var ids = entries.Select(e => matcher.Match(e.Path)).OfType<long>().ToList();
                (id, found, total) = await _library.Run(r =>
                {
                    var pid = r.CreatePlaylist(name);
                    r.AppendToPlaylist(pid, ids);
                    return (pid, ids.Count, entries.Count);
                });
            }
            await ReloadAsync();
            await SelectSidebarKeyAsync($"playlist:{id}");
            StatusText.Text = total < 0
                ? L.F("Умный плейлист «{0}» импортирован: подходит {1}.", name, Plural(found, "трек", "трека", "треков"))
                : found == total ? L.F("Плейлист «{0}»: все {1} найдены в медиатеке.", name, Plural(total, "трек", "трека", "треков"))
                : L.F("Плейлист «{0}»: найдено {1} из {2}. Остальных нет в медиатеке — добавьте их папки и импортируйте снова.", name, found, total);
            AppLog.Info($"Импорт плейлиста {path}: найдено {found} из {total}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PortablePlaylist.FormatException
                                       or SmartPlaylistSql.InvalidRuleException)
        {
            AppLog.Error($"Импорт плейлиста не удался: {path}", ex);
            await MessageWindow.Show(this, L.T("Импорт плейлиста"), L.F("Не удалось импортировать «{0}»:\n{1}", Path.GetFileName(path), ex.Message));
        }
    }

    private async Task<IReadOnlyList<Track>> PlaylistTracksAsync(long id)
    {
        if (_library == null) return [];
        var all = _all;
        return (await _library.Run(r => r.Rows(new TrackSource.Playlist(id), all))).Select(r => r.Track).ToList();
    }

    private async Task ExportM3UAsync(long id, string name)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Экспорт в M3U"), SuggestedFileName = name + ".m3u8", DefaultExtension = "m3u8", FileTypeChoices = [M3UType],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        var tracks = await PlaylistTracksAsync(id);
        var text = M3UPlaylist.Encode(tracks.Select(t => new M3UPlaylist.ExportItem(t.AudioPath, t.Duration, t.Artist, t.Title)));
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false));
        StatusText.Text = L.F("Сохранено: {0} — {1}.", Path.GetFileName(path), Plural(tracks.Count, "трек", "трека", "треков"));
    }

    private async Task ExportPortableAsync(long id, string name, bool share)
    {
        if (_library == null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = share ? L.T("Плейлист для другого человека") : L.T("Экспорт плейлиста DONSKIKH"),
            SuggestedFileName = name + "." + PortablePlaylist.FileExtension,
            DefaultExtension = PortablePlaylist.FileExtension,
            FileTypeChoices = [PortableType],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        var smart = await _library.Run(r => r.SmartDefinition(id));
        var tracks = await PlaylistTracksAsync(id);
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        var playlist = PortablePlaylist.Create(name, tracks, smart, path, $"DONSKIKH Media Player {version} (Windows)");
        if (share) playlist = playlist.WithoutAbsolutePaths();
        await File.WriteAllTextAsync(path, playlist.ToJson(), new UTF8Encoding(false));
        StatusText.Text = L.F("Сохранено: {0} — {1}. Файл открывается и в Mac-версии.", Path.GetFileName(path), Plural(tracks.Count, "трек", "трека", "треков"));
    }

    // ── Теги ──────────────────────────────────────────────────────────────────

    private async Task EditTagsAsync(IReadOnlyList<Track> tracks)
    {
        if (_library == null || tracks.Count == 0) return;
        Avalonia.Media.Imaging.Bitmap? art = null;
        if (tracks.Count == 1)
        {
            var bytes = await Task.Run(() => Core.Library.ArtworkReader.Read(tracks[0].AudioPath));
            if (bytes != null)
            {
                try { using var s = new MemoryStream(bytes); art = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(s, 240); }
                catch (Exception) { /* битая картинка — без обложки */ }
            }
        }
        var edit = await TagEditorWindow.Edit(this, tracks, art);
        if (edit is not { HasChanges: true }) return;
        StatusText.Text = L.T("Запись тегов…");
        var result = await _library.Run(r => TagEditing.Apply(r, tracks, edit));
        await RefreshTracksAsync(tracks.Select(t => t.Id).ToArray());
        if (tracks.Any(t => t.Id == _player?.CurrentTrack?.Id)) _artworkFor = null;
        StatusText.Text = result.Errors.Count == 0
            ? L.F("Теги сохранены: в файлах — {0}", result.WrittenToFiles) + (result.LibraryOnly > 0 ? L.F(", только в медиатеке — {0}.", result.LibraryOnly) : ".")
            : L.F("Не удалось записать {0}: {1}", result.Errors.Count, result.Errors[0]);
        AppLog.Info($"Теги: файлов {result.WrittenToFiles}, только медиатека {result.LibraryOnly}, ошибок {result.Errors.Count}");
    }
}

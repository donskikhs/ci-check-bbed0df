using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Donskikh.Audio;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using Donskikh.Core.Playlists;

namespace Donskikh.App;

/// <summary>
/// Очередь и списки (0.22.0, как на Mac): «Сохранить очередь как плейлист…» (Ctrl+Shift+S), свой порядок папки,
/// «В начало / в конец», «Перенести в плейлист», «Рассчитать ReplayGain» для выбранных, креты Serato,
/// перетаскивание треков на папку (копирование файлов) и папки на плейлист.
/// </summary>
public partial class MainWindow
{
    /// <summary>Папка или подпапка панели, которую тащат на плейлист.</summary>
    internal sealed record FolderDrag(long FolderId, string? SubPath);

    private static readonly DataFormat<FolderDrag> FolderFormat = DataFormat.CreateInProcessFormat<FolderDrag>("donskikh-folder");
    private static readonly FilePickerFileType CrateType = new(L.T("Креты Serato")) { Patterns = ["*.crate"] };
    private PointerPressedEventArgs? _folderPress;
    private SidebarNode? _folderPressNode;
    private Point _folderStart;

    private void SetupQueueTools()
    {
        AddHandler(KeyDownEvent, OnListToolKeys, RoutingStrategies.Tunnel);
        // Файлы .crate, брошенные на заголовок «Плейлисты», — новые плейлисты (как на Mac).
        if (PlaylistAddButton.Parent is Control header)
        {
            DragDrop.SetAllowDrop(header, true);
            header.AddHandler(DragDrop.DragOverEvent, (_, e) =>
            {
                e.Handled = true;
                e.DragEffects = CratePaths(e).Count > 0 || e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            });
            header.AddHandler(DragDrop.DropEvent, async (_, e) =>
            {
                e.Handled = true;
                var paths = DroppedPaths(e);
                var crates = paths.Where(IsCrate).ToList();
                if (crates.Count > 0) await ImportSeratoCratesAsync(crates, appendTo: null);
                var rest = paths.Where(p => !IsCrate(p)).ToList();
                if (rest.Count > 0) await ImportDroppedAsync(rest);
            });
        }
        // Папку панели можно перетащить на плейлист — все её треки добавятся в него.
        FolderTree.AddHandler(PointerPressedEvent, OnFolderPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        FolderTree.AddHandler(PointerMovedEvent, OnFolderPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        FolderTree.AddHandler(PointerReleasedEvent, (_, _) => _folderPress = null, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void OnListToolKeys(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta);
        if (e.Key == Key.S && ctrl != 0 && (e.KeyModifiers & KeyModifiers.Shift) != 0 && (e.KeyModifiers & KeyModifiers.Alt) == 0)
        {
            e.Handled = true;
            _ = SaveQueueAsPlaylistAsync();
        }
    }

    // ── Очередь ───────────────────────────────────────────────────────────────

    /// <summary>Пункты меню очереди (0.22.0).</summary>
    private void AddQueueToolsItems(ContextMenu menu)
    {
        menu.Items.Add(new Separator());
        AddItem(menu, L.T("Сохранить очередь как плейлист…"), () => _ = SaveQueueAsPlaylistAsync(), enabled: _player?.QueueTracks.Count > 0);
    }

    /// <summary>«Сохранить очередь как плейлист…» (Ctrl+Shift+S): очередь в её порядке — новым плейлистом.</summary>
    internal async Task SaveQueueAsPlaylistAsync(string? nameForTest = null)
    {
        if (_library == null || _player == null) return;
        var ids = _player.QueueTracks.Select(t => t.Id).ToList();
        if (ids.Count == 0) { StatusText.Text = L.T("Очередь пуста"); return; }
        var suggested = L.F("Очередь {0}", DateTime.Now.ToString("d MMMM HH:mm", L.Culture));
        var name = nameForTest ?? await InputWindow.Ask(this, L.T("Сохранить очередь как плейлист"), L.T("Название плейлиста:"), suggested, L.T("Сохранить"));
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        await ChangePlaylistsAsync(r => r.AppendToPlaylist(r.CreatePlaylist(name), ids));
        AppLog.Info($"Очередь сохранена как плейлист: {ids.Count}");
        StatusText.Text = L.F("Плейлист «{0}» сохранён: {1}.", name, Plural(ids.Count, "трек", "трека", "треков"));
    }

    // ── Порядок в папке и плейлисте ───────────────────────────────────────────

    /// <summary>Список показан в своём порядке (без сортировки) — его можно переставлять.</summary>
    internal bool ShowsOwnOrder => SortBox.SelectedIndex == 0 && CurrentHeaderSort().Count == 0 && !GroupsByDisk;

    /// <summary>Снять сортировку: список — в своём порядке папки или плейлиста.</summary>
    internal void ShowOwnOrder()
    {
        _suppressSortBox = true;
        SortBox.SelectedIndex = 0;
        _suppressSortBox = false;
        if (TrackGrid.ItemsSource is DataGridCollectionView view) view.SortDescriptions.Clear();
        if (GroupsByDisk) SetGrouping(PlaylistGrouping.Subfolders); else ApplyView();
    }

    /// <summary>Пункты меню трека для папки и плейлиста (как <c>TrackContextMenu</c> на Mac).</summary>
    private void AddListOrderItems(ContextMenu menu, IReadOnlyList<Track> tracks)
    {
        var rows = TrackGrid.SelectedItems.OfType<TrackRow>().ToList();
        switch (_source)
        {
            case TrackSource.Folder or TrackSource.Subfolder:
            {
                var folderId = _source is TrackSource.Folder(var f) ? f : ((TrackSource.Subfolder)_source).FolderId;
                menu.Items.Add(new Separator());
                if (!ShowsOwnOrder) AddItem(menu, L.T("Показать в своём порядке папки"), ShowOwnOrder);
                AddItem(menu, L.T("В начало папки"), () => _ = MoveInFolderAsync(tracks.Select(t => t.Id).ToList(), toStart: true), enabled: ShowsOwnOrder);
                AddItem(menu, L.T("В конец папки"), () => _ = MoveInFolderAsync(tracks.Select(t => t.Id).ToList(), toStart: false), enabled: ShowsOwnOrder);
                AddItem(menu, L.T("Вернуть порядок по имени файла"), () => _ = ResetFolderOrderAsync(folderId));
                break;
            }
            case TrackSource.Playlist(var playlistId) when _playlists.FirstOrDefault(p => p.Id == playlistId) is { IsSmart: false }:
            {
                var entries = rows.Where(r => r.EntryId != null).Select(r => r.EntryId!.Value).ToList();
                menu.Items.Add(new Separator());
                // В умный плейлист записи не переносятся: он показывает треки по правилам (аудит Mac 1.1.7, № 5).
                var others = _playlists.Where(p => p.Id != playlistId && !p.IsSmart).ToList();
                if (others.Count > 0)
                {
                    var transfer = new MenuItem { Header = L.T("Перенести в плейлист"), IsEnabled = entries.Count > 0 };
                    foreach (var p in others)
                    {
                        var target = p;
                        AddItem(transfer, p.Name, () => _ = TransferEntriesAsync(entries, playlistId, target.Id, target.Name));
                    }
                    menu.Items.Add(transfer);
                }
                if (!ShowsOwnOrder) AddItem(menu, L.T("Показать в порядке плейлиста"), ShowOwnOrder);
                AddItem(menu, L.T("В начало плейлиста"), () => _ = MoveEntriesAsync(playlistId, entries, toStart: true), enabled: ShowsOwnOrder && entries.Count > 0);
                AddItem(menu, L.T("В конец плейлиста"), () => _ = MoveEntriesAsync(playlistId, entries, toStart: false), enabled: ShowsOwnOrder && entries.Count > 0);
                break;
            }
        }
    }

    internal async Task MoveEntriesAsync(long playlistId, IReadOnlyList<long> entries, bool toStart)
    {
        if (entries.Count == 0) return;
        await ChangePlaylistsAsync(r => r.MovePlaylistEntries(playlistId, entries, toStart ? 0 : int.MaxValue / 2));
        ReselectEntries(entries);
    }

    private void ReselectEntries(IReadOnlyCollection<long> entries)
    {
        var again = _visible.Where(r => r.EntryId is { } e && entries.Contains(e)).ToList();
        TrackGrid.SelectedItems.Clear();
        foreach (var r in again) TrackGrid.SelectedItems.Add(r);
    }

    private async Task TransferEntriesAsync(IReadOnlyCollection<long> entries, long from, long to, string name)
    {
        var moved = 0;
        await ChangePlaylistsAsync(r => moved = r.TransferPlaylistEntries(entries, from, to));
        StatusText.Text = L.F("Перенесено в «{0}»: {1}.", name, Plural(moved, "трек", "трека", "треков"));
    }

    /// <summary>Переставить треки папки: выбранные — в начало или в конец (порядок показа — свой порядок папки).</summary>
    internal Task MoveInFolderAsync(IReadOnlyList<long> trackIds, bool toStart)
    {
        var order = _rows.Select(r => r.Track.Id).ToList();
        var moving = order.Where(trackIds.Contains).ToList();
        var rest = order.Where(id => !trackIds.Contains(id)).ToList();
        return SaveShownFolderOrderAsync(toStart ? [.. moving, .. rest] : [.. rest, .. moving], trackIds);
    }

    /// <summary>Перенос в списке папки перетаскиванием: <paramref name="trackIds"/> встают перед строкой <paramref name="offset"/>.</summary>
    internal Task DropInFolderAsync(IReadOnlyList<long> trackIds, int offset)
    {
        var order = _rows.Select(r => r.Track.Id).ToList();
        var moving = order.Where(trackIds.Contains).ToList();
        var insertAt = offset - order.Take(Math.Clamp(offset, 0, order.Count)).Count(trackIds.Contains);
        var rest = order.Where(id => !trackIds.Contains(id)).ToList();
        rest.InsertRange(Math.Clamp(insertAt, 0, rest.Count), moving);
        return SaveShownFolderOrderAsync(rest, trackIds);
    }

    /// <summary>Сохранить показанный порядок папки или подпапки (подпапка встаёт на свои места в общем порядке).</summary>
    private async Task SaveShownFolderOrderAsync(IReadOnlyList<long> shown, IReadOnlyCollection<long> reselect)
    {
        if (_library == null) return;
        var all = _all;
        switch (_source)
        {
            case TrackSource.Folder(var folderId):
                await ChangePlaylistsAsync(r => r.SetFolderOrder(folderId, shown));
                break;
            case TrackSource.Subfolder(var folderId, _):
                await ChangePlaylistsAsync(r => r.SetFolderOrder(folderId,
                    Core.Database.LibraryRepository.MergeSubOrder(shown, r.FolderTrackIds(folderId, null, all))));
                break;
            default:
                return;
        }
        var again = _visible.Where(r => reselect.Contains(r.Track.Id)).ToList();
        TrackGrid.SelectedItems.Clear();
        foreach (var r in again) TrackGrid.SelectedItems.Add(r);
    }

    private async Task ResetFolderOrderAsync(long folderId)
    {
        await ChangePlaylistsAsync(r => r.SetFolderOrder(folderId, []));
        StatusText.Text = L.T("Порядок папки — по имени файла.");
    }

    // ── ReplayGain для выбранных ──────────────────────────────────────────────

    /// <summary>
    /// «Рассчитать ReplayGain» для выбранных (как на Mac): громкость измеряется по всему альбому трека; значения хранятся
    /// в медиатеке, файлы не меняются; теги ReplayGain из файлов важнее.
    /// </summary>
    internal async Task CalculateReplayGainAsync(IReadOnlyList<Track> tracks)
    {
        if (_library == null || _loudnessRunning) return;
        var chosen = tracks.Where(t => !t.IsMissing).DistinctBy(t => t.Id).ToList();
        if (chosen.Count == 0) return;
        static string? AlbumKey(Track t) => t.Album is { Length: > 0 } a ? (t.AlbumArtist ?? t.Artist ?? "") + "\u001F" + a : null;
        var albums = chosen.Select(AlbumKey).OfType<string>().ToHashSet();
        var measured = chosen.Concat(_all.Where(t => !t.IsMissing && AlbumKey(t) is { } k && albums.Contains(k))).DistinctBy(t => t.Id).ToList();
        _loudnessRunning = true;
        try
        {
            var items = measured.Select(t => new ReplayGainCalculator.Item(t.Id, t.AudioPath, t.CueStart, t.CueEnd, AlbumKey(t))).ToList();
            var done = new Progress<int>(n => StatusText.Text = L.F("Расчёт громкости: {0} из {1}…", n, items.Count));
            StatusText.Text = L.F("Расчёт громкости: {0} из {1}…", 0, items.Count);
            var results = await Task.Run(() => ReplayGainCalculator.Calculate(items, done));
            await _library.Run(r =>
            {
                foreach (var x in results) r.SetCalculatedReplayGain(x.Id, x.TrackGain, x.TrackPeak, x.AlbumGain, x.AlbumPeak, x.Error);
            });
            await ReloadAsync();
            var ok = results.Count(r => r.Error == null);
            AppLog.Info($"ReplayGain для выбранных: {ok} из {results.Count}");
            StatusText.Text = L.F("Громкость рассчитана для {0}.", Plural(ok, "трека", "треков", "треков"));
        }
        catch (Exception ex)
        {
            AppLog.Error("ReplayGain для выбранных не рассчитан", ex);
            StatusText.Text = ex.Message;
        }
        finally
        {
            _loudnessRunning = false;
        }
    }

    // ── Креты Serato ──────────────────────────────────────────────────────────

    private static bool IsCrate(string path) => path.EndsWith(".crate", StringComparison.OrdinalIgnoreCase);

    internal static List<string> DroppedPaths(DragEventArgs e)
    {
        var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
        return paths.Count > 0 ? paths : PathsFromText(e.DataTransfer.TryGetText());
    }

    private static List<string> CratePaths(DragEventArgs e) => DroppedPaths(e).Where(IsCrate).ToList();

    /// <summary>«Импорт кретов Serato…»: окно выбора открывается в папке кретов Serato.</summary>
    internal async Task ImportSeratoCratesDialogAsync()
    {
        var subcrates = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "_Serato_", "Subcrates");
        var start = Directory.Exists(subcrates) ? await StorageProvider.TryGetFolderFromPathAsync(subcrates) : null;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Импорт кретов Serato"), AllowMultiple = true, FileTypeFilter = [CrateType], SuggestedStartLocation = start,
        });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0) await ImportSeratoCratesAsync(paths, appendTo: null);
    }

    /// <summary>Креты: новые плейлисты (<paramref name="appendTo"/> null) или записи — в конец этого обычного плейлиста.</summary>
    internal async Task ImportSeratoCratesAsync(IReadOnlyList<string> crates, long? appendTo)
    {
        if (_library == null) return;
        if (appendTo is { } target && IsSmartPlaylist(target)) return;
        int count = 0, found = 0, added = 0, unavailable = 0;
        long? last = null;
        var errors = new List<string>();
        foreach (var crate in crates.OrderBy(c => Path.GetFileName(c), NaturalComparer.Instance))
        {
            try
            {
                var all = _all;
                var result = await _library.Run(r => CrateImport.Import(r, crate, all, appendTo));
                count++;
                found += result.Found;
                added += result.Added;
                unavailable += result.Unavailable;
                last = result.PlaylistId;
                AppLog.Info($"Крет «{Path.GetFileNameWithoutExtension(crate)}»: найдено {result.Found}, новых {result.Added}, недоступно {result.Unavailable}");
                if (result.Added > 0) await ReloadAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                AppLog.Error($"Крет не импортирован: {crate}", ex);
                errors.Add($"{Path.GetFileNameWithoutExtension(crate)}: {ex.Message}");
            }
        }
        await ReloadAsync();
        if (added > 0) StartAnalysisIfEnabled();
        if (last is { } id && appendTo == null) await SelectSidebarKeyAsync($"playlist:{id}");
        if (count == 0 && errors.Count == 0) return;
        var message = L.F("Найдено в медиатеке: {0}. Добавлено новых: {1}. Недоступно: {2}.", found, added, unavailable);
        if (unavailable > 0)
            message += " " + L.T("Остальных файлов нет на диске или к ним нет доступа — добавьте их папки в медиатеку и импортируйте креты снова.");
        if (errors.Count > 0) message += "\n\n" + L.T("Не импортированы:") + "\n" + string.Join("\n", errors.Take(10));
        await MessageWindow.Show(this, L.F("Импортировано кретов Serato: {0}", count), message);
    }

    // ── Перетаскивание на папку и папки на плейлист ───────────────────────────

    /// <summary>Треки, брошенные на папку медиатеки, копируются в неё файлами, копии — в медиатеку (как на Mac).</summary>
    internal async Task CopyTracksToFolderAsync(IReadOnlyList<long> trackIds, string targetFolder)
    {
        if (_library == null || trackIds.Count == 0) return;
        var ids = trackIds.ToHashSet();
        // Трек из CUE — часть образа: копировался бы весь альбом, такие не копируются.
        var sources = _all.Where(t => ids.Contains(t.Id) && !t.IsMissing && !t.IsCueTrack).Select(t => t.FilePath).ToList();
        if (sources.Count == 0) return;
        StatusText.Text = L.F("Копирую в «{0}»: {1}…", Path.GetFileName(targetFolder.TrimEnd(Path.DirectorySeparatorChar)), sources.Count);
        try
        {
            var result = await Task.Run(() => FileCopy.CopyInto(sources, targetFolder));
            AppLog.Info($"Скопировано в папку {targetFolder}: {result.Copied.Count}, пропущено {result.Skipped}, ошибок {result.Errors.Count}");
            if (result.Copied.Count > 0) await ImportDroppedAsync(result.Copied);
            StatusText.Text = L.F("Скопировано в папку: {0}.", Plural(result.Copied.Count, "файл", "файла", "файлов"))
                              + (result.Errors.Count > 0 ? " " + L.F("Не скопировано: {0}", result.Errors[0]) : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Треки не скопированы в папку", ex);
            await MessageWindow.Show(this, L.T("Треки не скопированы в папку"), ex.Message);
        }
    }

    /// <summary>Папка, брошенная на плейлист: все её треки (в порядке папки) — в конец плейлиста.</summary>
    internal async Task AddFolderToPlaylistAsync(FolderDrag folder, long playlistId)
    {
        if (_library == null || IsSmartPlaylist(playlistId)) return;
        var all = _all;
        var ids = await _library.Run(r => r.FolderTrackIds(folder.FolderId, folder.SubPath, all));
        await AddToPlaylistAsync(playlistId, ids.Where(id => all.FirstOrDefault(t => t.Id == id) is { IsMissing: false }).ToList());
    }

    private void OnFolderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _folderPress = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.ClickCount > 1) return;
        if ((e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext is not SidebarNode { FolderId: not null } node) return;
        _folderPress = e;
        _folderPressNode = node;
        _folderStart = e.GetPosition(this);
    }

    private void OnFolderPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_folderPress is not { } press || _folderPressNode is not { FolderId: { } folderId } node || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _folderStart.X) < DragThreshold && Math.Abs(p.Y - _folderStart.Y) < DragThreshold) return;
        _folderPress = null;
        var data = new DataTransfer();
        var item = new DataTransferItem();
        item.Set(FolderFormat, new FolderDrag(folderId, node.Source is TrackSource.Subfolder(_, var sub) ? sub : null));
        data.Add(item);
        _ = DoFolderDragAsync(press, data);
    }

    private static async Task DoFolderDragAsync(PointerPressedEventArgs press, DataTransfer data)
    {
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy | DragDropEffects.Move); } // Move — порядок папок
        catch (Exception ex) { AppLog.Warn($"Перетаскивание папки не удалось: {ex.Message}"); }
    }

    private static FolderDrag? FolderDragOf(DragEventArgs e) => e.DataTransfer.TryGetValue(FolderFormat);
}

using Avalonia;
using Avalonia.Controls;
using AdornerLayer = Avalonia.Controls.Primitives.AdornerLayer;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Перетаскивание мышью — как на Mac: файлы и папки из Проводника — в медиатеку (на плейлист — сразу в него, в очередь —
/// в очередь); треки из таблицы — в плейлист, в очередь, наружу (в Проводник, Telegram, почту — файлами);
/// порядок в плейлисте и в очереди — перетаскиванием.
/// </summary>
public partial class MainWindow
{
    /// <summary>Треки, которые тащат внутри плеера (откуда и какие записи).</summary>
    internal sealed record TrackDrag(IReadOnlyList<long> TrackIds, long? PlaylistId, IReadOnlyList<long> EntryIds, IReadOnlyList<int> QueueIndexes,
        TrackSource? From = null);

    internal static readonly DataFormat<TrackDrag> TracksFormat = DataFormat.CreateInProcessFormat<TrackDrag>("donskikh-tracks");
    internal const double DragThreshold = 6;
    private PointerPressedEventArgs? _dragPress;
    private Point _dragStart;
    private Control? _dragSource;
    /// <summary>Выделенное в миг нажатия: само нажатие на строку оставляет выделенной только её (голосовое 26.12).</summary>
    private IReadOnlyList<object> _dragRows = [];
    /// <summary>Вместо системного переноса (в тестах его нет).</summary>
    internal Action<TrackDrag>? DragForTest;

    private void SetupDragDrop()
    {
        foreach (var target in new Control[] { TrackGrid, PlaylistTree, QueueList, FolderTree, LibraryList })
        {
            DragDrop.SetAllowDrop(target, true);
            target.AddHandler(DragDrop.DragOverEvent, OnDragOver);
            target.AddHandler(DragDrop.DropEvent, OnDrop);
        }
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => ShowDropLine(null)); // увели из окна — линии не оставаться
        foreach (var source in new Control[] { TrackGrid, QueueList })
        {
            source.AddHandler(PointerPressedEvent, OnDragPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            source.AddHandler(PointerMovedEvent, OnDragPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
            source.AddHandler(PointerReleasedEvent, (_, _) => _dragPress = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
    }

    // ── Начало перетаскивания ─────────────────────────────────────────────────

    private void OnDragPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragPress = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.ClickCount > 1) return;
        // Только по строке (не по заголовку колонки и не по полосе прокрутки).
        if ((e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true) == null
            && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) == null) return;
        _dragPress = e;
        _dragStart = e.GetPosition(this);
        _dragSource = sender as Control;
        _dragRows = [];
        if (e.KeyModifiers != KeyModifiers.None) return; // с Ctrl и Shift выделение меняют
        var row = (e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext
                  ?? (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext;
        var selected = (sender == QueueList ? QueueList.SelectedItems : TrackGrid.SelectedItems)?.OfType<object>().ToList() ?? [];
        if (selected.Count > 1 && selected.Any(s => ReferenceEquals(s, row))) _dragRows = selected;
    }

    /// <summary>Нажали на одну из выделенных и потащили — выделение возвращается, и едут все.</summary>
    private void RestoreDragSelection()
    {
        if (_dragRows.Count == 0) return;
        var rows = _dragRows.ToHashSet(ReferenceEqualityComparer.Instance);
        _dragRows = [];
        // Пока держали, список могли перечитать: чужие строки не выделяются.
        if (_dragSource == QueueList)
        {
            foreach (var item in QueueList.Items.Where(i => i != null && rows.Contains(i) && QueueList.SelectedItems?.Contains(i) == false).ToList()) QueueList.SelectedItems!.Add(item);
            return;
        }
        var already = TrackGrid.SelectedItems.OfType<object>().ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var row in DisplayedRows().Where(r => rows.Contains(r) && !already.Contains(r))) TrackGrid.SelectedItems.Add(row);
    }

    private void OnDragPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragPress is not { } press || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _dragStart.X) < DragThreshold && Math.Abs(p.Y - _dragStart.Y) < DragThreshold) return;
        _dragPress = null;
        RestoreDragSelection();
        var drag = _dragSource == QueueList ? QueueDrag() : GridDrag();
        if (drag == null || drag.TrackIds.Count == 0) return;
        if (DragForTest is { } test) { test(drag); return; }
        _ = StartDragAsync(press, drag);
    }

    private TrackDrag? GridDrag()
    {
        var rows = TrackGrid.SelectedItems.OfType<TrackRow>().ToList();
        if (rows.Count == 0) return null;
        if (rows.Count > 1) // в порядке списка, а не в том, в каком выделяли
        {
            var chosen = rows.ToHashSet<object>(ReferenceEqualityComparer.Instance);
            rows = DisplayedRows().Where(chosen.Contains).ToList();
        }
        var playlistId = _source is TrackSource.Playlist(var id) && !IsSmartSource() ? id : (long?)null;
        return new TrackDrag(rows.Select(r => r.Track.Id).ToList(), playlistId,
            rows.Where(r => r.EntryId != null).Select(r => r.EntryId!.Value).ToList(), [], _source);
    }

    private TrackDrag? QueueDrag()
    {
        var items = QueueList.SelectedItems?.OfType<QueueItem>().Where(i => !i.IsCurrent).OrderBy(i => i.Index).ToList() ?? [];
        return items.Count == 0 ? null : new TrackDrag(items.Select(i => i.Track.Id).ToList(), null, [], items.Select(i => i.Index).ToList());
    }

    /// <summary>Начать перенос треков (таблица, очередь, список среднего плеера). Ответ — что ушло не всё; null — всё.</summary>
    internal async Task<string?> StartDragAsync(PointerPressedEventArgs press, TrackDrag drag)
    {
        var data = new DataTransfer();
        var inside = new DataTransferItem();
        inside.Set(TracksFormat, drag);
        data.Add(inside);
        // Наружу (Проводник, Telegram, почта) — сами файлы. Трек из CUE-образа — его отрезок во временном WAV
        // (как на Mac: иначе ушёл бы весь образ). Сверх пределов и пропавшие — не молча (W6, 14.12).
        var plan = DragOutPlan.Make(_all.Where(t => drag.TrackIds.Contains(t.Id)).ToList());
        var paths = plan.Files.Select(t => t.FilePath).ToList();
        var failed = 0;
        if (plan.Cue.Count > 0)
        {
            var exported = await Task.Run(() => plan.Cue.Select(t =>
            {
                try { return CueTrackExport.Export(t); }
                catch (Exception ex) { AppLog.Warn($"Отрезок CUE для переноса не записан: {ex.Message}"); return null; }
            }).ToList());
            failed = exported.Count(p => p == null);
            paths.AddRange(exported.Where(p => p != null).Select(p => p!));
        }
        var note = plan.Summary(paths.Count, failed);
        if (note != null)
        {
            StatusText.Text = note;
            AppLog.Info($"Перенос наружу: {note}");
        }
        foreach (var path in paths)
        {
            if (await StorageProvider.TryGetFileFromPathAsync(path) is { } file)
            {
                var item = new DataTransferItem();
                item.SetFile(file);
                data.Add(item);
            }
        }
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy | DragDropEffects.Move); }
        catch (Exception ex) { AppLog.Warn($"Перетаскивание не удалось: {ex.Message}"); }
        return note;
    }

    // ── Куда можно бросить ────────────────────────────────────────────────────

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        ShowDropLine(null);
        var inside = e.DataTransfer.TryGetValue(TracksFormat);
        var files = e.DataTransfer.Contains(DataFormat.File);
        var node = NodeUnder(e);
        e.DragEffects = DragDropEffects.None;
        if (OrderDropAllowed(sender, e, node)) { e.DragEffects = DragDropEffects.Move; return; } // порядок в панели
        if (GroupMoveUnder(sender, e) != null) { e.DragEffects = DragDropEffects.Move; return; } // порядок разделов
        if (PlaylistDragOf(e) != null) return;
        if (sender == PlaylistTree)
        {
            if (node?.PlaylistId is { } pid && !IsSmartPlaylist(pid) && (inside != null || files || FolderDragOf(e) != null)) e.DragEffects = DragDropEffects.Copy;
            // Креты на пустое место списка плейлистов — новые плейлисты.
            else if (node == null && files) e.DragEffects = DragDropEffects.Copy;
        }
        else if (sender == FolderTree && inside != null)
        {
            // Треки на папку медиатеки — копирование файлов в неё (как на Mac).
            if (node is { FolderPathOnDisk: not null, IsUnavailable: false }) e.DragEffects = DragDropEffects.Copy;
        }
        // Переставить нельзя — бросить всё равно даём: тогда плеер объяснит причину, а не промолчит.
        else if (sender == TrackGrid && ReorderBlockFor(inside) != null)
        {
            e.DragEffects = DragDropEffects.Move;
            var at = ListPlaceUnder(e);
            if (UnderPlayingInList(inside!, at.Offset).Count > 0) ShowDropLine(at.Y); // сюда — «следующим», и в отсортированном
        }
        else if (sender == TrackGrid && OpenPlaylistToAdd() != null && (FolderDragOf(e) != null || ComesFromOutside(inside)))
        {
            // Папка из панели или треки очереди — в открытый плейлист, на это место (как на Mac).
            e.DragEffects = DragDropEffects.Copy;
            if (OpenPlaylistForDrop() != null) ShowDropLine(FileDropPlace(e).Y);
        }
        else if (sender == TrackGrid && inside?.From is TrackSource.Folder or TrackSource.Subfolder && Equals(inside.From, _source))
        {
            if (ShowsOwnOrder) e.DragEffects = DragDropEffects.Move; // свой порядок папки
        }
        else if (sender == QueueList)
        {
            if (inside != null || files) e.DragEffects = inside?.QueueIndexes.Count > 0 ? DragDropEffects.Move : DragDropEffects.Copy;
        }
        else if (sender == TrackGrid && inside?.PlaylistId is { } from && _source is TrackSource.Playlist(var current) && from == current)
        {
            if (ShowsOwnOrder) e.DragEffects = DragDropEffects.Move; // порядок в плейлисте
        }
        // Текст (ссылка на файл, путь) — тоже принимается: из него берутся пути, а если их нет — подсказка, а не «запрет».
        else if (files || inside == null && e.DataTransfer.Contains(DataFormat.Text))
        {
            e.DragEffects = DragDropEffects.Copy; // в медиатеку, а на открытый плейлист — на это место
            if (sender == TrackGrid && inside == null && OpenPlaylistForDrop() != null) ShowDropLine(FileDropPlace(e).Y);
        }
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.Handled && sender == this) return;
        e.Handled = true;
        ShowDropLine(null);
        var place = sender == TrackGrid ? FileDropPlace(e) : default; // до импорта: он перечитывает таблицу
        var inside = e.DataTransfer.TryGetValue(TracksFormat);
        var paths = inside == null ? DroppedPaths(e) : [];
        if (await OrderDropAsync(sender, e, NodeUnder(e))) return; // порядок папок и плейлистов
        if (GroupMoveUnder(sender, e) is { } group) { await MovePlaylistToAsync(group.Moved, group.Target); return; }
        if (PlaylistDragOf(e) != null) return;
        if (FolderDragOf(e) is { } folderDrag)
        {
            if (sender == PlaylistTree && NodeUnder(e)?.PlaylistId is { } target && !IsSmartPlaylist(target)) await AddFolderToPlaylistAsync(folderDrag, target);
            else if (sender == TrackGrid && OpenPlaylistToAdd() is { } shown)
                await AddFolderToPlaylistAsync(folderDrag, OpenPlaylistForDrop() == null ? shown : place.Home ?? shown, OpenPlaylistForDrop() == null ? null : place.Before);
            return;
        }
        if (inside == null && paths.Count == 0)
        {
            // Отчёт тестера 02.12: перетащенное «исчезало» молча. Чаще всего тащат из списка загрузок браузера —
            // там не файлы, а ссылки; плеер говорит, как сделать иначе.
            AppLog.Warn($"Перетаскивание: нет файлов (форматы: {string.Join(", ", e.DataTransfer.Formats.Select(f => f.ToString()).Take(8))})");
            StatusText.Text = NoFilesMessage;
            return;
        }
        try
        {
            if (sender == PlaylistTree && NodeUnder(e)?.PlaylistId is { } pid && !IsSmartPlaylist(pid))
            {
                // Креты Serato на плейлист — их треки в конец этого плейлиста (как на Mac).
                if (inside == null && paths.Where(p => p.EndsWith(".crate", StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } crates)
                {
                    await ImportSeratoCratesAsync(crates, appendTo: pid);
                    paths = paths.Except(crates).ToList();
                    if (paths.Count == 0) return;
                }
                var ids = inside?.TrackIds ?? await ImportDroppedWithFoldersAsync(paths);
                await AddToPlaylistAsync(pid, ids);
            }
            else if (sender == FolderTree && inside != null)
            {
                if (NodeUnder(e) is { FolderPathOnDisk: { } folderPath, IsUnavailable: false }) await CopyTracksToFolderAsync(inside.TrackIds, folderPath);
            }
            else if (sender == TrackGrid && inside != null && ReorderBlockFor(inside) is { } block)
            {
                var at = ListPlaceUnder(e).Offset; // по линии: нижняя половина строки — уже под ней
                if (IsDropOnOwnPlace(inside, DisplayedRows().ElementAtOrDefault(at))) return;
                if (UnderPlayingInList(inside, at) is { Count: > 0 } next)
                {
                    // Прямо под играющий — значит, следующим: порядок списка при этом не меняется (как на Mac).
                    _player?.MakeNext(next);
                    StatusText.Text = L.F("Следующими играют: {0}.", Plural(next.Count, "трек", "трека", "треков"));
                    return;
                }
                // Окно — после того как система закончит само перетаскивание.
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = ExplainReorderBlockAsync(block));
            }
            else if (sender == TrackGrid && inside?.From is TrackSource.Folder or TrackSource.Subfolder && Equals(inside.From, _source) && ShowsOwnOrder)
            {
                var target = (e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext as TrackRow;
                var offset = target == null ? _rows.Count : _rows.ToList().FindIndex(r => r.Track.Id == target.Track.Id);
                var next = IsDropOnOwnPlace(inside, target) ? [] : UnderPlayingInList(inside, target == null ? int.MaxValue : DisplayedRows().IndexOf(target));
                await DropInFolderAsync(inside.TrackIds, Math.Max(0, offset));
                if (next.Count > 0) _player?.MakeNext(next);
            }
            else if (sender == QueueList)
            {
                var at = QueueIndexUnder(e);
                if (inside is { QueueIndexes.Count: > 0 } q) _player?.MoveInQueue(q.QueueIndexes, at ?? _player.QueueTracks.Count);
                else
                {
                    var ids = inside?.TrackIds ?? await ImportDroppedWithFoldersAsync(paths);
                    AddTracksToQueue(ids, at);
                }
            }
            else if (sender == TrackGrid && inside is { PlaylistId: { } from, EntryIds.Count: > 0 } moved
                     && _source is TrackSource.Playlist(var current) && from == current && ShowsOwnOrder)
            {
                var target = (e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext as TrackRow;
                var home = target?.PlaylistId ?? SubfolderUnder(e) ?? current;
                var ownersDiffer = _rows.Any(r => r.EntryId is { } id && moved.EntryIds.Contains(id) && (r.PlaylistId ?? current) != current);
                if (home != current || target == null && SubfolderUnder(e) != null || ownersDiffer && target != null)
                {
                    await MoveBetweenSubfoldersAsync(home, moved.EntryIds, target);
                    return;
                }
                var offset = target == null ? _rows.Count : _rows.ToList().FindIndex(r => r.EntryId == target.EntryId);
                var next = DroppedUnderPlaying(_rows.ToList(), moved.EntryIds, Math.Max(0, offset));
                await ChangePlaylistsAsync(r => r.MovePlaylistEntries(current, moved.EntryIds, Math.Max(0, offset)));
                if (next.Count > 0) _player?.MakeNext(next);
            }
            else if (sender == TrackGrid && ComesFromOutside(inside) && OpenPlaylistToAdd() is { } added)
            {
                var own = OpenPlaylistForDrop() != null;
                await AddToPlaylistAsync(own ? place.Home ?? added : added, inside!.TrackIds, own ? place.Before : null);
            }
            else if (inside == null && paths.Count > 0)
            {
                // Плейлист — тот, что был открыт, когда бросили: пока файлы читаются, могли перейти в другой раздел.
                var open = _source is TrackSource.Playlist(var id) && !IsSmartPlaylist(id) ? id : (long?)null;
                var own = OpenPlaylistForDrop() != null;
                var before = own ? place.Before : null;
                if (own && open != null) open = place.Home ?? open; // бросили в подпапку
                var ids = await ImportDroppedWithFoldersAsync(paths);
                // Бросили на открытый обычный плейлист — треки сразу в него (как на Mac), туда, куда бросили.
                if (ids.Count > 0 && open is { } playlist) await AddToPlaylistAsync(playlist, ids, before);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Перетаскивание не выполнено", ex);
            StatusText.Text = ex.Message;
        }
    }

    /// <summary>Перенос в подпапку, из неё или внутри неё; сразу под играющий — значит, следующим.</summary>
    private async Task MoveBetweenSubfoldersAsync(long home, IReadOnlyList<long> entryIds, TrackRow? before)
    {
        var ids = InListOrder(entryIds);
        var next = before == null ? [] : DroppedUnderPlaying(_rows.ToList(), ids, _rows.ToList().FindIndex(r => r.EntryId == before.EntryId));
        await ChangePlaylistsAsync(r => r.MoveEntriesTo(home, ids, before?.EntryId));
        if (next.Count > 0) _player?.MakeNext(next);
    }

    // ── Место для файлов из Проводника (голосовое 25.12: «чтобы закидывался туда, куда я его ставлю, а не в конец») ──

    /// <summary>Открытый обычный плейлист в своём порядке; при сортировке у места нет смысла — null.</summary>
    private long? OpenPlaylistForDrop() =>
        _source is TrackSource.Playlist(var id) && !IsSmartPlaylist(id) && ShowsOwnOrder ? id : null;

    /// <summary>Открытый обычный плейлист — в него можно добавлять и при сортировке (тогда в конец).</summary>
    private long? OpenPlaylistToAdd() => _source is TrackSource.Playlist(var id) && !IsSmartPlaylist(id) ? id : null;

    /// <summary>Треки не из открытого списка: из очереди или другого списка.</summary>
    private bool ComesFromOutside(TrackDrag? inside) => inside != null && (inside.QueueIndexes.Count > 0 || !Equals(inside.From, _source));

    /// <summary>Место под мышью в показанном списке: перед какой строкой (число строк — в конец) и где линия.</summary>
    private (int Offset, double? Y) ListPlaceUnder(DragEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true) is not { DataContext: TrackRow target } row) return (int.MaxValue, null);
        var top = row.TranslatePoint(default, TrackGrid)?.Y ?? 0;
        var after = e.GetPosition(row).Y >= row.Bounds.Height / 2;
        return (DisplayedRows().IndexOf(target) + (after ? 1 : 0), after ? top + row.Bounds.Height : top);
    }

    /// <summary>Перенос внутри открытого списка — любого, и отсортированного, и папки — прямо под играющий трек: эти треки; иначе пусто.</summary>
    internal List<Track> UnderPlayingInList(TrackDrag inside, int offset)
    {
        if (_player?.CurrentTrack is not { } playing) return [];
        var rows = DisplayedRows();
        var entries = inside.EntryIds.ToHashSet();
        var tracks = inside.TrackIds.ToHashSet();
        bool Moved(TrackRow r) => entries.Count > 0 ? r.EntryId is { } e && entries.Contains(e) : tracks.Contains(r.Track.Id);
        var above = Math.Min(offset, rows.Count) - 1;
        while (above >= 0 && Moved(rows[above])) above--;
        if (above < 0 || rows[above].Track.Id != playing.Id) return [];
        var moving = rows.Where(r => Moved(r) && r.Track.Id != playing.Id).ToList();
        return moving.Select(r => r.Track).Where(t => !t.IsMissing).DistinctBy(t => t.Id).ToList();
    }

    /// <summary>Перед какой записью встанет брошенное (null — в конец), в какой подпапке и где показать линию.</summary>
    internal (long? Before, double? Y, long? Home) FileDropPlace(DragEventArgs e)
    {
        if (SubfolderUnder(e) is { } folder) return (null, null, folder);
        if ((e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true) is not { DataContext: TrackRow target } row) return (null, null, null);
        var top = row.TranslatePoint(default, TrackGrid)?.Y ?? 0;
        var rows = DisplayedRows();
        var index = rows.IndexOf(target);
        // Нижняя половина строки — после неё: иначе в самый конец длинного списка не попасть.
        var after = e.GetPosition(row).Y >= row.Bounds.Height / 2;
        if (after) index++;
        var before = index >= 0 && index < rows.Count && rows[index].PlaylistId == target.PlaylistId ? rows[index].EntryId : null; // конец подпапки
        return (before, after ? top + row.Bounds.Height : top, target.PlaylistId);
    }

    private Border? _dropLine;
    internal bool IsDropLineShown => _dropLine is { IsVisible: true };

    /// <summary>Линия, куда встанет трек (как в среднем плеере); null — убрать.</summary>
    private void ShowDropLine(double? y)
    {
        if (y == null) { if (_dropLine != null) _dropLine.IsVisible = false; return; }
        if (_dropLine == null)
        {
            if (AdornerLayer.GetAdornerLayer(TrackGrid) is not { } layer) return;
            _dropLine = new Border
            {
                Height = 2, IsHitTestVisible = false, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                Background = Application.Current?.FindResource("Accent") as Avalonia.Media.IBrush,
            };
            AdornerLayer.SetAdornedElement(_dropLine, TrackGrid);
            layer.Children.Add(_dropLine);
        }
        _dropLine.Margin = new Thickness(6, Math.Clamp(y.Value - 1, 0, Math.Max(0, TrackGrid.Bounds.Height - 2)), 6, 0);
        _dropLine.IsVisible = true;
    }

    /// <summary>
    /// Перенос в списке прямо под играющий трек (просьба автора Mac 03.12: «перетаскиваю песню, которую хочу следующей,
    /// а он играет, как изначально спланировал») — перенесённые треки; иначе пусто.
    /// </summary>
    internal List<Track> DroppedUnderPlaying(IReadOnlyList<TrackRow> rows, IReadOnlyCollection<long> entryIds, int offset)
    {
        if (_player?.CurrentTrack is not { } playing) return [];
        var moved = entryIds.ToHashSet();
        var above = Math.Min(offset, rows.Count) - 1;
        while (above >= 0 && rows[above].EntryId is { } e && moved.Contains(e)) above--;
        if (above < 0 || rows[above].Track.Id != playing.Id) return [];
        return rows.Where(r => r.EntryId is { } e && moved.Contains(e) && r.Track.Id != playing.Id).Select(r => r.Track).ToList();
    }

    /// <summary>Пути из текста перетаскивания: «file:///…» или обычные пути по строке; только существующие.</summary>
    internal static List<string> PathsFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var result = new List<string>();
        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = raw.Trim('"');
            string? path = null;
            if (Uri.TryCreate(line, UriKind.Absolute, out var uri) && uri.IsFile) path = uri.LocalPath;
            else if (Path.IsPathRooted(line)) path = line;
            if (path != null && !StartupOptions.IsNetworkPath(path) && (File.Exists(path) || Directory.Exists(path))) result.Add(path);
        }
        return result;
    }

    private static SidebarNode? NodeUnder(DragEventArgs e) =>
        (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext as SidebarNode;

    private int? QueueIndexUnder(DragEventArgs e) =>
        ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as QueueItem)?.Index;

    private bool IsSmartPlaylist(long id) => _playlists.FirstOrDefault(p => p.Id == id)?.IsSmart != false;

    /// <param name="before">Запись, перед которой вставить; null — в конец.</param>
    internal async Task AddToPlaylistAsync(long playlistId, IReadOnlyList<long> ids, long? before = null)
    {
        if (ids.Count == 0 || _library == null) return;
        IReadOnlyList<long> added = [];
        await ChangePlaylistsAsync(r => added = r.InsertIntoPlaylist(playlistId, ids, before));
        if (before != null) await PlayNextIfUnderPlayingAsync(playlistId, added);
        var name = _playlists.FirstOrDefault(p => p.Id == playlistId)?.Name ?? "";
        StatusText.Text = L.F("В «{0}» добавлено: {1}.", name, Plural(ids.Count, "трек", "трека", "треков"));
    }

    /// <summary>Вставили прямо под играющий трек — значит, хотят слышать следующим, как и при перестановке.</summary>
    private async Task PlayNextIfUnderPlayingAsync(long playlistId, IReadOnlyList<long> added)
    {
        var source = new TrackSource.Playlist(playlistId);
        var rows = await RowsForPanelAsync(source);
        var next = DroppedUnderPlaying(rows, added, rows.ToList().FindIndex(r => r.EntryId == added[0]));
        if (next.Count == 0) return;
        FollowPanelOrder(source, rows); // сначала очередь идёт за новым порядком: MakeNext первым отцепил бы её от плейлиста
        _player?.MakeNext(next);
    }

    internal void AddTracksToQueue(IReadOnlyList<long> ids, int? at)
    {
        if (_player == null || ids.Count == 0) return;
        var byId = _all.ToDictionary(t => t.Id);
        var tracks = ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        if (at is { } index) _player.InsertIntoQueue(tracks, index);
        else _player.AddToQueue(tracks);
    }

    private static string NoFilesMessage =>
        L.T("Не удалось взять файлы. Перетащите их из Проводника (например, из папки «Загрузки») или нажмите «Добавить папку».");

    /// <summary>
    /// Как <see cref="ImportDroppedAsync"/>, но с треками брошенных папок: раньше папка, брошенная на плейлист или в очередь,
    /// попадала только в медиатеку, а в плейлист — молча ничего.
    /// </summary>
    internal async Task<IReadOnlyList<long>> ImportDroppedWithFoldersAsync(IReadOnlyList<string> paths)
    {
        var ids = (await ImportDroppedAsync(paths)).ToList();
        foreach (var folder in paths.Where(Directory.Exists))
        {
            var root = Path.GetFullPath(folder);
            ids.AddRange(FolderPath.Inside(root, _all, t => t.AudioPath)
                .OrderBy(t => t.AudioPath, StringComparer.CurrentCultureIgnoreCase).ThenBy(t => t.CueStart ?? 0).Select(t => t.Id));
        }
        return ids.Distinct().ToList();
    }

    /// <summary>Файлы, брошенные в средний или мини-плеер. Возвращает сообщение, что получилось.</summary>
    internal async Task<string> AcceptCompactDropAsync(IReadOnlyList<string> paths, PanelSource target, CompactPlaylistPanel.FilePlace? at = null)
    {
        if (paths.Count == 0)
        {
            AppLog.Warn("Перетаскивание в компактный плеер: нет файлов");
            return NoFilesMessage;
        }
        try
        {
            var ids = await ImportDroppedWithFoldersAsync(paths);
            AppLog.Info($"Перетаскивание в компактный плеер: путей {paths.Count}, треков {ids.Count}, {(target.IsQueue ? "в очередь" : target.PlaylistId != null ? "в плейлист" : "в медиатеку")}");
            if (target.IsQueue) AddTracksToQueue(ids, at?.Queue);
            else if (target.PlaylistId is { } playlist && !IsSmartPlaylist(playlist)) await AddToPlaylistAsync(at?.Home ?? playlist, ids, at?.BeforeEntry);
            return StatusText.Text ?? "";
        }
        catch (Exception ex)
        {
            AppLog.Error("Перетаскивание в компактный плеер не выполнено", ex);
            return ex.Message;
        }
    }

    /// <summary>
    /// Брошенное из Проводника: папки — в медиатеку (с проверкой), аудиофайлы — в медиатеку по одному, плейлисты (M3U,
    /// DONSKIKH) — импорт, «Ключ дона» — подтверждение. Возвращает id добавленных треков (для плейлиста или очереди).
    /// </summary>
    internal async Task<IReadOnlyList<long>> ImportDroppedAsync(IReadOnlyList<string> paths)
    {
        if (_library == null || paths.Count == 0) return [];
        var ids = new List<long>();
        foreach (var folder in paths.Where(Directory.Exists)) await ImportFolderAsync(folder);
        foreach (var key in paths.Where(p => p.EndsWith(".donskikhkey", StringComparison.OrdinalIgnoreCase)))
            OpenDonor(DonorWindow.Mode.Confirm, acceptedFromLink: Donor.AcceptKeyFile(key));
        foreach (var list in paths.Where(p => Path.GetExtension(p).ToLowerInvariant() is ".m3u" or ".m3u8" or ".donskikhplaylist"))
            await ImportPlaylistFileAsync(list);
        if (paths.Where(p => p.EndsWith(".crate", StringComparison.OrdinalIgnoreCase) && File.Exists(p)).ToList() is { Count: > 0 } crates)
            await ImportSeratoCratesAsync(crates, appendTo: null);
        var audio = paths.Where(p => File.Exists(p) && AudioFormats.IsSupported(p)).ToList();
        if (audio.Count > 0)
        {
            var added = await _library.Run(r => new LibraryImporter(r.Database).ImportFiles(audio));
            ids.AddRange(added);
            // Файл уже в медиатеке (тащат из своей же папки) — перечитывать все треки незачем.
            var here = _all.Where(t => !t.IsMissing).Select(t => t.Id).ToHashSet();
            if (added.Count == 0 || !added.All(here.Contains)) await ReloadAsync();
            StartAnalysisIfEnabled();
            StatusText.Text = L.F("Добавлено в медиатеку: {0}", Plural(added.Count, "трек", "трека", "треков"));
            AppLog.Info($"Перетащено файлов: {audio.Count}, в медиатеке: {added.Count}");
        }
        return ids;
    }
}

/// <summary>
/// Что уходит наружу при перетаскивании: до 200 обычных файлов и до 20 треков CUE (каждый — запись WAV перед началом).
/// Остальное и пропавшие с диска — в сводке для строки состояния, а не молча (W6, 14.12).
/// </summary>
internal sealed record DragOutPlan(IReadOnlyList<Track> Files, IReadOnlyList<Track> Cue, int Selected, int OverFileLimit, int OverCueLimit, int Missing)
{
    public const int MaxFiles = 200;

    public static DragOutPlan Make(IReadOnlyList<Track> selected)
    {
        var present = selected.Where(t => !t.IsMissing).ToList();
        var plain = present.Where(t => !t.IsCueTrack).ToList();
        var cue = present.Where(t => t.IsCueTrack).ToList();
        return new(plain.Take(MaxFiles).ToList(), cue.Take(CueTrackExport.MaxPerDrag).ToList(), selected.Count,
            Math.Max(0, plain.Count - MaxFiles), Math.Max(0, cue.Count - CueTrackExport.MaxPerDrag), selected.Count - present.Count);
    }

    /// <summary>Сводка, если уходит не всё выделенное; null — уходит всё.</summary>
    public string? Summary(int prepared, int exportFailed)
    {
        if (prepared == Selected) return null;
        var reasons = new List<string>();
        if (OverFileLimit > 0) reasons.Add(L.F("{0} сверх предела {1} файлов", OverFileLimit, MaxFiles));
        if (OverCueLimit > 0) reasons.Add(L.F("{0} сверх предела {1} треков CUE", OverCueLimit, CueTrackExport.MaxPerDrag));
        if (exportFailed > 0) reasons.Add(L.F("{0} треков CUE не удалось записать", exportFailed));
        if (Missing > 0) reasons.Add(L.F("{0} файлов нет на диске", Missing));
        return L.F("Для переноса подготовлено {0} из {1}", prepared, Selected) + (reasons.Count > 0 ? ": " + string.Join(", ", reasons) : "");
    }
}


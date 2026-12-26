using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Перетаскивание строк в среднем плеере (отчёт 6ec836) — как в главном окне: порядок в очереди и в обычном плейлисте,
/// на кнопку плейлиста — добавить в него, наружу (Проводник, Telegram) — файлами.
/// </summary>
public sealed partial class CompactPlaylistPanel
{
    private readonly Border _dropLine = new()
    {
        Height = 2, Background = CompactIcons.Accent, IsVisible = false, IsHitTestVisible = false,
        VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 0),
    };

    private PointerPressedEventArgs? _rowPress;
    private Point _rowPressAt;
    private List<PanelRow> _rowPressRows = [];

    /// <summary>Вместо системного переноса (в тестах его нет).</summary>
    internal Action<MainWindow.TrackDrag>? DragForTest;

    private static TrackRow ToTrackRow(PanelRow row) => new(row.Track, EntryId: row.EntryId);

    private void SetupRowDrag()
    {
        _list.AddHandler(PointerPressedEvent, OnRowPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        _list.AddHandler(PointerMovedEvent, OnRowMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        _list.AddHandler(PointerReleasedEvent, (_, _) => _rowPress = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.SetAllowDrop(_list, true);
        _list.AddHandler(DragDrop.DragOverEvent, OnRowDragOver);
        _list.AddHandler(DragDrop.DragLeaveEvent, (_, _) => _dropLine.IsVisible = false);
        _list.AddHandler(DragDrop.DropEvent, OnRowDrop);
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        _rowPress = null;
        if (!e.GetCurrentPoint(_list).Properties.IsLeftButtonPressed || e.ClickCount > 1 || e.KeyModifiers != KeyModifiers.None) return;
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not PanelRow row) return;
        _rowPress = e;
        _rowPressAt = e.GetPosition(_list);
        // Нажали на одну из выделенных — тащим все: само нажатие оставит выделенной только её.
        var selected = Selected();
        _rowPressRows = selected.Contains(row) ? selected.OrderBy(_visible.IndexOf).ToList() : [row];
    }

    private void OnRowMoved(object? sender, PointerEventArgs e)
    {
        if (_rowPress is not { } press || !e.GetCurrentPoint(_list).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(_list);
        if (Math.Abs(p.X - _rowPressAt.X) < MainWindow.DragThreshold && Math.Abs(p.Y - _rowPressAt.Y) < MainWindow.DragThreshold) return;
        _rowPress = null;
        var rows = _rowPressRows.Where(_visible.Contains).ToList(); // пока держали, список могли перечитать
        if (rows.Count == 0) return;
        if (rows.Count > 1)
        {
            _list.Selection.BeginBatchUpdate();
            foreach (var row in rows) _list.Selection.Select(_visible.IndexOf(row));
            _list.Selection.EndBatchUpdate();
        }
        var drag = DragOf(rows);
        if (DragForTest is { } test) { test(drag); return; }
        _ = DragRowsAsync(press, drag);
    }

    private MainWindow.TrackDrag DragOf(IReadOnlyList<PanelRow> rows) => new(rows.Select(r => r.Track.Id).ToList(),
        IsRegularPlaylist ? _current.PlaylistId : null,
        rows.Where(r => r.EntryId != null).Select(r => r.EntryId!.Value).ToList(),
        rows.Where(r => r.QueueIndex != null).Select(r => r.QueueIndex!.Value).ToList(), _current.Source);

    private async Task DragRowsAsync(PointerPressedEventArgs press, MainWindow.TrackDrag drag)
    {
        try { if (await _main.StartDragAsync(press, drag) is { } note) ShowNote(note); }
        catch (Exception ex) { AppLog.Warn($"Перетаскивание строк не удалось: {ex.Message}"); }
        finally { _dropLine.IsVisible = false; }
    }

    private bool IsRegularPlaylist => _current.PlaylistId is { } id && _main.PlaylistsForPanel.FirstOrDefault(p => p.Id == id) is { IsSmart: false };

    /// <summary>Почему порядок здесь не изменить; null — можно.</summary>
    private string? ReorderBlock()
    {
        if (!_current.IsQueue && !IsRegularPlaylist) return L.T("Порядок меняется в очереди и в обычных плейлистах.");
        return _visible.Count != _rows.Count ? L.T("Очистите поиск, чтобы менять порядок треков.") : null;
    }

    private void OnRowDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetValue(MainWindow.TracksFormat) is not { } drag)
        {
            // Файлы и текст принимает окно; список показывает, куда они встанут.
            var show = (e.DataTransfer.Contains(DataFormat.File) || e.DataTransfer.Contains(DataFormat.Text)) && ReorderBlock() == null && _visible.Count > 0;
            if (show) ShowDropLine(e);
            _dropLine.IsVisible = show;
            return;
        }
        e.Handled = true;
        // Нельзя — бросить всё равно даём: тогда плеер скажет причину, а не промолчит (как в главном окне).
        e.DragEffects = Equals(drag.From, _current.Source) ? DragDropEffects.Move : DragDropEffects.None;
        var can = e.DragEffects == DragDropEffects.Move && ReorderBlock() == null;
        if (can) ShowDropLine(e);
        _dropLine.IsVisible = can;
    }

    private void ShowDropLine(DragEventArgs e)
    {
        ScrollAtEdge(e.GetPosition(_list).Y);
        _dropLine.Margin = new Thickness(6, Math.Clamp(DropPlace(e).Y - 1, 0, Math.Max(0, _list.Bounds.Height - 2)), 6, 0);
    }

    /// <summary>Место файлов в списке: номер в очереди или запись плейлиста, перед которой они встанут (пусто — в конец), и сам плейлист, если это подпапка.</summary>
    internal sealed record FilePlace(int? Queue, long? BeforeEntry, long? Home = null);

    private FilePlace? _filePlace;

    /// <summary>Место, куда бросили файлы, — один раз: сам приём идёт в окне.</summary>
    internal FilePlace? TakeFilePlace()
    {
        var place = _filePlace;
        _filePlace = null;
        return place;
    }

    private FilePlace? PlaceAt(int index) => _visible.Count == 0 || _current.IsQueue && index >= _visible.Count ? null
        : _current.IsQueue ? new(index, null)
        : index >= _visible.Count ? new(null, null, _visible[^1].PlaylistId) : new(null, _visible[index].EntryId, _visible[index].PlaylistId);

    private long _lastEdgeScroll;

    /// <summary>У верхнего и нижнего края список прокручивается сам — иначе дальше видимого не перетащить.</summary>
    private void ScrollAtEdge(double y)
    {
        const double edge = 28, step = 24;
        var by = y < edge ? -step : y > _list.Bounds.Height - edge ? step : 0;
        var now = Environment.TickCount64;
        if (by == 0 || now - _lastEdgeScroll < 40 || _list.FindDescendantOfType<ScrollViewer>() is not { } scroll) return;
        _lastEdgeScroll = now;
        scroll.Offset = scroll.Offset.WithY(Math.Clamp(scroll.Offset.Y + by, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
    }

    /// <summary>Куда встанет брошенное: перед какой строкой и где рисовать линию.</summary>
    private (int Index, double Y) DropPlace(DragEventArgs e)
    {
        var y = e.GetPosition(_list).Y;
        (int Index, double Y)? last = null;
        foreach (var (index, top, height) in _list.GetRealizedContainers()
                     .Select(c => (_list.IndexFromContainer(c), c.TranslatePoint(default, _list)?.Y ?? double.NaN, c.Bounds.Height))
                     .Where(t => t.Item1 >= 0 && !double.IsNaN(t.Item2)).OrderBy(t => t.Item1))
        {
            if (y < top + height / 2) return (index, top);
            last = (index + 1, top + height);
        }
        return last ?? (_visible.Count, 0);
    }

    private void OnRowDrop(object? sender, DragEventArgs e)
    {
        _dropLine.IsVisible = false;
        if (e.DataTransfer.TryGetValue(MainWindow.TracksFormat) is not { } drag)
        {
            _filePlace = ReorderBlock() == null ? PlaceAt(DropPlace(e).Index) : null;
            return;
        }
        e.Handled = true;
        if (!Equals(drag.From, _current.Source)) return;
        var at = DropPlace(e).Index;
        if (ReorderBlock() is { } reason)
        {
            if (!IsOwnPlace(drag, at)) ShowNote(reason);
            return;
        }
        _ = MoveRowsAsync(drag, at);
    }

    private bool IsOwnPlace(MainWindow.TrackDrag drag, int at)
    {
        var tracks = drag.TrackIds.ToHashSet();
        var entries = drag.EntryIds.ToHashSet();
        var places = Enumerable.Range(0, _visible.Count).Where(i => _current.IsQueue ? drag.QueueIndexes.Contains(i)
            : _visible[i].EntryId is { } entry ? entries.Contains(entry) : tracks.Contains(_visible[i].Track.Id)).ToList();
        return places.Count > 0 && places[^1] - places[0] == places.Count - 1 && at >= places[0] && at <= places[^1] + 1;
    }

    internal async Task MoveRowsAsync(MainWindow.TrackDrag drag, int at)
    {
        if (IsOwnPlace(drag, at)) return;
        try
        {
            if (_current.IsQueue)
            {
                // Пока тащили, очередь могла стать другой: места уже не те — не переставлять чужое.
                var queue = _player.QueueTracks;
                if (drag.QueueIndexes.Zip(drag.TrackIds).Any(p => p.First >= queue.Count || queue[p.First].Id != p.Second)) return;
                _player.MoveInQueue(drag.QueueIndexes, at);
                Refresh();
            }
            else if (_current.PlaylistId is { } id)
            {
                var next = _main.DroppedUnderPlaying(_rows.Select(ToTrackRow).ToList(), drag.EntryIds, at);
                // В списке есть подпапки — строка встаёт туда, где показана линия, и в ту подпапку.
                var place = PlaceAt(at);
                var ids = _rows.Where(r => r.EntryId is { } e && drag.EntryIds.Contains(e)).Select(r => r.EntryId!.Value).ToList();
                if (_rows.Any(r => r.PlaylistId != id)) await _main.ChangePlaylistsAsync(r => r.MoveEntriesTo(place?.Home ?? id, ids, place?.BeforeEntry));
                else await _main.ChangePlaylistsAsync(r => r.MovePlaylistEntries(id, drag.EntryIds, at));
                if (next.Count == 0) return;
                // Сначала очередь идёт за новым порядком, как в главном окне: MakeNext первым отцепил бы её от плейлиста.
                var source = new TrackSource.Playlist(id);
                _main.FollowPanelOrder(source, await _main.RowsForPanelAsync(source));
                _player.MakeNext(next);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Перестановка в среднем плеере не выполнена", ex);
            ShowNote(ex.Message);
        }
    }

    /// <summary>Строки списка на кнопку плейлиста — добавить в его конец.</summary>
    private void SetupQuickTrackDrop(ToggleButton button, long id)
    {
        bool Regular() => _main.PlaylistsForPanel.FirstOrDefault(p => p.Id == id) is { IsSmart: false };
        button.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (!e.DataTransfer.Contains(MainWindow.TracksFormat)) return;
            e.Handled = true;
            e.DragEffects = Regular() ? DragDropEffects.Copy : DragDropEffects.None;
        });
        button.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (e.DataTransfer.TryGetValue(MainWindow.TracksFormat) is not { } drag) return;
            e.Handled = true;
            if (Regular()) _ = AddDroppedAsync(id, drag.TrackIds);
        });
    }

    private async Task AddDroppedAsync(long playlistId, IReadOnlyList<long> ids)
    {
        try { ShowNote(await _main.AddToPlaylistFromPanelAsync(playlistId, ids)); }
        catch (Exception ex)
        {
            AppLog.Error("Треки не добавлены в плейлист", ex);
            ShowNote(ex.Message);
        }
    }
}

using System.ComponentModel;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Donskikh.Core.Library;

namespace Donskikh.App;

/// <summary>
/// Щелчок по заголовку колонки — как на Mac (0.22.0): обычный — основная сортировка, Ctrl-щелчок — дополнительная
/// (вторая) колонка, Ctrl+Shift-щелчок по дополнительной — убрать её. Логика — <see cref="HeaderSort"/>.
/// </summary>
public partial class MainWindow
{
    private KeyModifiers _headerModifiers;

    private void SetupHeaderSort()
    {
        TrackGrid.AddHandler(PointerPressedEvent, (_, e) => _headerModifiers = e.KeyModifiers, RoutingStrategies.Tunnel, handledEventsToo: true);
        TrackGrid.AddHandler(KeyDownEvent, (_, e) => _headerModifiers = e.KeyModifiers, RoutingStrategies.Tunnel, handledEventsToo: true);
        TrackGrid.Sorting += OnHeaderSorting;
    }

    private void OnHeaderSorting(object? sender, DataGridColumnEventArgs e)
    {
        if (TrackGrid.ItemsSource is not DataGridCollectionView || e.Column.SortMemberPath is not { Length: > 0 } path) return;
        e.Handled = true;
        var ctrl = (_headerModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        var shift = (_headerModifiers & KeyModifiers.Shift) != 0;
        SortByHeader(path, ctrl, shift);
    }

    /// <summary>Щелчок по заголовку колонки с сортировкой <paramref name="path"/> (для проверок — без мыши).</summary>
    internal void SortByHeader(string path, bool ctrl = false, bool shift = false)
    {
        if (TrackGrid.ItemsSource is not DataGridCollectionView view) return;
        var next = HeaderSort.Apply(CurrentHeaderSort(), path, ctrl, shift);
        view.SortDescriptions.Clear();
        foreach (var key in next)
            view.SortDescriptions.Add(DataGridSortDescription.FromPath(key.Column, key.Ascending ? ListSortDirection.Ascending : ListSortDirection.Descending));
        UpdateCounts();
        UpdateListState();
    }

    /// <summary>Сортировка таблицы по заголовкам: основная, затем дополнительная.</summary>
    internal IReadOnlyList<SortKey> CurrentHeaderSort() =>
        TrackGrid.ItemsSource is DataGridCollectionView view
            ? view.SortDescriptions.Select(d => new SortKey(d.PropertyPath, d.Direction == ListSortDirection.Ascending)).ToList()
            : [];

    private string? ColumnTitle(string path) =>
        TrackGrid.Columns.FirstOrDefault(c => c.SortMemberPath == path)?.Header as string;
}

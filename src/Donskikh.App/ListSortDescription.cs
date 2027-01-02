using System.Collections;
using System.ComponentModel;
using Avalonia.Collections;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Сортировка таблицы треков по колонке в порядке Mac (<see cref="ListOrder"/>). Ключ строки считается один раз.</summary>
internal sealed class ListSortDescription : DataGridSortDescription
{
    private readonly ListOrder.Key _key;
    private readonly RowComparer _comparer;

    public ListSortDescription(string column, bool ascending)
    {
        PropertyPath = column;
        Ascending = ascending;
        _key = ListOrder.For(column);
        _comparer = new RowComparer(this);
    }

    private bool Ascending { get; }
    public override string PropertyPath { get; }
    public override ListSortDirection Direction => Ascending ? ListSortDirection.Ascending : ListSortDirection.Descending;
    public override IComparer<object> Comparer => _comparer;
    public override DataGridSortDescription SwitchSortDirection() => new ListSortDescription(PropertyPath, !Ascending);

    public override IOrderedEnumerable<object> OrderBy(IEnumerable<object> seq) =>
        _key.Text is { } text ? seq.OrderBy(o => text((TrackRow)o), Texts) : seq.OrderBy(o => _key.Number!((TrackRow)o), Numbers);

    public override IOrderedEnumerable<object> ThenBy(IOrderedEnumerable<object> seq) =>
        _key.Text is { } text ? seq.ThenBy(o => text((TrackRow)o), Texts) : seq.ThenBy(o => _key.Number!((TrackRow)o), Numbers);

    /// <summary>Строки по <paramref name="first"/>, равные — по этой колонке.</summary>
    public IEnumerable<TrackRow> SortAfter(ListSortDescription first, IEnumerable<TrackRow> rows) => ThenBy(first.OrderBy(rows)).Cast<TrackRow>();

    private IComparer<string?> Texts => new MissingLast<string?>(v => v == null, string.CompareOrdinal, Ascending);
    private IComparer<double?> Numbers => new MissingLast<double?>(v => v == null, (a, b) => a!.Value.CompareTo(b!.Value), Ascending);

    private sealed class MissingLast<T>(Func<T?, bool> missing, Comparison<T?> compare, bool ascending) : IComparer<T>
    {
        public int Compare(T? x, T? y) => (missing(x), missing(y)) switch
        {
            (true, true) => 0,
            (true, false) => 1,
            (false, true) => -1,
            _ => ascending ? compare(x, y) : compare(y, x),
        };
    }

    private sealed class RowComparer(ListSortDescription owner) : IComparer<object>, IComparer
    {
        public int Compare(object? x, object? y) => (x, y) switch
        {
            (TrackRow a, TrackRow b) => owner._key.Text is { } text ? owner.Texts.Compare(text(a), text(b))
                : owner.Numbers.Compare(owner._key.Number!(a), owner._key.Number!(b)),
            _ => 0, // заголовок раздела
        };
    }
}

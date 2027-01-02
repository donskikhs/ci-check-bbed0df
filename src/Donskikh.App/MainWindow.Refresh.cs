using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Обновление строк на месте (как на Mac 1.1.6–1.1.7): после прослушивания и анализа из базы читаются только
/// изменившиеся треки, а не вся медиатека; поиск, сортировка и очередь сразу видят новые значения.
/// </summary>
public partial class MainWindow
{
    internal async Task RefreshTracksAsync(IReadOnlyCollection<long> ids, bool duringAnalysis = false)
    {
        if (_library == null || ids.Count == 0 || _closing) return;
        var reloadTicket = _reloadTicket;
        var fresh = await _library.Run(r => r.TracksByIds(ids));
        // Пока читали, медиатеку перечитали целиком — там уже свежие данные.
        if (reloadTicket != _reloadTicket || _closing) return;
        if (fresh.Count != ids.Distinct().Count()) { await ReloadAsync(); return; } // трек убрали — проще перечитать
        var map = fresh.ToDictionary(t => t.Id);
        var oldIndexed = ReferenceEquals(_indexedTracks, _all);
        _all = _all.Select(t => map.GetValueOrDefault(t.Id) ?? t).ToList();
        if (oldIndexed)
        {
            foreach (var t in fresh) _searchIndex[t.Id] = SearchText(t);
            _indexedTracks = _all;
        }
        _player?.TracksRefreshed(map);
        // Источники, состав которых зависит от прослушиваний и анализа, — заново из базы (только строки раздела).
        if (_source is TrackSource.RecentlyPlayed or TrackSource.History or TrackSource.Favorites || IsSmartSource())
        {
            await LoadRowsAsync(keepScroll: true);
            return;
        }
        UpdateRows(map, duringAnalysis);
        if (fresh.Any(t => t.IsUnreadable)) RefreshRowClasses(); // пометка — сразу, а не со следующим треком
    }

    private static readonly TimeSpan ReorderPause = TimeSpan.FromSeconds(15);
    private const int BigList = 3000;
    private DateTime _lastReorder;
    private bool _reorderQueued;

    /// <summary>Сколько раз таблица строилась заново (для тестов).</summary>
    internal int ViewBuilds { get; private set; }

    /// <summary>
    /// Свежие данные — в те же строки. Таблица строится заново, только если от правки зависит, какие строки видны и в каком
    /// порядке; в большом списке во время анализа — не чаще раза в 15 секунд.
    /// </summary>
    private void UpdateRows(Dictionary<long, Track> map, bool duringAnalysis)
    {
        var changed = new HashSet<TrackRow>();
        var rebuild = false;
        var affects = ViewDependsOn();
        foreach (var row in _rows)
        {
            if (!map.TryGetValue(row.Track.Id, out var fresh)) continue;
            rebuild |= affects(row.Track, fresh);
            row.Track = fresh;
            changed.Add(row);
        }
        if (changed.Count == 0) return;
        if (rebuild && !(duringAnalysis && _rows.Count > BigList && DateTime.UtcNow - _lastReorder < ReorderPause))
        {
            _lastReorder = DateTime.UtcNow;
            ApplyView(keepScroll: true);
            return;
        }
        // Ячейки читают строку, когда она становится их данными: видимым строкам — заново.
        foreach (var shown in TrackGrid.GetVisualDescendants().OfType<DataGridRow>().Where(r => r.DataContext is TrackRow t && changed.Contains(t)).ToList())
        {
            var row = shown.DataContext;
            shown.DataContext = null;
            shown.DataContext = row;
            SetRowClasses(shown);
        }
        if (!rebuild || _reorderQueued) return;
        _reorderQueued = true;
        DispatcherTimer.RunOnce(() =>
        {
            _reorderQueued = false;
            if (_closing) return;
            _lastReorder = DateTime.UtcNow;
            ApplyView(keepScroll: true);
        }, ReorderPause);
    }

    /// <summary>Зависит ли вид списка от разницы между прежним и свежим треком: поиск, фильтр, сортировка, итоги внизу.</summary>
    private Func<Track, Track, bool> ViewDependsOn()
    {
        var query = SearchBox?.Text?.Trim() ?? "";
        var scope = CurrentSearchScope;
        var format = _formatFilter;
        var preset = SortBox?.SelectedIndex ?? 0;
        var sorts = TrackGrid.ItemsSource is DataGridCollectionView view
            ? view.SortDescriptions.Select(d => d.PropertyPath ?? "").Where(p => p.StartsWith("Track.", StringComparison.Ordinal))
                .Select(p => typeof(Track).GetProperty(p["Track.".Length..])).ToList()
            : [];
        var words = scope == SearchScope.Bpm ? query.Split(' ', StringSplitOptions.RemoveEmptyEntries) : TrackSearch.Tokens(query);
        return (old, now) =>
            old.IsMissing != now.IsMissing || old.Duration != now.Duration || old.FileSize != now.FileSize
            || query.Length > 0 && (scope == SearchScope.All ? SearchText(old) != SearchText(now)
                : TrackSearch.Matches(old, words, scope) != TrackSearch.Matches(now, words, scope))
            || format != null && FormatFilter.Matches(old, format) != FormatFilter.Matches(now, format)
            || preset is >= 1 and <= 4 && (old.Bpm != now.Bpm || old.CamelotKey != now.CamelotKey)
            || preset == 5 && (old.DisplayArtist != now.DisplayArtist || old.DisplayTitle != now.DisplayTitle)
            || sorts.Any(p => p == null || !Equals(p.GetValue(old), p.GetValue(now)));
    }

    private bool IsSmartSource() =>
        _source is TrackSource.Playlist p && _playlists.FirstOrDefault(x => x.Id == p.PlaylistId)?.IsSmart == true;

    private void OnPlayCounted(long trackId) => _ = RefreshTracksAsync([trackId]);
}

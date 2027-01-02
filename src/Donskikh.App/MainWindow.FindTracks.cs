using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.ExternalPlaylists;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>«Файл → Найти треки…»: связь окна с медиатекой (как <c>AppModel+ExternalPlaylist.swift</c> на Mac).</summary>
public partial class MainWindow
{
    /// <summary>Один клиент на программу; в тестах подменяется.</summary>
    internal static Lazy<HttpClient> YandexHttp { get; set; } = new(() => YandexMusic.CreateClient(UpdateService.Version));

    /// <summary>Сколько кандидатов без ISRC дочитывать за один поиск (как на Mac).</summary>
    private const int IsrcBackfillLimit = 50;

    private async Task ShowFindTracksAsync()
    {
        if (_library == null) return;
        await CreateFindTracksWindow().ShowDialog(WindowOwner.Visible(this));
    }

    internal FindTracksWindow CreateFindTracksWindow() => new(new FindTracksWindow.Services(
        // Разбор большого ответа — не в потоке окна.
        (link, ct) => Task.Run(() => new YandexMusic(YandexHttp.Value).LoadAsync(link, ct), ct),
        MatchExternalAsync, CreateFoundPlaylistAsync, ShowTracksInListAsync));

    private async Task<IReadOnlyList<FindTracksWindow.Row>> MatchExternalAsync(ExternalPlaylist playlist, CancellationToken ct)
    {
        var library = _all;
        var rows = await Task.Run(() => MatchRows(library, playlist, ct), ct);
        // ISRC искомого известен (ссылка на один трек), а у похожих в медиатеке — нет: дочитываем его из тегов и сверяем снова.
        if (playlist is { IsSingleTrack: true, Tracks: [{ Isrc: not null } wanted] } && await BackfillIsrcAsync(library, wanted, ct))
        {
            library = _all;
            rows = await Task.Run(() => MatchRows(library, playlist, ct), ct);
        }
        AppLog.Info($"Найти треки: искали {rows.Count}, найдено {rows.Count(r => r.Result == ExternalMatch.Kind.Found)}, "
                    + $"похожих {rows.Count(r => r.Result == ExternalMatch.Kind.Similar)}");
        return rows;
    }

    private static List<FindTracksWindow.Row> MatchRows(IReadOnlyList<Track> library, ExternalPlaylist playlist, CancellationToken ct)
    {
        var matcher = new ExternalTrackMatcher(library, ct);
        var byId = library.ToDictionary(t => t.Id);
        return playlist.Tracks.Select((item, i) =>
        {
            ct.ThrowIfCancellationRequested();
            var match = matcher.Match(item, strict: playlist.IsSingleTrack);
            return new FindTracksWindow.Row(i + 1, item, match.Result, match.Ids.Select(id => new FindTracksWindow.Candidate(id, CandidateLabel(byId[id]))).ToList());
        }).ToList();
    }

    private static string CandidateLabel(Track t) =>
        (string.IsNullOrEmpty(t.Artist) ? t.Title : $"{t.Artist} — {t.Title}") + $" · {t.DurationText}";

    private async Task<bool> BackfillIsrcAsync(IReadOnlyList<Track> library, ExternalTrack wanted, CancellationToken ct)
    {
        if (_library == null) return false;
        try
        {
            var found = await Task.Run(() => IsrcBackfill.Read(new ExternalTrackMatcher(library, ct).Candidates(new RecordingKey(wanted))
                .Select(e => library[e.Index]).Where(t => t.Isrc == null).Take(IsrcBackfillLimit), ct), ct);
            if (found.Count == 0) return false;
            var saved = await _library.Run(r => r.SaveIsrc(found));
            await RefreshTracksAsync(saved.Keys.ToList());
            return saved.Count > 0;
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            AppLog.Warn($"ISRC не дочитан: {ex.Message}"); // поиск и без кода даёт ответ
            return false;
        }
    }

    private async Task<bool> CreateFoundPlaylistAsync(string name, IReadOnlyList<long> ids)
    {
        if (_library == null) return false;
        Core.Database.LibraryRepository.FilledPlaylist? created;
        try { created = await _library.Run(r => r.CreateFilledPlaylist(name, ids)); }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            AppLog.Error("Плейлист из найденных треков не создан", ex);
            await MessageWindow.Show(this, L.T("Плейлист не создан"), ex.Message);
            return false;
        }
        if (created == null)
        {
            await MessageWindow.Show(this, L.T("Плейлист не создан"), L.T("Этих треков уже нет в медиатеке."));
            return false;
        }
        await ReloadAsync();
        await SelectSidebarKeyAsync($"playlist:{created.Id}");
        StatusText.Text = L.F("Плейлист «{0}» создан", created.Name)
            + (created.Skipped > 0 ? ". " + L.F("Треков, которых уже нет в медиатеке, не добавлено: {0}.", created.Skipped) : "");
        AppLog.Info($"Плейлист из найденных треков: {created.Added}, пропущено {created.Skipped}");
        return true;
    }

    /// <summary>«Показать в медиатеке»: «Все треки» без поиска и фильтра, найденные строки выделены, первая — на виду.</summary>
    private async Task ShowTracksInListAsync(IReadOnlyList<long> ids)
    {
        SetAlbumsView(false); // показываем строки, а не сетку альбомов
        _formatFilter = null;
        UpdateFilterButton();
        if (!string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Text = "";
            // TextChanged приходит позже, а отложенный поиск перестроил бы список поверх выделения.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            _searchTimer?.Stop();
        }
        if ((LibraryList.ItemsSource as IEnumerable<SidebarNode>)?.FirstOrDefault(n => n.Key == "all") is not { } all) return;
        _syncingSelection = true;
        FolderTree.SelectedItem = null;
        PlaylistTree.SelectedItem = null;
        LibraryList.SelectedItem = all;
        _syncingSelection = false;
        await SelectAsync(all);
        var wanted = ids.ToHashSet();
        var rows = DisplayedRows().Where(r => wanted.Contains(r.Track.Id)).ToList();
        if (rows.Count == 0) return;
        TrackGrid.SelectedItem = rows[0];
        foreach (var row in rows.Skip(1)) TrackGrid.SelectedItems.Add(row);
        TrackGrid.ScrollIntoView(rows[0], null);
        TrackGrid.Focus();
    }
}

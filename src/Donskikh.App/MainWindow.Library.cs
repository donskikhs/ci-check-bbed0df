using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Медиатека в окне: боковая панель, разделы, папки, проверка и слежение, меню треков и папок.</summary>
public partial class MainWindow
{
    private const string SelectionSettingKey = "win.sidebar.selection";
    internal static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private LibraryService? _library;
    private IReadOnlyList<Track> _all = [];
    private IReadOnlyList<TrackRow> _rows = [];
    private List<TrackRow> _visible = [];
    private TrackSource _source = new TrackSource.AllTracks();
    private string _selectedKey = "all";
    private IReadOnlyList<LibraryFolder> _libraryFolders = [];
    private bool _syncingSelection;
    private bool _scanning;
    private HashSet<long>? _pendingScan; // null — ничего; пустой — все папки
    private readonly HashSet<string> _expandedKeys = [];

    /// <summary>Медиатека (для тестов).</summary>
    internal LibraryService? Library => _library;
    internal IReadOnlyList<Track> AllTracks => _all;
    private int _reloadTicket, _rowsTicket;

    /// <summary>Строки, которые сейчас видны в таблице (для тестов).</summary>
    public IReadOnlyList<TrackRow> VisibleRows => _visible;

    private void SetupLibraryUi()
    {
        TrackGrid.ContextMenu = new ContextMenu();
        TrackGrid.ContextMenu.Opening += (_, _) =>
        {
            var subfolder = _menuSubfolder;
            _menuSubfolder = null; // меню с клавиатуры — про выбранные треки
            if (subfolder is not { } id || !BuildSubfolderMenu(TrackGrid.ContextMenu, id)) BuildTrackMenu(TrackGrid.ContextMenu);
        };
        FolderTree.ContextMenu = new ContextMenu();
        FolderTree.ContextMenu.Opening += (_, _) => BuildFolderMenu(FolderTree.ContextMenu);
        FoldersHeader.ContextMenu = new ContextMenu();
        FoldersHeader.ContextMenu.Opening += (_, _) =>
        {
            FoldersHeader.ContextMenu.Items.Clear();
            AddRemoveFoldersItems(FoldersHeader.ContextMenu, null);
            AddFolderSortItems(FoldersHeader.ContextMenu);
        };
        SetupPlaylistUi();
        SetupSidebarOrder();
        SetupViewSwitch();
        SetupListTools(); // фильтр, полосы, прослушка, «Отбор», очередь (0.22.0, MainWindow.Filter.cs)
    }

    private async Task OpenLibraryAsync()
    {
        try
        {
            var path = LibraryDatabase.DefaultPath();
            AppLog.FilePath = Path.Combine(Path.GetDirectoryName(path)!, "Logs", "player.log");
            AppLog.Info($"DONSKIKH Media Player {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} запущен " +
                        $"({System.Runtime.InteropServices.RuntimeInformation.OSDescription}, " +
                        $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})");
            var watch = Stopwatch.StartNew();
            await ApplyPendingRestoreAsync(path);
            _library = await OpenOrRecoverAsync(path);
            await _library.Run(r => r.RecoverTrash()); // перенос в Корзину, оборванный выключением, — до первой проверки папок
            _library.WatchEnabled = UiSettings.Load().WatchFolders;
            CreatePlayer(Path.GetDirectoryName(path)!);
            _library.FoldersChanged += ids => Dispatcher.UIThread.Post(() => _ = RescanAsync(ids, L.T("изменения на диске")));
            var (selection, columns, collapsed, selectionView, sidebarHidden, sidebarWidth, albumsView) = await _library.Run(r =>
                (r.Setting(SelectionSettingKey), r.Setting(ColumnsSettingKey), r.Setting(SidebarCollapsedSettingKey), r.Setting(SelectionViewSettingKey),
                 r.Setting(SidebarHiddenSettingKey), r.Setting(SidebarWidthSettingKey), r.Setting(AlbumsViewSettingKey)));
            LoadColumns(columns);
            await LoadGroupingAsync();
            RestoreSidebarSections(collapsed);
            RestoreSidebarPanel(sidebarHidden, sidebarWidth);
            if (!string.IsNullOrEmpty(selection)) _selectedKey = selection;
            _albumsView = albumsView == "1";
            if (_selectedKey == "albums") (_selectedKey, _albumsView) = ("all", true); // до 0.19.19 «Альбомы» были пунктом панели
            await ReloadAsync();
            if (selectionView == "1") SetSelectionView(true); // вид «Отбор» — как был при закрытии
            await _player!.AttachAsync(_library, _all);
            SetupAnalysis();
            StartAutoBackup();
            AppLog.Info($"Медиатека открыта: {path}, треков {_all.Count} — {watch.ElapsedMilliseconds} мс");
            // Как на Mac: при запуске папки проверяются в фоне (новые, изменённые, пропавшие файлы).
            if (_options.ImportFolder == null && _options.FillDemo == null && UiSettings.Load().RescanOnLaunch) _ = RescanAsync(null, L.T("запуск"));
            StartAnalysisIfEnabled();
            var library = _library;
            SeratoGridsReread = Task.Run(async () =>
            {
                // Открытые списки и очередь держат прежнюю сетку — перечитать медиатеку.
                if (await RereadSeratoGridsAsync(library) > 0) await Dispatcher.UIThread.InvokeAsync(() => ReferenceEquals(library, _library) ? ReloadAsync() : Task.CompletedTask);
            });
        }
        catch (Exception ex)
        {
            AppLog.Error("Не удалось открыть медиатеку", ex); if (ex.InnerException != null) AppLog.Error(ex.ToString());
            _ = MessageWindow.Show(this, "DONSKIKH Media Player", L.F("Не удалось открыть медиатеку:\n{0}", ex.Message));
        }
    }

    /// <summary>
    /// Открыть медиатеку; при явном повреждении файла — спасти данные или взять последнюю исправную копию
    /// (Mac 1.1.15) и сказать человеку, что случилось. Временные ошибки — как раньше, без замены базы.
    /// </summary>
    private async Task<LibraryService> OpenOrRecoverAsync(string path)
    {
        try
        {
            var service = new LibraryService(path);
            try { await service.Run(r => r.CheckReadable()); }
            catch { service.Dispose(); throw; }
            return service;
        }
        catch (Exception ex) when (LibraryRecovery.IsCorruption(ex))
        {
            AppLog.Error("Медиатека повреждена", ex);
            var (outcome, source) = await Task.Run(() => LibraryRecovery.Recover(path));
            var text = outcome switch
            {
                LibraryRecovery.Outcome.Salvaged => L.T("Файл медиатеки был повреждён. Данные спасены — проверьте, всё ли на месте. Повреждённый файл сохранён в резервных копиях."),
                LibraryRecovery.Outcome.FromBackup => L.F("Файл медиатеки был повреждён. Медиатека восстановлена из резервной копии {0}. Изменения после неё могли потеряться.", Path.GetFileName(source)),
                _ => L.T("Файл медиатеки был повреждён, исправных копий нет. Начата новая медиатека — добавьте папки с музыкой. Повреждённый файл сохранён в резервных копиях."),
            };
            Dispatcher.UIThread.Post(() => _ = MessageWindow.Show(this, L.T("Медиатека восстановлена"), text));
            return new LibraryService(path);
        }
    }

    /// <summary>Для проверок.</summary>
    internal Task SeratoGridsReread { get; private set; } = Task.CompletedTask;

    /// <summary>Сетки Serato у MP3 до 0.19.8 прочитаны на 39 мс позже — один раз перечитать в фоне, порциями.</summary>
    internal static async Task<int> RereadSeratoGridsAsync(LibraryService library)
    {
        var done = 0;
        try
        {
            foreach (var part in (await library.Run(r => r.SeratoGridsToReread()).ConfigureAwait(false)).Chunk(50))
            {
                var grids = new List<(long, Core.DJ.SeratoTags.Grid?)>();
                foreach (var (id, path) in part)
                {
                    try
                    {
                        using var file = TagLib.File.Create(path);
                        grids.Add((id, Core.DJ.SeratoTags.ReadBeatGrid(file)));
                    }
                    catch (Exception ex) when (Core.Library.Tagging.IsReadFailure(ex)) { } // диск отключён или файл занят — в другой раз
                }
                if (grids.Count == 0) continue;
                await library.Run(r => r.SaveSeratoGrids(grids)).ConfigureAwait(false);
                done += grids.Count;
            }
            if (done > 0) AppLog.Info($"Сетки Serato перечитаны: {done}");
        }
        catch (Exception ex) { AppLog.Warn($"Сетки Serato не перечитаны: {ex.Message}"); }
        return done;
    }

    // ── Загрузка и показ ──────────────────────────────────────────────────────

    /// <summary>Перечитать медиатеку из базы и обновить панель и таблицу (выбор и раскрытие сохраняются).</summary>
    /// <summary>Сколько раз медиатека перечитана целиком (для проверок).</summary>
    internal int ReloadCount { get; private set; }

    /// <summary>Полное перечитывание ещё идёт: облегчённое его не подменяет, иначе новые треки не показались бы.</summary>
    private bool _fullReloadPending;

    internal async Task ReloadAsync(bool playlistsOnly = false)
    {
        if (_library == null) return;
        if (playlistsOnly && !_fullReloadPending && ReloadCount > 0) { await ReloadPlaylistsAsync(); return; }
        _fullReloadPending = true;
        var watch = Stopwatch.StartNew();
        // Перечитывания могут идти одновременно (анализ, громкость, проверка папок): показывается только самое
        // позднее — иначе раньше начатое, но позже закончившееся вернуло бы на экран устаревшие данные.
        var ticket = ++_reloadTicket;
        ReloadCount++;
        var (all, folders, playlists, pins, djRoots) = await _library.Run(r => (r.AllTracks(), r.Folders(), r.Playlists(), r.Setting(PinsSettingKey), ReadDJRoots(r)));
        if (ticket != _reloadTicket) return;
        _fullReloadPending = false;
        _pins ??= ParsePins(pins);
        _djRoots = djRoots;
        _all = all;
        InvalidateRowCues(); // импорт, синхронизация, «Границы и метки»
        var loadMs = watch.ElapsedMilliseconds;
        BuildSidebar(folders, playlists);
        _library.Watch(folders.Select(f => (f.Id, f.Path)));
        _player?.LibraryChanged(all);
        await LoadRowsAsync(keepScroll: true);
        await FollowClosedPlaylistAsync();
        if (all.Count > 0 && StatusText.Text == L.T("Медиатека пуста — добавьте папку с музыкой.")) StatusText.Text = "";
        if (all.Count == 0) StatusText.Text = L.T("Медиатека пуста — добавьте папку с музыкой.");
        if (all.Count > 3000)
            AppLog.Info($"Медиатека перечитана: {all.Count} треков, база {loadMs} мс, всего {watch.ElapsedMilliseconds} мс");
    }

    private async Task ReloadPlaylistsAsync()
    {
        var ticket = _reloadTicket;
        var playlistsTicket = ++_playlistsTicket;
        var (folders, playlists, djRoots) = await _library!.Run(r => (r.Folders(), r.Playlists(), ReadDJRoots(r)));
        // Начали полное — оно прочитает плейлисты позже и покажет всё само.
        if (ticket != _reloadTicket || playlistsTicket != _playlistsTicket) return;
        _djRoots = djRoots;
        BuildSidebar(folders, playlists);
        _player?.PlaylistsChanged();
        await LoadRowsAsync(keepScroll: true, onlyIfChanged: true);
        await FollowClosedPlaylistAsync();
    }

    private int _playlistsTicket;

    private TrackSource? _rowsSource;

    /// <param name="onlyIfChanged">
    /// Правили плейлисты: если открыто другое («Все треки», папка) и строки те же, таблица не строится заново — это десятки
    /// мегабайт мусора на каждый добавленный трек, а сборка мусора останавливает и звук (отчёт 1d7b35).
    /// </param>
    private async Task LoadRowsAsync(bool keepScroll = false, bool onlyIfChanged = false)
    {
        if (_library == null) return;
        var source = _source;
        var all = _all;
        var ticket = ++_rowsTicket;
        var rows = await _library.Run(r => r.Rows(source, all));
        if (ticket != _rowsTicket) return;
        if (onlyIfChanged && !IsRegularPlaylistOpen && Equals(_rowsSource, source) && SameRows(_rows, rows))
        {
            UpdateAltView();
            return;
        }
        _rows = rows;
        _rowsSource = source;
        FollowSourceOrder(source, rows);
        ApplyColumnVisibility();
        ApplyView(keepScroll);
        UpdateAltView();
    }

    private static bool SameRows(IReadOnlyList<TrackRow> a, IReadOnlyList<TrackRow> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!ReferenceEquals(a[i].Track, b[i].Track) || a[i].EntryId != b[i].EntryId || a[i].Position != b[i].Position
                || a[i].PlaylistId != b[i].PlaylistId || a[i].PlayedAt != b[i].PlayedAt || a[i].DuplicateGroup != b[i].DuplicateGroup) return false;
        return true;
    }

    private void ApplyView(bool keepScroll = false)
    {
        if (TrackGrid == null || CountText == null) return; // окно ещё строится
        var watch = Stopwatch.StartNew();
        ViewBuilds++;
        var selected = TrackGrid.SelectedItem is TrackRow selectedRow ? RowKey(selectedRow) : ((long, long?)?)null;
        var selectedIds = keepScroll ? TrackGrid.SelectedItems.OfType<TrackRow>().Select(RowKey).ToHashSet() : null;
        var anchor = keepScroll ? TrackGrid.GetVisualDescendants().OfType<DataGridRow>()
            .Where(row => row.IsVisible && row.DataContext is TrackRow)
            .Select(row => (Row: (TrackRow)row.DataContext!, Bottom: row.TranslatePoint(new Point(0, row.Bounds.Height), TrackGrid)?.Y))
            .Where(row => row.Bottom is > 0 && row.Bottom <= TrackGrid.Bounds.Height)
            .OrderBy(row => row.Bottom)
            .LastOrDefault().Row : null;
        IEnumerable<TrackRow> rows = _rows;
        var query = SearchBox?.Text?.Trim();
        if (!string.IsNullOrEmpty(query))
        {
            var scope = CurrentSearchScope;
            if (scope == SearchScope.All)
            {
                EnsureSearchIndex();
                var words = TrackSearch.Tokens(query);
                rows = rows.Where(r => _searchIndex.TryGetValue(r.Track.Id, out var text) &&
                                       words.All(w => text.Contains(w, StringComparison.Ordinal)));
            }
            else
            {
                // Поиск с выбором поля (Mac 1.1.12): BPM — число, начало числа или диапазон, тональность — с начала.
                var words = scope == SearchScope.Bpm ? query.Split(' ', StringSplitOptions.RemoveEmptyEntries) : TrackSearch.Tokens(query);
                rows = rows.Where(r => TrackSearch.Matches(r.Track, words, scope));
            }
        }
        if (_formatFilter != null) rows = rows.Where(r => FormatFilter.Matches(r.Track, _formatFilter));
        var sortIndex = SortBox?.SelectedIndex ?? 0;
        rows = sortIndex switch
        {
            1 => SortTracks(rows, t => TrackSorting.KeyThenTempo(t)),
            2 => SortTracks(rows, t => TrackSorting.KeyThenTempo(t, descending: true)),
            3 => SortTracks(rows, t => TrackSorting.TempoThenKey(t)),
            4 => SortTracks(rows, t => TrackSorting.TempoThenKey(t, descending: true)),
            5 => new ListSortDescription("Track.DisplayTitle", true).SortAfter(new ListSortDescription("Track.DisplayArtist", true), rows), // без исполнителя — в конце
            _ => rows,
        };
        _visible = rows.ToList();
        var groups = GroupsOf(_visible);
        // Разделы — подряд: видимый порядок и есть очередь.
        if (groups.Count > 0) _visible = _visible.GroupBy(r => groups[r]).SelectMany(g => g).ToList();
        _shownGroups = groups;
        GroupButton.IsVisible = IsRegularPlaylistOpen;

        // Сортировка щелчком по заголовку сохраняется при поиске и обновлении (если не выбрана в списке); при смене
        // списка — та, что была у него в этот запуск (Mac 1.1.13, «сортировка помнится до закрытия»).
        var oldSorts = _restoreSorts ?? (sortIndex == 0 && TrackGrid.ItemsSource is DataGridCollectionView old
            ? old.SortDescriptions.ToList() : []);
        _restoreSorts = null;
        var view = new DataGridCollectionView(_visible);
        foreach (var sort in oldSorts) view.SortDescriptions.Add(sort);
        view.SortDescriptions.CollectionChanged += (_, _) =>
        {
            // Щёлкнули по заголовку — список «Сортировка» возвращается к «Как в разделе».
            if (view.SortDescriptions.Count == 0 || SortBox!.SelectedIndex == 0) return;
            _suppressSortBox = true;
            SortBox.SelectedIndex = 0;
            _suppressSortBox = false;
        };
        AddGroups(view, groups, _visible);
        TrackGrid.ItemsSource = view;
        RestoreCollapsedGroups(view);
        if (selected is { } id && _visible.FirstOrDefault(r => RowKey(r) == id) is { } again && !IsInCollapsedGroup(again))
        {
            TrackGrid.SelectedItem = again;
            if (!keepScroll) TrackGrid.ScrollIntoView(again, null);
        }
        if (selectedIds is { Count: > 1 })
            foreach (var row in _visible.Where(r => RowKey(r) != selected && selectedIds.Contains(RowKey(r)) && !IsInCollapsedGroup(r)))
                TrackGrid.SelectedItems.Add(row);
        if (anchor is { } previous && _visible.FirstOrDefault(row => RowKey(row) == RowKey(previous)) is { } restored && !IsInCollapsedGroup(restored))
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(TrackGrid.ItemsSource, view))
                    TrackGrid.ScrollIntoView(restored, null);
            }, DispatcherPriority.Loaded);
        UpdateCounts();
        UpdateListState();
        if (_rows.Count > 3000) AppLog.Info($"Таблица: {_visible.Count} строк — {watch.ElapsedMilliseconds} мс");
    }

    /// <summary>Строки в том порядке, в каком они видны (с учётом сортировки по заголовку) — это и есть очередь.</summary>
    internal List<TrackRow> DisplayedRows() =>
        TrackGrid.ItemsSource is DataGridCollectionView view ? view.Cast<TrackRow>().ToList() : _visible;

    private Dictionary<long, string> _searchIndex = [];
    private IReadOnlyList<Track>? _indexedTracks;
    private bool _suppressSortBox;
    private DispatcherTimer? _searchTimer;

    /// <summary>Для каждого трека — одна строка со всеми полями поиска в нижнем регистре (ё → е).</summary>
    private void EnsureSearchIndex()
    {
        if (ReferenceEquals(_indexedTracks, _all)) return;
        var index = new Dictionary<long, string>(_all.Count);
        foreach (var t in _all) index[t.Id] = SearchText(t);
        _searchIndex = index;
        _indexedTracks = _all;
    }

    private static string SearchText(Track t) =>
        Normalize(string.Join('\u0001', t.Title, t.Artist, TrackNaming.UsesFileName || t.DisplayTitle != t.Title ? t.DisplayTitle + '\u0001' + t.DisplayArtist : null, t.AlbumArtist, t.Album, t.Genre, t.DisplayKey,
            t.Comment, t.Label, t.Remixer, t.Composer, t.Grouping, t.FileName));

    private static string Normalize(string text) => TrackSearch.Fold(text);

    private static IEnumerable<TrackRow> SortTracks(IEnumerable<TrackRow> rows, Func<IEnumerable<Track>, IEnumerable<Track>> sort)
    {
        var list = rows.ToList();
        var byTrack = list.GroupBy(r => r.Track.Id).ToDictionary(g => g.Key, g => g.First());
        return sort(list.Select(r => r.Track).DistinctBy(t => t.Id)).Select(t => byTrack[t.Id]);
    }

    /// <summary>Заголовок окна, как на Mac: название открытого раздела, плейлиста, папки или альбома.</summary>
    private void UpdateSectionTitle()
    {
        SectionTitleText.Text = _source switch
        {
            TrackSource.Album a => a.Title,
            _ => new System.Collections.IEnumerable?[] { LibraryList.ItemsSource, AllFoldersList.ItemsSource, FolderTree.ItemsSource, PlaylistTree.ItemsSource }
                .Select(nodes => FindNode(nodes, _selectedKey)).FirstOrDefault(n => n != null)?.Title ?? L.T("Все треки"),
        };
        ToolTip.SetTip(SectionTitleText, SectionTitleText.Text);
    }

    private void UpdateCounts()
    {
        UpdateSectionTitle();
        var tracks = _visible.Select(r => r.Track).DistinctBy(t => t.Id).ToList();
        if (tracks.Count == 0) { CountText.Text = ""; ToolTip.SetTip(CountText, null); return; }
        var seconds = tracks.Sum(t => t.Duration);
        var bytes = tracks.Sum(t => t.FileSize);
        var time = TimeSpan.FromSeconds(seconds);
        var timeText = time.TotalHours >= 24 ? L.F("{0} д {1} ч", (int)time.TotalDays, time.Hours)
            : time.TotalHours >= 1 ? L.F("{0} ч {1} мин", (int)time.TotalHours, time.Minutes)
            : time.TotalMinutes >= 1 ? L.F("{0} мин", time.Minutes) : L.F("{0} с", time.Seconds);
        var size = bytes >= 1L << 30 ? L.F("{0:0.0} ГБ", bytes / (double)(1L << 30)) : L.F("{0:0} МБ", bytes / (double)(1L << 20));
        CountText.Text = $"{Plural(tracks.Count, "трек", "трека", "треков")} · {timeText}";
        ToolTip.SetTip(CountText, size); // объём — в подсказке: на Mac в строке его нет
    }

    internal static string Plural(int n, string one, string few, string many)
    {
        var n10 = n % 10;
        var n100 = n % 100;
        // Другие языки: форма из каталога переводов («{0} треков» → «{0} tracks»), у единицы — своя.
        if (L.Current != "ru") return L.Plural(n, one, many);
        var word = n10 == 1 && n100 != 11 ? one : n10 is >= 2 and <= 4 && n100 is < 12 or > 14 ? few : many;
        return $"{n.ToString("N0", Ru)} {word}";
    }

    // ── Память сортировки и поле поиска ──────────────────────────────────────

    private readonly Dictionary<TrackSource, (int Box, List<DataGridSortDescription> Header)> _sortMemory = [];
    private List<DataGridSortDescription>? _restoreSorts;

    /// <summary>Запомнить сортировку открытого списка (до закрытия плеера, у каждого своя — как на Mac).</summary>
    private void RememberSort()
    {
        var header = SortBox.SelectedIndex == 0 && TrackGrid.ItemsSource is DataGridCollectionView view ? view.SortDescriptions.ToList() : [];
        _sortMemory[_source] = (SortBox.SelectedIndex, header);
    }

    private void RestoreSort()
    {
        var (box, header) = _sortMemory.TryGetValue(_source, out var saved) ? saved : (0, []);
        _suppressSortBox = true;
        SortBox.SelectedIndex = box;
        _suppressSortBox = false;
        _restoreSorts = header;
    }

    internal SearchScope CurrentSearchScope { get; private set; } = SearchScope.All;

    /// <summary>Кнопка «▾» у поиска: где искать — везде или в одном поле (Mac 1.1.12). Узкая — тулбар помещается в 960 точек.</summary>
    private void SetupSearchScopes()
    {
        SearchScopeButton.Flyout = LiveMenu.Create(menu =>
        {
            foreach (var scope in TrackSearch.Scopes)
            {
                var item = new MenuItem
                {
                    Header = scope == SearchScope.Bpm ? "BPM" : L.T(TrackSearch.Title(scope)),
                    ToggleType = MenuItemToggleType.Radio, IsChecked = scope == CurrentSearchScope,
                };
                item.Click += (_, _) => SetSearchScope(scope);
                menu.Items.Add(item);
            }
        });
    }

    internal void SetSearchScope(SearchScope scope)
    {
        CurrentSearchScope = scope;
        SearchScopeButton.Content = scope == SearchScope.All ? "▾" : "●";
        ToolTip.SetTip(SearchScopeButton, L.T("Где искать") + ": " + (scope == SearchScope.Bpm ? "BPM" : L.T(TrackSearch.Title(scope))));
        if (SearchBox == null || TrackGrid == null) return;
        SearchBox.PlaceholderText = CurrentSearchScope == SearchScope.All ? L.T("Поиск: название, исполнитель, альбом")
            : CurrentSearchScope == SearchScope.Bpm ? L.T("BPM: 124, 12 или 120-125") : L.F("Поиск: {0}", L.T(TrackSearch.Title(CurrentSearchScope)));
        ApplyView();
        if (AlbumsShown) UpdateAltView();
    }

    private void OnSortChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSortBox || TrackGrid == null) return;
        // Выбрана сортировка в списке — сортировка по заголовку снимается.
        if (SortBox.SelectedIndex != 0 && TrackGrid.ItemsSource is DataGridCollectionView view) view.SortDescriptions.Clear();
        ApplyView();
    }

    /// <summary>«Искать во всей медиатеке»: раздел меняется, запрос остаётся.</summary>
    private bool _keepSearch;

    private void ClearSearch()
    {
        if (string.IsNullOrEmpty(SearchBox?.Text)) return;
        SearchBox.Text = "";
        // TextChanged приходит позже; список к тому времени уже построен без запроса.
        Dispatcher.UIThread.Post(() => { if (string.IsNullOrEmpty(SearchBox.Text)) _searchTimer?.Stop(); }, DispatcherPriority.Background);
    }

    /// <summary>Поиск — через 120 мс после последней нажатой клавиши (на 25 000 треков не мешает печатать).</summary>
    private void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_searchTimer == null)
        {
            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplyView(); if (AlbumsShown) UpdateAltView(); };
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    // ── Боковая панель ────────────────────────────────────────────────────────

    private void BuildSidebar(IReadOnlyList<LibraryFolder> folders, IReadOnlyList<Playlist> playlists)
    {
        _syncingSelection = true;
        var (pickedFolders, pickedPlaylists) = (Picked(FolderTree).Select(n => n.Key).ToList(), Picked(PlaylistTree).Select(n => n.Key).ToList());
        try
        {
            var all = _all;
            var library = new List<SidebarNode>
            {
                new("overview", L.T("Музыкальная библиотека"), "IconOverview", new TrackSource.Overview()),
                new("all", L.T("Все треки"), "IconAll", new TrackSource.AllTracks(), all.Count),
                new("recentAdded", L.T("Недавно добавленные"), "IconRecentAdded", new TrackSource.RecentlyAdded()),
                new("recentPlayed", L.T("Недавно воспроизведённые"), "IconRecentPlayed", new TrackSource.RecentlyPlayed()),
                new("favorites", L.T("Избранное"), "IconHeartOutline", new TrackSource.Favorites(), all.Count(t => t.IsFavorite)),
                new("history", L.T("История воспроизведения"), "IconHistory", new TrackSource.History()),
                new("statistics", L.T("Статистика"), "IconStatistics", new TrackSource.Statistics()),
                new("duplicates", L.T("Дубликаты"), "IconDuplicates", new TrackSource.Duplicates()),
            };
            var missing = all.Count(t => t.IsMissing);
            if (missing > 0) library.Add(new("missing", L.T("Не найдены на диске"), "IconMissing", new TrackSource.Missing(), missing));
            LibraryList.ItemsSource = library;

            var tree = new List<SidebarNode>();
            foreach (var folder in folders)
            {
                var paths = FolderPath.Inside(folder.Path, all, t => t.FilePath).ConvertAll(t => t.FilePath);
                var available = Directory.Exists(folder.Path);
                var node = new SidebarNode($"folder:{folder.Id}", available ? folder.Name : L.F("{0} (недоступна)", folder.Name),
                    "IconFolder", new TrackSource.Folder(folder.Id), paths.Count)
                {
                    FolderPathOnDisk = folder.Path,
                    IsUnavailable = !available,
                };
                AddChildren(node, FolderNode.Tree(folder.Id, folder.Path, paths));
                node.IsExpanded = _expandedKeys.Contains(node.Key);
                tree.Add(node);
            }
            FolderTree.ItemsSource = tree;
            NoFoldersText.IsVisible = tree.Count == 0;
            _libraryFolders = folders;
            var folderPages = new List<SidebarNode>();
            if (folders.Count > 0) folderPages.Add(new("allFolders", L.T("Все папки"), "IconSubfolder", new TrackSource.AllFolders(), folders.Count));
            if (DownloadsPath() != null) folderPages.Add(new(DownloadsKey, L.T("Загрузки"), "IconSubfolder", new TrackSource.Downloads()));
            AllFoldersList.ItemsSource = folderPages;
            AllFoldersList.IsVisible = folderPages.Count > 0;

            var playlistTree = OrderDJSections(BuildPlaylistNodes(playlists, parentId: null));
            PlaylistTree.ItemsSource = playlistTree;
            NoPlaylistsText.IsVisible = playlistTree.Count == 0;
            _playlists = playlists;
            BuildPinned(tree, playlistTree);

            // Вернуть выбор; если пункта больше нет — «Все треки».
            var allFolders = AllFoldersList.ItemsSource as List<SidebarNode> ?? [];
            var selected = library.FirstOrDefault(n => n.Key == _selectedKey) ?? allFolders.FirstOrDefault(n => n.Key == _selectedKey)
                ?? Find(tree, _selectedKey) ?? Find(playlistTree, _selectedKey);
            if (selected == null)
            {
                selected = library.First(n => n.Key == "all");
                _selectedKey = selected.Key;
            }
            LibraryList.SelectedItem = library.Contains(selected) ? selected : null;
            AllFoldersList.SelectedItem = allFolders.Contains(selected) ? selected : null;
            FolderTree.SelectedItem = Find(tree, selected.Key);
            PlaylistTree.SelectedItem = Find(playlistTree, selected.Key);
            RestorePicked(FolderTree, tree, pickedFolders, selected.Key);
            RestorePicked(PlaylistTree, playlistTree, pickedPlaylists, selected.Key);
            if (_source is not TrackSource.Album album || !Equals(album.Within, selected.Source)) _source = selected.Source; // открытый альбом остаётся
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void AddChildren(SidebarNode parent, IReadOnlyList<FolderNode> nodes)
    {
        foreach (var n in nodes)
        {
            var child = new SidebarNode($"sub:{n.FolderId}|{n.Path}", n.Name, "IconSubfolder",
                new TrackSource.Subfolder(n.FolderId, n.Path), n.TrackCount) { FolderPathOnDisk = n.Path };
            AddChildren(child, n.Children);
            child.IsExpanded = _expandedKeys.Contains(child.Key);
            parent.Children.Add(child);
        }
        parent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(SidebarNode.IsExpanded)) return;
            if (parent.IsExpanded) _expandedKeys.Add(parent.Key); else _expandedKeys.Remove(parent.Key);
        };
    }

    private IReadOnlyList<Playlist> _playlists = [];

    /// <summary>Вложенные плейлисты — деревом, как в панели Mac-версии (и как креты Serato).</summary>
    private List<SidebarNode> BuildPlaylistNodes(IReadOnlyList<Playlist> playlists, long? parentId)
    {
        var nodes = new List<SidebarNode>();
        foreach (var p in playlists.Where(p => p.ParentId == parentId))
        {
            var node = new SidebarNode($"playlist:{p.Id}", p.Name, p.IsSmart ? "IconSmart" : "IconPlaylist", new TrackSource.Playlist(p.Id), p.TrackCount)
            {
                PlaylistId = p.Id,
                IsSmart = p.IsSmart,
            };
            foreach (var child in BuildPlaylistNodes(playlists, p.Id)) node.Children.Add(child);
            node.IsExpanded = _expandedKeys.Contains(node.Key);
            node.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(SidebarNode.IsExpanded)) return;
                if (node.IsExpanded) _expandedKeys.Add(node.Key); else _expandedKeys.Remove(node.Key);
            };
            nodes.Add(node);
        }
        return nodes;
    }

    private static SidebarNode? Find(IEnumerable<SidebarNode> nodes, string key)
    {
        foreach (var n in nodes)
        {
            if (n.Key == key) return n;
            if (Find(n.Children, key) is { } found) return found;
        }
        return null;
    }

    private void OnLibrarySelectionChanged(object? sender, SelectionChangedEventArgs e) => OnSidebarSelection(LibraryList.SelectedItem);
    private void OnFolderSelectionChanged(object? sender, SelectionChangedEventArgs e) => OnTreeSelection(FolderTree, e);
    private void OnPlaylistSelectionChanged(object? sender, SelectionChangedEventArgs e) => OnTreeSelection(PlaylistTree, e);
    private void OnAllFoldersSelectionChanged(object? sender, SelectionChangedEventArgs e) => OnSidebarSelection(AllFoldersList.SelectedItem);

    /// <summary>Выбран пункт в одном из трёх списков панели — в остальных выбор снимается.</summary>
    private void OnSidebarSelection(object? item, TreeView? tree = null)
    {
        if (_syncingSelection || item is not SidebarNode node) return;
        _syncingSelection = true;
        if (!ReferenceEquals(LibraryList.SelectedItem, node)) LibraryList.SelectedItem = null;
        if (tree != FolderTree && !ReferenceEquals(FolderTree.SelectedItem, node)) FolderTree.SelectedItem = null;
        if (tree != PlaylistTree && !ReferenceEquals(PlaylistTree.SelectedItem, node)) PlaylistTree.SelectedItem = null;
        if (!ReferenceEquals(PinnedList.SelectedItem, node)) PinnedList.SelectedItem = null;
        if (!ReferenceEquals(AllFoldersList.SelectedItem, node)) AllFoldersList.SelectedItem = null;
        _syncingSelection = false;
        _ = SelectAsync(node);
    }

    private async Task SelectAsync(SidebarNode node)
    {
        RememberSort();
        // Перешли в другой раздел — прежний поиск там ни к чему: плейлист казался пустым (чат 26.12).
        if (node.Key != _selectedKey && !_keepSearch) ClearSearch();
        _selectedKey = node.Key;
        _source = node.Source;
        SyncViewButtons();
        UpdateSectionTitle();
        RestoreSort();
        await LoadRowsAsync();
        if (_library != null) _ = _library.Run(r => r.SetSetting(SelectionSettingKey, node.Key));
    }

    // ── Импорт и проверка папок ───────────────────────────────────────────────

    private async void OnAddFolder(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("Папка с музыкой"),
            AllowMultiple = true,
        });
        foreach (var folder in folders.Select(f => f.TryGetLocalPath()).OfType<string>())
            await ImportFolderAsync(folder);
    }

    /// <summary>Добавить папку в медиатеку (вызывается и из параметров запуска).</summary>
    public async Task ImportFolderAsync(string folder)
    {
        if (_library == null) return;
        await WaitScanAsync();
        _scanning = true;
        SetBusy(true, L.F("Импорт: {0}…", folder));
        try
        {
            var progress = new Progress<int>(n => StatusText.Text = L.F("Импорт: прочитано файлов — {0}", n.ToString("N0", Ru)));
            var watch = Stopwatch.StartNew();
            AppLog.Info($"Импорт начат: {folder}");
            var result = await _library.Scan(i => i.ImportFolder(folder, progress, _closeScans.Token));
            AppLog.Info($"Импорт: найдено {result.Found}, добавлено {result.Added}, обновлено {result.Updated}, " +
                        $"не прочитано {result.Failed} — {watch.ElapsedMilliseconds} мс");
            await ReloadAsync();
            StartAnalysisIfEnabled();
            if (result.Unavailable) AppLog.Warn($"Папка не открывается: {folder}");
            StatusText.Text = result.Unavailable ? L.F("Папка «{0}» не открывается: нет на диске или нет доступа.", FolderPath.Stored(folder)) :
                L.F("Найдено {0}, добавлено {1}, обновлено {2}", result.Found, result.Added, result.Updated) +
                              (result.Failed > 0 ? L.F(", не прочитано {0}", result.Failed) : "") + ".";
            NoteUnreadableAfterScan(result.Failed);
        }
        catch (Exception ex)
        {
            AppLog.Error("Импорт не удался", ex);
            StatusText.Text = L.F("Импорт не удался: {0}", ex.Message);
        }
        finally
        {
            _scanning = false;
            SetBusy(false);
        }
        await RunPendingScanAsync();
    }

    private void OnRescanAll(object? sender, RoutedEventArgs e) => _ = RescanAsync(null, L.T("кнопка"));

    /// <summary>Проверить папки (все, если <paramref name="folderIds"/> null). Пока идёт проверка, новые запросы копятся.</summary>
    private async Task RescanAsync(IReadOnlyCollection<long>? folderIds, string reason)
    {
        if (_library == null) return;
        if (_scanning)
        {
            if (folderIds == null) _pendingScan = [];
            else if (_pendingScan is not { Count: 0 }) (_pendingScan ??= []).UnionWith(folderIds);
            return;
        }
        _scanning = true;
        var before = StatusText.Text;
        SetBusy(true, L.T("Проверка папок…"));
        try
        {
            var summary = await _library.Scan(i => i.Scan(folderIds, ct: _closeScans.Token));
            AppLog.Info($"Проверка папок ({reason}): {summary.Text}, без изменений {summary.Unchanged} — {summary.ElapsedMs} мс");
            var changed = summary.Added + summary.Updated + summary.Moved + summary.Missing + summary.Restored > 0;
            if (changed || summary.FoldersChanged) await ReloadAsync();
            if (changed) StartAnalysisIfEnabled();
            StatusText.Text = changed || reason == L.T("кнопка")
                ? L.F("Проверка папок: {0}.", summary.Text) : before;
            if (summary.Failed > 0) NoteUnreadableAfterScan(summary.Failed);
        }
        catch (Exception ex)
        {
            AppLog.Error("Проверка папок не удалась", ex);
            StatusText.Text = L.F("Проверка папок не удалась: {0}", ex.Message);
        }
        finally
        {
            _scanning = false;
            SetBusy(false);
        }
        await RunPendingScanAsync();
    }

    private async Task RunPendingScanAsync()
    {
        if (_pendingScan is not { } pending) return;
        _pendingScan = null;
        await RescanAsync(pending.Count == 0 ? null : pending, L.T("очередь"));
    }

    private async Task WaitScanAsync()
    {
        while (_scanning) await Task.Delay(50);
    }

    private void SetBusy(bool busy, string? text = null)
    {
        AddFolderButton.IsEnabled = !busy;
        if (text != null) StatusText.Text = text;
    }

    /// <summary>Демо-медиатека для проверки скорости (только в тестовой медиатеке и только пустой).</summary>
    private async Task FillDemoAsync(int count)
    {
        if (_library == null) return;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DONSKIKH_LIBRARY_NAME")) || _all.Count > 0)
        {
            AppLog.Warn("--fill-demo пропущен: нужна пустая тестовая медиатека (DONSKIKH_LIBRARY_NAME)");
            return;
        }
        var watch = Stopwatch.StartNew();
        await _library.Run(r => DemoLibrary.Fill(r, count));
        AppLog.Info($"Демо-медиатека: {count} треков записано — {watch.ElapsedMilliseconds} мс");
        await ReloadAsync();
    }

    // ── Меню ──────────────────────────────────────────────────────────────────

    /// <summary>Выделенные треки в порядке списка, а не в том, в каком их выделяли.</summary>
    private List<Track> SelectedTracks()
    {
        var rows = TrackGrid.SelectedItems.OfType<TrackRow>().ToList();
        if (rows.Count > 1)
        {
            var chosen = rows.ToHashSet<object>(ReferenceEqualityComparer.Instance);
            rows = DisplayedRows().Where(chosen.Contains).ToList();
        }
        return rows.Select(r => r.Track).DistinctBy(t => t.Id).ToList();
    }

    internal void BuildTrackMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        var tracks = SelectedTracks();
        if (tracks.Count == 0) return;
        var first = tracks[0];

        var playable = tracks.Where(t => !t.IsMissing).ToList();
        var many = tracks.Count > 1;
        // Один трек — дальше играет список с этого места; выделено несколько — только они, в порядке списка (как на Mac).
        if (many) AddItem(menu, L.T("Воспроизвести выбранное"), () => _player?.PlayList(playable, 0), enabled: playable.Count > 0);
        else AddItem(menu, L.T("Воспроизвести"), () => PlayFromList(first), enabled: !first.IsMissing);
        AddItem(menu, L.T("Играть следующим"), () => _player?.PlayNext(playable), enabled: playable.Count > 0);
        AddAfterPlayingItem(menu, playable.Count > 0, into => PlaceAfterPlayingAsync(playable.Select(t => t.Id).ToList(), into));
        AddItem(menu, L.T("В конец очереди"), () => _player?.AddToQueue(playable), enabled: playable.Count > 0);
        menu.Items.Add(new Separator());
        AddItem(menu, many ? L.T("Конвертировать выбранные…") : L.T("Конвертировать…"),
            () => new ConvertWindow(playable, ImportFolderAsync).Show(WindowOwner.Visible(this)), enabled: playable.Count > 0);
        AddItem(menu, many ? L.T("Изменить теги выбранных…") : L.T("Изменить теги…"), () => _ = EditTagsAsync(tracks),
            enabled: tracks.All(t => !t.IsMissing));
        AddItem(menu, L.T("Границы и метки…"), () => _ = EditBoundsAsync(first), enabled: !many && !first.IsMissing);
        AddAutoCuesItem(menu, tracks);
        AddItem(menu, many ? L.T("Проанализировать выбранные заново") : L.T("Проанализировать заново"),
            () => _ = ReanalyzeAsync(tracks), enabled: _analysis != null && playable.Count > 0);
        AddItem(menu, many ? L.T("Рассчитать ReplayGain для выбранных") : L.T("Рассчитать ReplayGain"),
            () => _ = CalculateReplayGainAsync(tracks), enabled: !_loudnessRunning && playable.Count > 0);
        AddQualityItems(menu, tracks); // проверка качества по спектру и окно «Спектр…» (MainWindow.Quality.cs)
        var allFavorite = tracks.All(t => t.IsFavorite);
        AddItem(menu, allFavorite ? L.T("Убрать из избранного") : L.T("Добавить в избранное"),
            () => _ = ChangeAsync(r => r.SetFavorite(tracks.Select(t => t.Id), !allFavorite)));
        var rating = new MenuItem { Header = L.T("Рейтинг") };
        AddRatingItems(rating.Items, tracks);
        menu.Items.Add(rating);
        if (tracks.Count == 1 && _player is { } player)
        {
            var transition = new MenuItem { Header = L.T("Автосведение") };
            var selected = player.TrackMixMode(first.Id);
            var defaultMode = new MenuItem
            {
                Header = L.T("По умолчанию"), ToggleType = MenuItemToggleType.Radio, IsChecked = selected == null,
            };
            defaultMode.Click += (_, _) => player.SetTrackMixMode(first.Id, null);
            transition.Items.Add(defaultMode);
            foreach (var mode in AutomixModes.All)
            {
                var item = new MenuItem
                {
                    Header = L.T(mode.Title()), ToggleType = MenuItemToggleType.Radio, IsChecked = selected == mode,
                };
                item.Click += (_, _) => player.SetTrackMixMode(first.Id, mode);
                transition.Items.Add(item);
            }
            menu.Items.Add(transition);
        }
        AddPlaylistItems(menu, tracks);
        AddListOrderItems(menu, tracks); // папка и плейлист: свой порядок, в начало / в конец, перенести (0.22.0)
        menu.Items.Add(new Separator());
        AddItem(menu, OperatingSystem.IsWindows() ? L.T("Показать в Проводнике") : L.T("Показать в Finder"),
            () => Reveal(first.AudioPath), enabled: !first.IsMissing);
        AddItem(menu, L.T("Копировать путь"), () => _ = Clipboard?.SetTextAsync(string.Join(Environment.NewLine, tracks.Select(t => t.FilePath))));
        menu.Items.Add(new Separator());
        // Три уровня удаления по порядку, как на Mac: из плейлиста → из медиатеки → в Корзину.
        AddRemoveFromPlaylistItem(menu);
        AddItem(menu, L.T("Удалить из медиатеки…"), () => _ = RemoveTracksAsync(tracks));
        AddItem(menu, L.T("Переместить в Корзину…"), () => _ = MoveToTrashAsync(tracks), enabled: playable.Count > 0);
        if (_source is TrackSource.Missing)
            AddItem(menu, L.T("Убрать все ненайденные…"), () => _ = RemoveMissingAsync());
    }

    private void BuildFolderMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (FolderTree.SelectedItem is not SidebarNode node || node.FolderPathOnDisk is not { } path) return;
        if (PickedRootFolders() is { Count: > 1 } picked)
        {
            AddMoveItems(menu);
            menu.Items.Add(new Separator());
            AddItem(menu, L.F("Убрать выбранные папки ({0})…", picked.Count), () => _ = RemoveFoldersAsync(picked));
            return;
        }
        if (node.FolderId is { } folderId)
            AddItem(menu, L.T("Проверить папку"), () => _ = RescanAsync([folderId], L.T("меню")));
        if (node.Source is TrackSource.Folder(var rootId))
            AddItem(menu, L.T("Указать новое место папки…"), () => _ = RelocateFolderAsync(rootId, node.Title));
        AddItem(menu, OperatingSystem.IsWindows() ? L.T("Показать в Проводнике") : L.T("Показать в Finder"), () => Reveal(path, isFolder: true),
            enabled: !node.IsUnavailable);
        AddItem(menu, L.T("Нечитаемые файлы…"), () => _ = ShowUnreadableFilesAsync());
        menu.Items.Add(new Separator());
        if (node.IsRootFolder) AddMoveItems(menu);
        AddPinItem(menu, node);
        if (node.IsRootFolder) AddFolderSortItems(menu);
        menu.Items.Add(new Separator());
        if (node.IsRootFolder && node.FolderId is { } id)
        {
            AddItem(menu, L.T("Убрать из медиатеки…"), () => _ = RemoveFolderAsync(id, node.Title));
            AddRemoveFoldersItems(menu, id);
        }
        else
            AddItem(menu, L.T("Исключить из медиатеки…"), () => _ = ExcludeAsync(path, node.Title));
        if (node.IsRootFolder) _ = AddExclusionsAsync(menu, path);
    }

    private async Task AddExclusionsAsync(ContextMenu menu, string root)
    {
        if (_library == null) return;
        var excluded = FolderPath.Inside(root, await _library.Run(r => r.ExcludedPaths()), p => p);
        if (excluded.Count == 0) return;
        var back = new MenuItem { Header = L.T("Вернуть исключённую папку") };
        foreach (var p in excluded)
        {
            var item = new MenuItem { Header = Path.GetRelativePath(root, p) };
            item.Click += async (_, _) =>
            {
                await _library.Run(r => r.RemoveExclusion(p));
                await RescanAsync(null, L.T("возврат исключения"));
            };
            back.Items.Add(item);
        }
        menu.Items.Add(back);
    }

    private static void AddItem(ItemsControl menu, string header, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private void AddRatingItems(ItemCollection items, IReadOnlyList<Track> tracks)
    {
        for (var stars = 0; stars <= 5; stars++)
        {
            var value = stars;
            var item = new MenuItem
            {
                Header = value == 0 ? L.T("Без рейтинга") : new string('★', value) + new string('☆', 5 - value),
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = tracks.All(t => t.Rating == value),
            };
            item.Click += (_, _) => _ = SetTrackRatingAsync(tracks, value);
            items.Add(item);
        }
    }

    private async Task SetTrackRatingAsync(IReadOnlyList<Track> tracks, int value)
    {
        if (_library == null) return;
        var ids = tracks.Select(t => t.Id).ToArray();
        await _library.Run(r => r.SetRating(ids, value));
        await RefreshTracksAsync(ids);
    }

    private async Task ToggleRowFavoriteAsync(Track track)
    {
        if (_library == null) return;
        await _library.Run(r => r.SetFavorite([track.Id], !track.IsFavorite));
        await RefreshTracksAsync([track.Id]);
    }

    internal async Task ChangeAsync(Action<LibraryRepository> change)
    {
        if (_library == null) return;
        LinkIfSameList(_source, _rows);
        await _library.Run(change);
        await ReloadAsync();
    }

    /// <summary>
    /// Правка плейлистов: сами треки не меняются, и перечитывать их незачем. На медиатеке в 6000 треков полное перечитывание
    /// после каждого переноса — сотни миллисекунд и мусор, сборка которого рвала звук на слабом ноутбуке (отчёт 1d7b35).
    /// </summary>
    internal async Task ChangePlaylistsAsync(Action<LibraryRepository> change)
    {
        if (_library == null) return;
        LinkIfSameList(_source, _rows);
        await LinkClosedPlaylistAsync();
        await _library.Run(change);
        await ReloadAsync(playlistsOnly: true);
    }

    private async Task RemoveTracksAsync(IReadOnlyList<Track> tracks)
    {
        var text = tracks.Count == 1
            ? L.F("Удалить «{0}» из медиатеки?\n\nЗапись будет удалена из медиатеки и плейлистов. Файл на диске останется, при проверке папки трек не вернётся. Вернуть — «Медиатека» → «Убраны вручную…».", tracks[0].Title)
            : L.F("Удалить {0} из медиатеки?\n\nЗаписи будут удалены из медиатеки и плейлистов. Файлы на диске останутся, при проверке папок треки не вернутся. Вернуть — «Медиатека» → «Убраны вручную…».", Plural(tracks.Count, "трек", "трека", "треков"));
        if (!await MessageWindow.Show(this, L.T("Удалить из медиатеки"), text, primary: L.T("Удалить"), secondary: L.T("Отмена"))) return;
        if (!await ProtectedChangeAsync(r => r.RemoveTracks(tracks.Select(t => t.Id)))) return;
        AppLog.Info($"Убрано из медиатеки: {tracks.Count}");
    }

    private async Task RemoveMissingAsync()
    {
        var count = _all.Count(t => t.IsMissing);
        if (!await MessageWindow.Show(this, L.T("Ненайденные файлы"),
                L.F("Убрать из медиатеки {0}, файлов которых нет на диске?\n\nИстория и места в плейлистах этих треков тоже пропадут.", Plural(count, "трек", "трека", "треков")),
                primary: L.T("Убрать"), secondary: L.T("Отмена"))) return;
        await ProtectedChangeAsync(r => r.RemoveMissing());
    }

    private async Task RemoveFolderAsync(long folderId, string name)
    {
        if (!await MessageWindow.Show(this, L.T("Убрать папку"),
                L.F("Убрать папку «{0}» из медиатеки?\n\nФайлы на диске останутся. Избранное, рейтинг и история её треков пропадут.", name),
                primary: L.T("Убрать"), secondary: L.T("Отмена"))) return;
        await WaitScanAsync();
        var removed = 0;
        if (!await ProtectedChangeAsync(r => removed = r.RemoveFolder(folderId))) return;
        AppLog.Info($"Папка убрана из медиатеки: «{name}», треков {removed}");
        StatusText.Text = L.F("Папка «{0}» убрана, треков: {1}.", name, removed);
    }

    /// <summary>Папки медиатеки (корни боковой панели): id, имя, число треков.</summary>
    internal List<(long Id, string Title, int Tracks)> RootFolders() =>
        (FolderTree.ItemsSource as IEnumerable<SidebarNode> ?? [])
            .Where(n => n.IsRootFolder && n.FolderId != null).Select(n => (n.FolderId!.Value, n.Title, n.Count ?? 0)).ToList();

    /// <summary>«Убрать несколько папок…» и «Убрать все папки…» (Mac 1.1.15).</summary>
    private void AddRemoveFoldersItems(ItemsControl menu, long? preselected)
    {
        var roots = RootFolders();
        if (roots.Count < 2) return;
        AddItem(menu, L.T("Убрать несколько папок…"), () => _ = ChooseFoldersToRemoveAsync(preselected));
        AddItem(menu, L.F("Убрать все папки ({0})…", roots.Count), () => _ = RemoveFoldersAsync(roots.Select(r => r.Id).ToList()));
    }

    private async Task ChooseFoldersToRemoveAsync(long? preselected)
    {
        var window = RemoveFoldersWindow.Create(RootFolders(), preselected is { } p ? new HashSet<long> { p } : []);
        if (await window.ShowDialog<IReadOnlyList<long>?>(WindowOwner.Visible(this)) is { Count: > 0 } ids) await RemoveFoldersAsync(ids, confirmed: true);
    }

    internal async Task RemoveFoldersAsync(IReadOnlyList<long> ids, bool confirmed = false)
    {
        var roots = RootFolders().Where(r => ids.Contains(r.Id)).ToList();
        if (roots.Count == 0) return;
        var tracks = roots.Sum(r => r.Tracks);
        var all = roots.Count == RootFolders().Count;
        var size = Plural(tracks, "трек", "трека", "треков");
        if (!confirmed && !await MessageWindow.Show(this, L.T("Убрать папки"),
                all ? L.F("Убрать из медиатеки все папки ({0}, {1})?\n\nФайлы на диске останутся. Избранное, рейтинг и история их треков пропадут. Перед удалением делается резервная копия медиатеки.", roots.Count, size)
                    : L.F("Убрать из медиатеки выбранные папки ({0}, {1})?\n\nФайлы на диске останутся. Избранное, рейтинг и история их треков пропадут. Перед удалением делается резервная копия медиатеки.", roots.Count, size),
                primary: L.T("Убрать"), secondary: L.T("Отмена"))) return;
        StatusText.Text = L.F("Убираю папки: {0}…", roots.Count);
        await WaitScanAsync();
        var removed = 0;
        if (!await ProtectedChangeAsync(r => removed = r.RemoveFolders(roots.Select(x => x.Id).ToList()))) return;
        AppLog.Info($"Папки убраны из медиатеки: {roots.Count}, треков {removed}");
        StatusText.Text = L.F("Убрано папок: {0}, треков: {1}.", roots.Count, removed);
    }

    private async Task ExcludeAsync(string path, string name)
    {
        if (!await MessageWindow.Show(this, L.T("Исключить папку"),
                L.F("Исключить «{0}» из медиатеки?\n\nЕё треки уберутся, а проверка папок не будет их возвращать. Файлы на диске останутся. Вернуть — в меню родительской папки.", name),
                primary: L.T("Исключить"), secondary: L.T("Отмена"))) return;
        await WaitScanAsync();
        var removed = 0;
        if (!await ProtectedChangeAsync(r => removed = r.Exclude(path))) return;
        AppLog.Info($"Исключена папка: {path}, треков {removed}");
        StatusText.Text = L.F("Папка «{0}» исключена, треков убрано: {1}.", name, removed);
    }

    /// <summary>Показать файл или папку в Проводнике (Windows) или Finder (Mac).</summary>
    private static void Reveal(string path, bool isFolder = false)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Путь — отдельным аргументом («/select,» "путь»): кавычка в имени не станет лишними параметрами (аудит 01.12).
                var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false };
                if (!isFolder) info.ArgumentList.Add("/select,");
                info.ArgumentList.Add(path);
                Process.Start(info);
            }
            else if (OperatingSystem.IsMacOS())
                Process.Start("open", isFolder ? [path] : ["-R", path]);
            else
                Process.Start("xdg-open", isFolder ? path : Path.GetDirectoryName(path) ?? path);
        }
        catch (Exception ex)
        {
            AppLog.Error($"Не удалось показать {path}", ex);
        }
    }
}

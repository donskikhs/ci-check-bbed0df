using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Список (0.22.0, как <c>TrackBrowserView</c> на Mac): фильтр по формату, полосы над списком («Поиск только в этом
/// списке — Искать во всей медиатеке», «Не найдено на диске», «Не прочитано»), пустые состояния, полоса прослушки
/// снизу и вид «Отбор». Область списка собирается вокруг таблицы кодом — разметка окна не меняется.
/// </summary>
public partial class MainWindow
{
    private string? _formatFilter;
    private Button? _filterButton;
    private ToggleButton? _selectionToggle;
    private StackPanel? _topBars;
    private Border? _previewHost;
    private ContentControl? _emptyHost;
    private ContentControl? _selectionHost;
    private int _missingDismissed = -1;
    private int _unreadableNotice;

    /// <summary>Фильтр по формату (null — все форматы).</summary>
    internal string? FormatFilterValue
    {
        get => _formatFilter;
        set
        {
            if (_formatFilter == value) return;
            _formatFilter = value;
            UpdateFilterButton();
            ApplyView();
        }
    }

    /// <summary>Полосы над списком и пустое состояние (для проверок).</summary>
    internal IReadOnlyList<Control> TopBars => _topBars?.Children.ToList() ?? [];
    internal Control? EmptyState => _emptyHost?.IsVisible == true ? _emptyHost.Content as Control : null;

    private void SetupListTools()
    {
        // Таблица — в «области списка»: сверху полосы, снизу полоса прослушки, поверх — «Отбор» и пустое состояние.
        if (TrackGrid.Parent is Panel fit && fit.Parent is Panel dock)
        {
            var index = dock.Children.IndexOf(fit);
            dock.Children.RemoveAt(index);
            _topBars = new StackPanel();
            _previewHost = new Border { IsVisible = false };
            DockPanel.SetDock(_topBars, Dock.Top);
            DockPanel.SetDock(_previewHost, Dock.Bottom);
            var area = new DockPanel { Name = "ListArea" };
            area.Children.Add(_topBars);
            area.Children.Add(_previewHost);
            area.Children.Add(fit);
            dock.Children.Insert(index, area);
            _selectionHost = new ContentControl { IsVisible = false };
            _emptyHost = new ContentControl
            {
                IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(24, 40, 24, 24),
            };
            fit.Children.Add(_selectionHost);
            fit.Children.Add(_emptyHost);
        }

        // Фильтр и «Отбор» — рядом с поиском (на Mac — в панели инструментов окна).
        _filterButton = new Button { Classes = { "transport" }, Width = 30, Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0) };
        _filterButton.Content = new PathIcon { Width = 15, Height = 15 };
        _filterButton.Flyout = LiveMenu.Create(BuildFormatMenu);
        _selectionToggle = new ToggleButton
        {
            Classes = { "transport", "mode" }, MinWidth = 30, Padding = new Thickness(7, 0), Margin = new Thickness(2, 0, 0, 0),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { new PathIcon { Data = ListIcons.Selection, Width = 16, Height = 16 }, _selectionLabel },
            },
        };
        // Подпись — чтобы «Отбор» находили без наведения (отзыв 15.12); в узком окне остаётся значок.
        SizeChanged += (_, e) => ShowSelectionLabel(e.NewSize.Width);
        ToolTip.SetTip(_selectionToggle, L.T("Отбор: строки с волной, ↑/↓ — прослушка следующего с того же места, S — в плейлист «Отбор»"));
        _selectionToggle.Click += (_, _) => SetSelectionView(_selectionToggle.IsChecked == true);
        if (SearchScopeButton.Parent is DockPanel search)
        {
            DockPanel.SetDock(_filterButton, Dock.Right);
            DockPanel.SetDock(_selectionToggle, Dock.Right);
            search.Children.Insert(0, _filterButton);
            search.Children.Insert(0, _selectionToggle);
            _searchDock = search;
            ShowSelectionLabel(Width);
        }
        UpdateFilterButton();
        SetupHeaderSort();
        SetupPreviewUi();
        SetupSelectionView();
        SetupQueueTools();
    }

    private readonly TextBlock _selectionLabel = new() { Text = L.T("Отбор"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private const double SelectionLabelMinWidth = 1180;
    private DockPanel? _searchDock;

    /// <summary>Подпись «Отбор» — если окно достаточно широкое; поле поиска при этом не сужается.</summary>
    private void ShowSelectionLabel(double windowWidth)
    {
        var show = windowWidth >= SelectionLabelMinWidth;
        if (_selectionLabel.IsVisible == show && _labelApplied) return;
        _labelApplied = true;
        _selectionLabel.IsVisible = show;
        _selectionLabel.Measure(Size.Infinity);
        if (_searchDock != null) _searchDock.Width = 260 + 64 + (show ? _selectionLabel.DesiredSize.Width + 6 : 0);
    }

    internal ToggleButton? SelectionToggle => _selectionToggle;
    private bool _labelApplied;

    private void UpdateFilterButton()
    {
        if (_filterButton?.Content is not PathIcon icon) return;
        icon.Data = _formatFilter == null ? ListIcons.FilterOutline : ListIcons.Filter;
        icon.Foreground = _formatFilter == null ? Res("TextSecondary") : Res("Accent");
        ToolTip.SetTip(_filterButton, _formatFilter == null ? L.T("Фильтр по формату") : L.F("Фильтр: {0}", _formatFilter));
    }

    private void BuildFormatMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        void Add(string title, string? value)
        {
            var item = new MenuItem { Header = title, ToggleType = MenuItemToggleType.Radio, IsChecked = _formatFilter == value };
            item.Click += (_, _) => FormatFilterValue = value;
            menu.Items.Add(item);
        }
        Add(L.T("Все форматы"), null);
        var formats = FormatFilter.Available(_all).ToList();
        if (_formatFilter != null && !formats.Contains(_formatFilter)) formats.Insert(0, _formatFilter);
        if (formats.Count > 0) menu.Items.Add(new Separator());
        foreach (var f in formats) Add(f, f);
    }

    /// <summary>Кнопка «Искать во всей медиатеке» — при набранном запросе в любом списке, кроме самих «Всех треков».</summary>
    internal static bool OffersSearchEverywhere(TrackSource source, string? query) =>
        source is not (TrackSource.AllTracks or TrackSource.Overview or TrackSource.Albums) && TrackSearch.Tokens(query ?? "").Any();

    /// <summary>«Искать во всей медиатеке»: тот же запрос во «Всех треках», без фильтра формата (как на Mac).</summary>
    internal void SearchEverywhere()
    {
        _formatFilter = null;
        UpdateFilterButton();
        if ((LibraryList.ItemsSource as IEnumerable<SidebarNode>)?.FirstOrDefault(n => n.Key == "all") is { } all)
        {
            _keepSearch = true;
            try { LibraryList.SelectedItem = all; }
            finally { _keepSearch = false; }
        }
        else ApplyView();
    }

    /// <summary>После каждого показа списка: полосы, пустое состояние, подпись «N из M», «Отбор», полоса прослушки.</summary>
    private void UpdateListState()
    {
        if (_topBars == null || _emptyHost == null) return;
        var query = SearchBox?.Text?.Trim() ?? "";
        var trackSource = _source is not (TrackSource.Overview or TrackSource.Albums);
        var everywhere = trackSource && OffersSearchEverywhere(_source, query);
        var filtered = TrackSearch.Tokens(query).Any() || _formatFilter != null;

        _topBars.Children.Clear();
        if (trackSource)
        {
            var missing = _all.Count(t => t.IsMissing);
            if (missing > 0 && missing != _missingDismissed && _source is not TrackSource.Missing)
                _topBars.Children.Add(Bar(ListIcons.Warning, Brushes.Orange,
                    L.F("Не найдено на диске: {0}. Файлы переименованы, перемещены или удалены.", Plural(missing, "трек", "трека", "треков")),
                    () => { _missingDismissed = missing; UpdateListState(); },
                    (L.T("Удалить из медиатеки…"), () => _ = RemoveMissingAsync())));
            if (_unreadableNotice > 0)
                _topBars.Children.Add(Bar(ListIcons.Warning, Brushes.Orange,
                    L.F("Не прочитано файлов: {0}. Они повреждены, недокачаны или к ним нет доступа.", _unreadableNotice),
                    () => { _unreadableNotice = 0; UpdateListState(); },
                    (L.T("Показать"), () => _ = ShowUnreadableFilesAsync())));
            if (everywhere && _rows.Count > 0)
                _topBars.Children.Add(Bar(ListIcons.Search, Res("TextSecondary"),
                    L.F("Поиск только в этом списке: {0}", _visible.Select(r => r.Track.Id).Distinct().Count()), null,
                    (L.T("Искать во всей медиатеке"), SearchEverywhere)));
        }

        Control? empty = null;
        if (trackSource && ReloadCount > 0)
        {
            if (_rows.Count == 0 && EmptySubfolders().Count > 0) { } // разделы пустых подпапок видны — в них бросают
            else if (_rows.Count == 0) empty = everywhere ? NotFoundHere(query) : EmptySource(_source);
            else if (_visible.Count == 0 && filtered)
            {
                if (!TrackSearch.Tokens(query).Any())
                    empty = EmptyView(ListIcons.FilterOutline,
                        _formatFilter != null ? L.F("Нет треков в формате {0}", _formatFilter) : L.T("Нет треков"),
                        L.T("В этом списке нет треков, подходящих под фильтр."), (L.T("Показать все"), () => FormatFilterValue = null));
                else empty = everywhere ? NotFoundHere(query)
                    : EmptyView(ListIcons.Search, L.F("Нет результатов для «{0}»", query), L.T("Проверьте написание или попробуйте новый поиск."));
            }
        }
        _emptyHost.Content = empty;
        _emptyHost.IsVisible = empty != null;

        if (trackSource && _rows.Count > 0)
        {
            var sort = HeaderSort.Describe(CurrentHeaderSort(), ColumnTitle);
            if (filtered)
            {
                var all = _rows.Select(r => r.Track.Id).Distinct().Count();
                var shown = _visible.Select(r => r.Track.Id).Distinct().Count();
                CountText.Text = L.F("{0} из {1}", shown.ToString("N0", L.Culture), Plural(all, "трека", "треков", "треков"));
            }
            if (sort != null && !string.IsNullOrEmpty(CountText.Text)) CountText.Text += " · " + sort;
        }
        UpdateSelectionView();
        UpdatePreviewBar();
    }

    private Control NotFoundHere(string query) =>
        EmptyView(ListIcons.Search, L.F("Здесь не найдено «{0}»", query), null, (L.T("Искать во всей медиатеке"), SearchEverywhere));

    /// <summary>Пустое состояние, своё для каждого источника (как <c>EmptySourceView</c> на Mac).</summary>
    private Control EmptySource(TrackSource source) => source switch
    {
        TrackSource.AllTracks or TrackSource.RecentlyAdded => EmptyView(IconRes("IconAll"), L.T("Медиатека пуста"),
            L.T("Добавьте папку с музыкой или отдельные файлы. Можно просто перетащить их сюда из Проводника."),
            (L.T("Добавить папку…"), () => OnAddFolder(null, new Avalonia.Interactivity.RoutedEventArgs())),
            (L.T("Добавить файлы…"), () => _ = AddFilesAsync())),
        TrackSource.Favorites => EmptyView(IconRes("IconHeart"), L.T("Нет избранных треков"),
            L.T("Отметьте треки командой «Добавить в избранное» в контекстном меню.")),
        TrackSource.RecentlyPlayed or TrackSource.History => EmptyView(IconRes("IconHistory"), L.T("История пуста"),
            L.T("Здесь появятся треки после их воспроизведения.")),
        TrackSource.Playlist(var id) when _playlists.FirstOrDefault(p => p.Id == id) is { IsSmart: true } => EmptyView(IconRes("IconSmart"),
            L.T("Нет подходящих треков"), L.T("Под правила этого умного плейлиста пока ничего не подходит.")),
        TrackSource.Playlist => EmptyView(IconRes("IconPlaylist"), L.T("Плейлист пуст"),
            L.T("Перетащите треки на название плейлиста в боковой панели или выберите «Добавить в плейлист» в контекстном меню.")),
        TrackSource.Folder or TrackSource.Subfolder => EmptyView(IconRes("IconFolder"), L.T("Нет треков"),
            L.T("В этой папке не найдено поддерживаемых аудиофайлов.")),
        TrackSource.Duplicates => EmptyView(IconRes("IconDuplicates"), L.T("Дубликатов нет"),
            L.T("Дубликаты — треки одного исполнителя с одинаковым названием и длительностью. Ремиксы и эдиты с другим названием или длиной сюда не попадают.")),
        TrackSource.Missing => EmptyView(IconRes("IconMissing"), L.T("Все файлы на месте"), L.T("Треков без файлов на диске нет.")),
        _ => EmptyView(IconRes("IconNote"), L.T("Нет треков"), null),
    };

    private Geometry? IconRes(string key) => this.FindResource(key) as Geometry;

    private Control EmptyView(object? icon, string title, string? description, params (string Title, Action Action)[] actions)
    {
        var panel = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 460 };
        panel.Children.Add(new PathIcon
        {
            Data = icon as Geometry, Width = 38, Height = 38, Foreground = Res("TextSecondary"), Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = title, FontSize = 17, FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center,
        });
        if (description != null)
            panel.Children.Add(new TextBlock
            {
                Text = description, Foreground = Res("TextSecondary"), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        if (actions.Length > 0)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            for (var i = 0; i < actions.Length; i++)
            {
                var (text, action) = actions[i];
                var button = new Button { Content = text, Padding = new Thickness(12, 4) };
                if (i == 0 && actions.Length > 1) button.Classes.Add("accent");
                button.Click += (_, _) => action();
                row.Children.Add(button);
            }
            panel.Children.Add(row);
        }
        return panel;
    }

    /// <summary>Полоса над списком: значок, текст, кнопки справа и ✕ (если её можно скрыть).</summary>
    private Border Bar(Geometry icon, IBrush? iconBrush, string text, Action? close, params (string Title, Action Action)[] actions)
    {
        var dock = new DockPanel { LastChildFill = true };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (title, action) in actions)
        {
            var button = new Button { Content = title, FontSize = 12, Padding = new Thickness(8, 2), VerticalAlignment = VerticalAlignment.Center };
            button.Click += (_, _) => action();
            right.Children.Add(button);
        }
        if (close != null)
        {
            var x = new Button { Classes = { "transport" }, Padding = new Thickness(4), Content = new PathIcon { Data = ListIcons.Close, Width = 10, Height = 10 } };
            ToolTip.SetTip(x, L.T("Скрыть"));
            x.Click += (_, _) => close();
            right.Children.Add(x);
        }
        DockPanel.SetDock(right, Dock.Right);
        var iconView = new PathIcon { Data = icon, Width = 14, Height = 14, Foreground = iconBrush, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(iconView, Dock.Left);
        dock.Children.Add(right);
        dock.Children.Add(iconView);
        dock.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Res("TextSecondary") });
        return new Border
        {
            Child = dock, Padding = new Thickness(14, 5, 10, 5), Background = Res("Surface"),
            BorderBrush = Res("SurfaceHigh"), BorderThickness = new Thickness(0, 0, 0, 1),
        };
    }

    // «Добавить файлы…» — общий AddFilesAsync (MainWindow.MenuBar.cs, Ctrl+O).

    // ── Нечитаемые файлы ──────────────────────────────────────────────────────

    /// <summary>Проверка или импорт не прочитали часть файлов — полоса «Не прочитано… Показать».</summary>
    private void NoteUnreadableAfterScan(int failed)
    {
        _unreadableNotice = failed;
        UpdateListState();
    }

    /// <summary>Окно «Нечитаемые файлы» (как <c>UnreadableFilesSheet</c> на Mac).</summary>
    internal async Task ShowUnreadableFilesAsync()
    {
        if (_library == null) return;
        var files = await _library.Run(r => { r.ForgetVanishedUnreadable(); return r.UnreadableFiles(); });
        // И те, что в медиатеку попали, а звука в них не нашлось.
        var known = files.Select(f => f.Path).ToHashSet(FolderPath.Comparer);
        files = [.. files, .. _all.Where(t => t.IsUnreadable && !known.Contains(t.FilePath))
            .Select(t => new Core.Database.LibraryRepository.UnreadableFile(t.FilePath, t.AnalysisError!, false, t.AnalysisFailedAt ?? 0))];
        _unreadableNotice = 0;
        UpdateListState();
        await UnreadableFilesWindow.Create(files, path => Reveal(path)).ShowDialog(WindowOwner.Visible(this));
    }
}

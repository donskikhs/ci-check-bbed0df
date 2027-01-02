using Donskikh.Core;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using ToggleButton = Avalonia.Controls.Primitives.ToggleButton;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Что показывает панель списка: очередь (<see cref="Source"/> = null) или раздел медиатеки, папку, плейлист.</summary>
public sealed record PanelSource(TrackSource? Source, string Title, string? Group)
{
    public static readonly PanelSource Queue = new(null, L.T("Текущая очередь"), null);
    public bool IsQueue => Source == null;
    public long? PlaylistId => Source is TrackSource.Playlist(var id) ? id : null;
}

/// <summary>Строка панели списка.</summary>
public sealed class PanelRow : INotifyPropertyChanged
{
    private bool _isCurrent;

    /// <summary>Плейлист записи: открытый или его подпапка.</summary>
    public long? PlaylistId { get; init; }

    public PanelRow(int number, Track track, int? queueIndex, long? entryId)
    {
        Number = number;
        Track = track;
        QueueIndex = queueIndex;
        EntryId = entryId;
        BpmText = track.MixBpm is > 0 and var bpm ? Math.Round(bpm).ToString(CultureInfo.InvariantCulture) : "";
    }

    public int Number { get; }
    public Track Track { get; }
    /// <summary>Место в очереди (только для очереди).</summary>
    public int? QueueIndex { get; }
    /// <summary>Запись плейлиста (для «Убрать из плейлиста»).</summary>
    public long? EntryId { get; }
    public string BpmText { get; }

    /// <summary>Этот трек сейчас играет — строка подсвечена.</summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Панель списка среднего плеера (как <c>PlaylistPanel</c> на Mac) вместо текстового «ДАЛЕЕ»:
/// ‹ выбор списка › (очередь, разделы медиатеки, папки, плейлисты), «+» — новый плейлист, «…» — действия с плейлистом;
/// поиск «Поиск в списке (Ctrl+F)», Esc — очистить; сводка «N треков · время»; строка «Сейчас играет»;
/// живые строки (номер, название и исполнитель, BPM, тональность, время, подсветка играющего).
/// Двойной щелчок и Enter — играть, Delete — убрать из очереди или плейлиста, правый щелчок — меню.
/// </summary>
public sealed partial class CompactPlaylistPanel : DockPanel
{
    private const int DebounceRows = 5000;
    private readonly MainWindow _main;
    private readonly PlayerController _player;
    private readonly Window _owner;
    private readonly ComboBox _picker = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 420, ItemTemplate = PickerTemplate };
    private readonly Button _prev, _next, _add, _more;
    private readonly TextBox _search = new()
    {
        FontSize = 12, Height = 26, MinHeight = 26, Padding = new Thickness(4, 3), VerticalContentAlignment = VerticalAlignment.Center,
        BorderThickness = new Thickness(0), Background = Brushes.Transparent,
    };
    private readonly Button _clearSearch, _searchButton;
    private readonly Border _searchBox;
    private readonly Grid _quick = new() { ColumnSpacing = 4, Height = 26 };
    private List<long> _quickShown = [];
    private List<(long, string)> _quickFaces = [];
    private readonly TextBlock _summary = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock _nowPlaying = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly PathIcon _nowIcon = CompactIcons.Icon(CompactIcons.Speaker, 11);
    private readonly DockPanel _nowRow = new() { LastChildFill = true, Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent };
    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent };
    private readonly TextBlock _empty = new() { FontSize = 12, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16), IsVisible = false };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    private PanelSource _current = PanelSource.Queue;
    private List<PanelSource> _options = [PanelSource.Queue];
    private List<PanelRow> _rows = [];
    private List<PanelRow> _visible = [];
    private (IReadOnlyList<Track> Tracks, int Playlists)? _rowsFor;
    private IReadOnlyList<Playlist>? _optionsFor;
    private long _queueSignature;
    private long? _currentId;
    private TrackSource? _playingSource;
    /// <summary>Очередь, какой её сделал щелчок в панели: другая очередь (сыграли из главного окна) — уже не этот список.</summary>
    private long _playingSignature;
    private int _loadTicket;
    private bool _updatingPicker;

    public CompactPlaylistPanel(MainWindow main, PlayerController player, Window owner)
    {
        _main = main;
        _player = player;
        _owner = owner;
        _summary.Foreground = _empty.Foreground = CompactIcons.Secondary;
        LastChildFill = true;

        _prev = CompactIcons.Button(CompactIcons.ChevronLeft, L.T("Предыдущий список"), () => Step(-1));
        _next = CompactIcons.Button(CompactIcons.ChevronRight, L.T("Следующий список"), () => Step(1));
        _add = CompactIcons.Button(CompactIcons.Plus, L.T("Новый плейлист"), () => _ = CreatePlaylistAsync());
        _more = CompactIcons.Button(CompactIcons.Ellipsis, L.T("Действия с плейлистом"), () => { });
        _more.Flyout = LiveMenu.Create(BuildPlaylistMenu);
        ToolTip.SetTip(_picker, L.T("Какой список показать"));
        _picker.SelectionChanged += (_, _) =>
        {
            if (_updatingPicker || _picker.SelectedItem is not ComboBoxItem { Tag: PanelSource source }) return;
            Select(source);
        };

        var pickerRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_prev, Dock.Left);
        pickerRow.Children.Add(_prev);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { _next, _add, _more } };
        DockPanel.SetDock(right, Dock.Right);
        pickerRow.Children.Add(right);
        _picker.Margin = new Thickness(4, 0);
        pickerRow.Children.Add(_picker);

        _search.PlaceholderText = L.T("Поиск в списке (Ctrl+F)");
        _search.TextChanged += (_, _) => OnSearchChanged();
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { _search.Text = ""; ApplyFilter(); _list.Focus(); _searchOpen = false; UpdateSearchMode(); e.Handled = true; }
            else if (e.Key == Key.Down && _visible.Count > 0) { _list.SelectedIndex = 0; _list.Focus(); e.Handled = true; }
            else if (e.Key == Key.Enter && _visible.Count > 0) { Play(_visible[0]); e.Handled = true; }
        };
        _noteTimer.Tick += (_, _) => HideNote();
        DetachedFromVisualTree += (_, _) => _noteTimer.Stop();
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplyFilter(); };
        _clearSearch = CompactIcons.Button(CompactIcons.Clear, L.T("Очистить поиск"), () => { _search.Text = ""; ApplyFilter(); }, 12);
        _clearSearch.IsVisible = false;
        var searchInner = new DockPanel { LastChildFill = true };
        var glass = CompactIcons.Icon(CompactIcons.Search, 12);
        glass.Foreground = CompactIcons.Secondary;
        glass.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(glass, Dock.Left);
        DockPanel.SetDock(_clearSearch, Dock.Right);
        searchInner.Children.Add(glass);
        searchInner.Children.Add(_clearSearch);
        searchInner.Children.Add(_search);
        _searchBox = new Border
        {
            CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Colors.White, 0.06), Child = searchInner,
        };
        // Просьба тестера 15.12: поиск меньше, частые плейлисты — под рукой. Поиск — значок, рядом кнопки плейлистов на всю ширину;
        // щелчок по значку (или Ctrl+F) разворачивает поле поверх кнопок, пустое поле без курсора сворачивается само.
        _searchButton = CompactIcons.Button(CompactIcons.Search, L.T("Поиск в списке (Ctrl+F)"), FocusSearch, 13);
        _searchButton.Height = 26;
        _searchButton.Margin = new Thickness(0, 0, 4, 0);
        _search.LostFocus += (_, _) => Dispatcher.UIThread.Post(UpdateSearchMode);
        var searchRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_searchButton, Dock.Left);
        searchRow.Children.Add(_searchButton);
        searchRow.Children.Add(new Panel { Children = { _quick, _searchBox } });
        _quick.SizeChanged += (_, e) => { if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 1) RebuildQuick(); };

        _nowIcon.Margin = new Thickness(0, 0, 4, 0);
        DockPanel.SetDock(_nowIcon, Dock.Left);
        _nowRow.Children.Add(_nowIcon);
        _nowRow.Children.Add(_nowPlaying);
        _nowRow.PointerPressed += (_, e) =>
        {
            // «Играет: …» — показать очередь (то, что сейчас играет).
            if (!IsPlayingSource(_current)) { Select(_options.FirstOrDefault(o => !o.IsQueue && IsPlayingSource(o)) ?? PanelSource.Queue); e.Handled = true; }
        };

        // «Сейчас играет» слева, «N треков · время» справа — одной строкой.
        var infoRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_summary, Dock.Right);
        infoRow.Children.Add(_summary);
        infoRow.Children.Add(_nowRow);
        AnalysisStrip = new AnalysisStrip(_main, () => ShowNote(MainWindow.AnalysisOffText));
        var header = new StackPanel
        {
            Spacing = 6, Margin = new Thickness(12, 8, 12, 6),
            Children = { pickerRow, searchRow, infoRow, AnalysisStrip },
        };
        DockPanel.SetDock(header, Dock.Top);
        Children.Add(header);
        var divider = new Border { Height = 1, Background = new SolidColorBrush(Colors.White, 0.08) };
        DockPanel.SetDock(divider, Dock.Top);
        Children.Add(divider);

        _list.ItemTemplate = new FuncDataTemplate<PanelRow>((_, _) => RowTemplate(), supportsRecycling: true);
        // Строки плотные, как на Mac (~40 точек), без лишних полей контейнера.
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(ListBoxItem.PaddingProperty, new Thickness(6, 1)),
                new Setter(ListBoxItem.MinHeightProperty, 0.0),
            },
        });
        // Выделение — нейтральная подложка: заливкой цвета схемы оно сливалось с играющей строкой (тестер 27.12, чёрно-оранжевая).
        foreach (var state in new[] { "", ":pointerover", ":pressed", ":focus" })
            _list.Styles.Add(new Style(x =>
            {
                var item = x.OfType<ListBoxItem>().Class(":selected");
                return (state.Length > 0 ? item.Class(state) : item).Template().OfType<ContentPresenter>();
            })
            {
                Setters = { new Setter(ContentPresenter.BackgroundProperty, SelectedBackground), new Setter(ContentPresenter.CornerRadiusProperty, new CornerRadius(6)) },
            });
        _list.DoubleTapped += (_, e) =>
        {
            if (RowFrom(e.Source) is { } row) { Play(row); e.Handled = true; }
        };
        // До списка: Enter он забирает себе (выделяет строку), и трек не играл (отчёт 6ec836).
        _list.AddHandler(KeyDownEvent, OnListKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _list.ContextMenu = new ContextMenu();
        _list.ContextMenu.Opening += (_, _) => BuildRowMenu(_list.ContextMenu);
        Children.Add(new Panel { Children = { _list, _empty, _dropLine } });
        SetupRowDrag();

        RebuildOptions(force: true);
        Refresh();
    }

    private readonly Style _noArtist = new(x => x.OfType<TextBlock>().Class("rowArtist")) { Setters = { new Setter(IsVisibleProperty, false) } };

    /// <summary>Строка исполнителя под названием (можно скрыть — больше треков на экране).</summary>
    internal void ShowArtist(bool on)
    {
        var hidden = _list.Styles.Contains(_noArtist);
        if (on && hidden) _list.Styles.Remove(_noArtist);
        else if (!on && !hidden) _list.Styles.Add(_noArtist);
    }

    // ── Для окна и тестов ─────────────────────────────────────────────────────

    internal PanelSource Current => _current;
    internal IReadOnlyList<PanelSource> Options => _options;
    internal IReadOnlyList<PanelRow> VisibleRows => _visible;
    internal string SummaryText => _summary.Text ?? "";
    internal string NowPlayingText => _nowPlaying.Text ?? "";
    internal TextBox SearchBox => _search;
    internal ListBox List => _list;
    internal ComboBox Picker => _picker;
    internal AnalysisStrip AnalysisStrip { get; }
    /// <summary>Идёт загрузка строк раздела медиатеки (для тестов).</summary>
    internal bool IsLoading { get; private set; }

    /// <summary>Ctrl+F: курсор в поиск.</summary>
    public void FocusSearch()
    {
        _searchOpen = true;
        UpdateSearchMode();
        _search.Focus();
        _search.SelectAll();
    }

    private bool _searchOpen;

    /// <summary>Развёрнут ли поиск: открыт щелчком и в нём курсор, в нём есть текст — или кнопок плейлистов нет вовсе.</summary>
    private void UpdateSearchMode()
    {
        if (_searchOpen && !_search.IsFocused && string.IsNullOrEmpty(_search.Text) && _searchBox.IsVisible) _searchOpen = false;
        var open = _searchOpen || !string.IsNullOrEmpty(_search.Text) || _quickShown.Count == 0;
        _searchBox.IsVisible = open;
        _searchButton.IsVisible = !open;
        _quick.Opacity = open ? 0 : 1;
        _quick.IsHitTestVisible = !open;
    }

    internal Button SearchButton => _searchButton;
    internal bool SearchIsOpen => _searchBox.IsVisible;
    /// <summary>Кнопки быстрых плейлистов слева направо (для проверок).</summary>
    internal IReadOnlyList<ToggleButton> QuickButtons => _quick.Children.OfType<ToggleButton>().ToList();

    /// <summary>Ширина, меньше которой кнопка плейлиста нечитаема: сколько их помещается — столько и показано, без прокрутки.</summary>
    private const double QuickMinWidth = 66;
    private const int QuickMax = 8;

    /// <summary>
    /// Быстрые плейлисты: сколько помещается по ширине окна. Выбираются недавние (открытые в этой панели), остальное место — по
    /// порядку боковой панели; стоят всегда в порядке боковой панели, чтобы кнопки не прыгали под мышью.
    /// </summary>
    private void RebuildQuick()
    {
        var playlists = _main.PlaylistsForPanel.Where(p => _options.Any(o => o.PlaylistId == p.Id)).ToList();
        var fit = Math.Clamp((int)((_quick.Bounds.Width + _quick.ColumnSpacing) / (QuickMinWidth + _quick.ColumnSpacing)), 1, QuickMax);
        var recent = _main.CompactPrefs.RecentPlaylists.Where(id => playlists.Any(p => p.Id == id));
        var chosen = recent.Concat(playlists.Select(p => p.Id)).Distinct().Take(fit).ToHashSet();
        if (_current.PlaylistId is { } now && !chosen.Contains(now) && playlists.Any(p => p.Id == now) && chosen.Count > 0)
        {
            chosen.Remove(recent.Concat(playlists.Select(p => p.Id)).Distinct().Take(fit).Last());
            chosen.Add(now);
        }
        var shown = playlists.Where(p => chosen.Contains(p.Id)).ToList();
        _quickShown = shown.Select(p => p.Id).ToList();
        // Те же плейлисты — кнопки остаются: пересборка при каждом перечитывании медиатеки закрывала открытое меню.
        var faces = shown.Select(p => (p.Id, p.Name)).ToList();
        if (faces.SequenceEqual(_quickFaces)) { MarkQuick(); UpdateSearchMode(); return; }
        _quickFaces = faces;
        _quick.Children.Clear();
        _quick.ColumnDefinitions.Clear();
        foreach (var p in shown)
        {
            var button = new ToggleButton
            {
                Content = PlayingTitle(p.Name, 11),
                Height = 26, MinHeight = 26, Padding = new Thickness(6, 0), CornerRadius = new CornerRadius(6), Tag = p.Id,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                IsChecked = _current.PlaylistId == p.Id,
            };
            ToolTip.SetTip(button, p.Name);
            button.Click += (_, _) =>
            {
                if (_options.FirstOrDefault(o => o.PlaylistId == p.Id) is { } option) Select(option);
                MarkQuick(); // щелчок по уже открытому не снимает отметку
            };
            // Своё меню, а не меню окна (отчёт 6fa090); перетащить на соседнюю кнопку — переставить.
            button.ContextMenu = new ContextMenu();
            button.ContextMenu.Opening += (_, _) => BuildPlaylistItems(button.ContextMenu, p.Id);
            SetupQuickDrag(button, p.Id);
            SetupQuickTrackDrop(button, p.Id);
            Grid.SetColumn(button, _quick.ColumnDefinitions.Count);
            _quick.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            _quick.Children.Add(button);
        }
        MarkPlaying(_markedPlaying, force: true);
        UpdateSearchMode();
    }

    private void MarkQuick()
    {
        foreach (var b in _quick.Children.OfType<ToggleButton>())
        {
            b.IsChecked = b.Tag is long id && id == _current.PlaylistId;
            if (b.Content is DockPanel title) SetPlays(title, b.Tag is long playing && playing == _markedPlaying, onAccent: b.IsChecked == true);
        }
    }

    private long? _markedPlaying;

    /// <summary>Плейлист, помеченный играющим (для проверок).</summary>
    internal long? MarkedPlaylist => _markedPlaying;

    /// <summary>Динамик у плейлиста, из которого играет трек, — на кнопке и в выборе списка (просьба тестера 27.12).</summary>
    private void MarkPlaying(long? playlist, bool force = false)
    {
        if (!force && _markedPlaying == playlist) return;
        _markedPlaying = playlist;
        MarkQuick();
        foreach (var item in _picker.Items.OfType<ComboBoxItem>())
            if (item is { Tag: PanelSource { PlaylistId: { } id } source })
            {
                var face = new PickerFace(source.Title, id == playlist);
                if (Equals(item.Content, face)) continue;
                item.Content = face;
                if (!ReferenceEquals(_picker.SelectedItem, item)) continue;
                // Закрытое поле запоминает содержимое в миг выбора: выбрать заново, иначе динамик в нём устареет.
                var updating = _updatingPicker;
                _updatingPicker = true;
                _picker.SelectedItem = null;
                _picker.SelectedItem = item;
                _updatingPicker = updating;
            }
    }

    /// <summary>Название в выборе списка: данные, а не готовый элемент — его закрытое поле рисовало бы снимком.</summary>
    internal sealed record PickerFace(string Title, bool Plays)
    {
        public override string ToString() => Title; // чтение с экрана и выбор набором букв
    }

    private static readonly IDataTemplate PickerTemplate = new FuncDataTemplate<PickerFace>((face, _) =>
    {
        if (face == null) return new TextBlock();
        var title = PlayingTitle(face.Title, 13);
        SetPlays(title, face.Plays);
        return title;
    });

    /// <summary>Играющий плейлист — динамик и цвет (просьба тестера 28.12).</summary>
    private static void SetPlays(DockPanel title, bool plays, bool onAccent = false)
    {
        if (title.Children is not [PathIcon icon, TextBlock text]) return;
        icon.IsVisible = plays;
        text.FontWeight = plays ? FontWeight.SemiBold : FontWeight.Normal;
        // На кнопке открытого плейлиста подложка того же цвета — там цвет даёт сама кнопка.
        if (plays && !onAccent) icon.Foreground = text.Foreground = CompactIcons.Accent;
        else { icon.ClearValue(PathIcon.ForegroundProperty); text.ClearValue(TextBlock.ForegroundProperty); }
    }

    private static DockPanel PlayingTitle(string title, double size)
    {
        var icon = CompactIcons.Icon(CompactIcons.Speaker, size - 2);
        icon.Margin = new Thickness(0, 0, 4, 0);
        DockPanel.SetDock(icon, Dock.Left);
        var text = new TextBlock { Text = title, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        return new DockPanel { LastChildFill = true, Children = { icon, text } };
    }

    /// <summary>Поиск применить сразу (без задержки для больших списков).</summary>
    internal void ApplySearchNow(string text)
    {
        _search.Text = text;
        _searchTimer.Stop();
        ApplyFilter();
    }

    /// <summary>‹ › — соседний список.</summary>
    public void Step(int step)
    {
        var index = _options.FindIndex(o => o == _current);
        var next = index + step;
        if (index < 0 || next < 0 || next >= _options.Count) return;
        Select(_options[next]);
    }

    public void Select(PanelSource source)
    {
        if (source == _current && _rows.Count > 0) return;
        if (source != _current && !string.IsNullOrEmpty(_search.Text)) _search.Text = ""; // запрос прежнего списка
        _current = source;
        _rowsFor = null;
        _queueSignature = -1;
        SyncPicker();
        if (source.PlaylistId is { } id)
        {
            if (_main.CompactPrefs.RecentPlaylists.FirstOrDefault() != id) _main.CompactPrefs = _main.CompactPrefs.WithRecent(id);
            if (!_quickShown.Contains(id)) RebuildQuick();
        }
        MarkQuick();
        Reload();
    }

    private string _summaryText = "";
    private readonly DispatcherTimer _noteTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    /// <summary>Сообщение на 5 секунд вместо сводки: что стало с брошенными файлами (строки состояния в среднем плеере нет).</summary>
    internal void ShowNote(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _noteTimer.Stop();
        _summary.Text = text;
        _summary.MaxWidth = Math.Max(120, Bounds.Width - 24);
        _summary.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(_summary, text);
        _nowRow.IsVisible = false;
        _noteTimer.Start();
    }

    private void HideNote()
    {
        _noteTimer.Stop();
        _summary.Text = _summaryText;
        _summary.MaxWidth = double.PositiveInfinity;
        ToolTip.SetTip(_summary, null);
        _nowRow.IsVisible = true;
    }

    // ── Обновление ────────────────────────────────────────────────────────────

    /// <summary>Плеер изменился (трек, очередь, медиатека перечитана) — обновить то, что поменялось.</summary>
    public void Refresh()
    {
        RebuildOptions();
        if (_current.IsQueue)
        {
            if (QueueSignature() != _queueSignature) Reload();
        }
        else if (_rowsFor != _main.ListsVersion) Reload();
        UpdateCurrent();
    }

    private long QueueSignature()
    {
        var tracks = _player.QueueTracks;
        long hash = tracks.Count;
        foreach (var t in tracks) hash = unchecked(hash * 31 + t.Id);
        return hash;
    }

    private void Reload()
    {
        var ticket = ++_loadTicket;
        if (_current.IsQueue)
        {
            _queueSignature = QueueSignature();
            var tracks = _player.QueueTracks;
            _rows = tracks.Select((t, i) => new PanelRow(i + 1, t, i, null)).ToList();
            IsLoading = false;
            ApplyFilter(scrollToCurrent: true);
            return;
        }
        var source = _current.Source!;
        _rowsFor = _main.ListsVersion;
        IsLoading = true;
        _ = LoadAsync();

        async Task LoadAsync()
        {
            IReadOnlyList<TrackRow> rows;
            try { rows = await _main.RowsForPanelAsync(source); }
            catch (Exception ex)
            {
                AppLog.Warn($"Список среднего плеера не прочитан: {ex.Message}");
                rows = [];
            }
            if (ticket != _loadTicket) return;
            if (source is TrackSource.Playlist) _main.FollowPanelOrder(source, rows);
            _rows = rows.Select((r, i) => new PanelRow(i + 1, r.Track, null, r.EntryId) { PlaylistId = r.PlaylistId }).ToList();
            IsLoading = false;
            ApplyFilter(scrollToCurrent: true);
        }
    }

    private void RebuildOptions(bool force = false)
    {
        var playlists = _main.PlaylistsForPanel;
        if (!force && ReferenceEquals(playlists, _optionsFor)) return;
        _optionsFor = playlists;
        var library = L.T("Медиатека");
        var options = new List<PanelSource>
        {
            PanelSource.Queue,
            new(new TrackSource.AllTracks(), L.T("Все треки"), library),
            new(new TrackSource.Favorites(), L.T("Избранное"), library),
            new(new TrackSource.RecentlyAdded(), L.T("Недавно добавленные"), library),
            new(new TrackSource.RecentlyPlayed(), L.T("Недавно воспроизведённые"), library),
        };
        var folders = L.T("Папки");
        options.AddRange(_main.RootFolders().Select(f => new PanelSource(new TrackSource.Folder(f.Id), f.Title, folders)));
        var group = L.T("Плейлисты");
        options.AddRange(playlists.Select(p => new PanelSource(new TrackSource.Playlist(p.Id), p.Name, group)));
        _options = options;
        // Открытый плейлист удалён — назад к очереди (как на Mac).
        if (_options.FirstOrDefault(o => o.Source == _current.Source) is { } same) _current = same;
        else { _current = PanelSource.Queue; _rowsFor = null; _queueSignature = -1; Reload(); }

        _updatingPicker = true;
        _picker.Items.Clear();
        string? lastGroup = null;
        foreach (var option in _options)
        {
            if (option.Group != null && option.Group != lastGroup)
                _picker.Items.Add(new ComboBoxItem
                {
                    Content = option.Group.ToUpper(CultureInfo.CurrentCulture), IsEnabled = false, FontSize = 10, FontWeight = FontWeight.SemiBold,
                });
            lastGroup = option.Group;
            _picker.Items.Add(new ComboBoxItem { Content = new PickerFace(option.Title, false), ContentTemplate = PickerTemplate, Tag = option, Padding = new Thickness(option.Group == null ? 8 : 16, 4, 8, 4) });
        }
        _updatingPicker = false;
        SyncPicker();
        MarkPlaying(_markedPlaying, force: true);
        RebuildQuick();
    }

    private void SyncPicker()
    {
        _updatingPicker = true;
        _picker.SelectedItem = _picker.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is PanelSource s && s == _current);
        _updatingPicker = false;
        var index = _options.FindIndex(o => o == _current);
        _prev.IsEnabled = index > 0;
        _next.IsEnabled = index >= 0 && index + 1 < _options.Count;
        _more.IsVisible = _current.PlaylistId != null;
    }

    private void OnSearchChanged()
    {
        _clearSearch.IsVisible = !string.IsNullOrEmpty(_search.Text);
        UpdateSearchMode();
        if (_rows.Count >= DebounceRows) { _searchTimer.Stop(); _searchTimer.Start(); }
        else ApplyFilter();
    }

    private void ApplyFilter(bool scrollToCurrent = false)
    {
        var words = TrackSearch.Tokens(_search.Text ?? "");
        _visible = words.Length == 0 ? _rows : _rows.Where(r => TrackSearch.Matches(r.Track, words, SearchScope.All)
                                                               || words.All(w => TrackSearch.Fold(r.Track.DisplayArtist).Contains(w, StringComparison.Ordinal)
                                                                                 || TrackSearch.Fold(r.Track.DisplayTitle).Contains(w, StringComparison.Ordinal))).ToList();
        var keep = KeepSelection();
        _list.ItemsSource = _visible;
        var seconds = _visible.Sum(r => Math.Max(0, r.Track.Duration));
        _summaryText = $"{MainWindow.Plural(_visible.Count, "трек", "трека", "треков")} · {MainWindow.Format(TimeSpan.FromSeconds(seconds))}";
        if (!_noteTimer.IsEnabled) _summary.Text = _summaryText;
        _empty.IsVisible = !IsLoading && _visible.Count == 0;
        _empty.Text = words.Length > 0 ? L.T("Ничего не найдено")
            : _current.IsQueue ? L.T("Очередь пуста — дважды щёлкните трек в любом списке")
            : L.T("В этом списке нет треков");
        if (RestoreSelection(keep))
        {
            // Тот же список перечитан (удалили, переставили, добавили): остаёмся на выделенном, а не прыгаем к играющему.
            _currentId = _player.CurrentTrack?.Id;
            UpdateCurrent();
            return;
        }
        _currentId = null;
        UpdateCurrent();
        if (scrollToCurrent) ScrollToCurrent();
    }

    // ── Выделение при перечитывании списка (отчёт 6ec836) ─────────────────────

    /// <summary>Список и поиск, для которых показаны строки: сменились — выделение не переносится.</summary>
    private (TrackSource? Source, string Search)? _shown;
    /// <summary>Место удалённых строк: после удаления выделяется та, что встала на него.</summary>
    private int? _selectAfterRemove;

    private sealed record Kept(HashSet<(long, long, int)> Keys, int? At, bool Focused);

    /// <summary>Строка — это запись плейлиста; без записи (очередь, медиатека) — трек и который он по счёту в списке.</summary>
    private static List<(long, long, int)> KeysOf(IReadOnlyList<PanelRow> rows)
    {
        var seen = new Dictionary<long, int>();
        return rows.Select(r =>
        {
            if (r.EntryId is { } entry) return (entry, 0L, 0);
            var copy = seen[r.Track.Id] = seen.GetValueOrDefault(r.Track.Id) + 1;
            return (0L, r.Track.Id, copy);
        }).ToList();
    }

    private Kept? KeepSelection()
    {
        var now = (_current.Source, _search.Text ?? "");
        var same = _shown == now;
        _shown = now;
        if (!same) { _selectAfterRemove = null; return null; }
        if (_list.ItemsSource is not IReadOnlyList<PanelRow> old || _list.Selection.SelectedIndexes is not { Count: > 0 } selected && _selectAfterRemove == null) return null;
        var keys = KeysOf(old);
        var at = _selectAfterRemove;
        _selectAfterRemove = null;
        return new Kept(_list.Selection.SelectedIndexes.Where(i => i >= 0 && i < keys.Count).Select(i => keys[i]).ToHashSet(),
            at, _list.IsKeyboardFocusWithin);
    }

    private bool RestoreSelection(Kept? kept)
    {
        if (kept == null || _visible.Count == 0) return false;
        var keys = KeysOf(_visible);
        var found = Enumerable.Range(0, keys.Count).Where(i => kept.Keys.Contains(keys[i])).ToList();
        if (kept.At is { } at)
        {
            // Очередь различает копии трека только по счёту — после удаления выделяем по месту, а не по треку.
            found = [Math.Clamp(at, 0, _visible.Count - 1)];
        }
        if (found.Count == 0) return false;
        _list.Selection.BeginBatchUpdate();
        _list.Selection.Clear();
        foreach (var i in found) _list.Selection.Select(i);
        _list.Selection.EndBatchUpdate();
        _list.ScrollIntoView(found[0]);
        // Строки созданы заново — клавиши должны и дальше работать на том же месте.
        if (kept.Focused) Dispatcher.UIThread.Post(() => (_list.ContainerFromIndex(_list.SelectedIndex) ?? (Control)_list).Focus(), DispatcherPriority.Loaded);
        return true;
    }

    private void UpdateCurrent()
    {
        var id = _player.CurrentTrack?.Id;
        var queueIndex = _player.QueueIndex;
        MarkPlaying(id == null ? null : _player.QueuePlaylistId);
        foreach (var row in _rows)
            row.IsCurrent = _current.IsQueue ? row.QueueIndex == queueIndex && id != null : row.Track.Id == id;
        var changed = _currentId != id;
        _currentId = id;
        if (id == null) { _nowRow.Opacity = 0; _nowRow.IsHitTestVisible = false; }
        else
        {
            _nowRow.Opacity = 1;
            _nowRow.IsHitTestVisible = true;
            var here = IsPlayingSource(_current);
            _nowIcon.IsVisible = here;
            _nowPlaying.Text = here ? L.T("Сейчас играет") : L.F("Играет: {0}", _player.CurrentTrack!.DisplayTitle);
            _nowPlaying.Foreground = _nowIcon.Foreground = here ? CompactIcons.Accent : CompactIcons.Secondary;
            ToolTip.SetTip(_nowRow, here ? null : L.T("Показать то, что играет"));
        }
        if (changed) ScrollToCurrent();
    }

    private bool IsPlayingSource(PanelSource source) =>
        source.IsQueue || (source.PlaylistId is { } id ? id == _player.QueuePlaylistId : source.Source == _playingSource && _playingSignature == (_current.IsQueue ? _queueSignature : QueueSignature()));

    private void ScrollToCurrent()
    {
        // Несколько копий трека — к ближайшей от выделенной строки, а не к первой (Mac 1.1.18).
        var copies = Enumerable.Range(0, _visible.Count).Where(i => _visible[i].IsCurrent).ToList();
        if (copies.Count > 0) _list.ScrollIntoView(_visible[MainWindow.Nearest(copies, Math.Max(0, _list.SelectedIndex))]);
    }

    // ── Строки ────────────────────────────────────────────────────────────────

    internal static readonly IBrush SelectedBackground = new SolidColorBrush(Colors.White, 0.18).ToImmutable();
    private static readonly IValueConverter CurrentBackground = new FuncValueConverter<bool, IBrush>(on =>
        on ? new SolidColorBrush(((CompactIcons.Accent as ISolidColorBrush)?.Color ?? Colors.YellowGreen), 0.16) : Brushes.Transparent);
    private static readonly IValueConverter CurrentForeground = new FuncValueConverter<bool, IBrush?>(on =>
        on ? CompactIcons.Accent : CompactIcons.Res("TextPrimary") as IBrush);
    private static readonly IValueConverter Not = new FuncValueConverter<bool, bool>(on => !on);

    private static Control RowTemplate()
    {
        var number = new TextBlock { FontSize = 11, Foreground = CompactIcons.Secondary, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        number.Bind(TextBlock.TextProperty, new Binding(nameof(PanelRow.Number)));
        number.Bind(IsVisibleProperty, new Binding(nameof(PanelRow.IsCurrent)) { Converter = Not });
        var speaker = CompactIcons.Icon(CompactIcons.Speaker, 12);
        speaker.Foreground = CompactIcons.Accent;
        speaker.HorizontalAlignment = HorizontalAlignment.Left;
        speaker.Bind(IsVisibleProperty, new Binding(nameof(PanelRow.IsCurrent)));
        var numberCell = new Panel { Width = 26, Margin = new Thickness(0, 0, 8, 0), Children = { number, speaker } };

        var title = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        title.Bind(TextBlock.TextProperty, new Binding("Track.DisplayTitle"));
        title.Bind(TextBlock.ForegroundProperty, new Binding(nameof(PanelRow.IsCurrent)) { Converter = CurrentForeground });
        title.Bind(TextBlock.FontWeightProperty, new Binding(nameof(PanelRow.IsCurrent))
        {
            Converter = new FuncValueConverter<bool, FontWeight>(on => on ? FontWeight.SemiBold : FontWeight.Normal),
        });
        var artist = new TextBlock { FontSize = 11, Foreground = CompactIcons.Secondary, TextTrimming = TextTrimming.CharacterEllipsis };
        artist.Bind(TextBlock.TextProperty, new Binding("Track.DisplayArtist"));
        artist.Classes.Add("rowArtist");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, artist } };

        var bpm = new TextBlock { FontSize = 12, Foreground = CompactIcons.Secondary, VerticalAlignment = VerticalAlignment.Center, MinWidth = 26, TextAlignment = TextAlignment.Right };
        bpm.Bind(TextBlock.TextProperty, new Binding(nameof(PanelRow.BpmText)));
        var keyText = new TextBlock { FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brushes.Black };
        keyText.Bind(TextBlock.TextProperty, new Binding("Track.DisplayKey"));
        var key = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1), VerticalAlignment = VerticalAlignment.Center, Child = keyText };
        key.Bind(Border.BackgroundProperty, new Binding("Track.CamelotKey") { Converter = new KeyBackground() });
        key.Bind(IsVisibleProperty, new Binding("Track.DisplayKey") { Converter = StringConverters.IsNotNullOrEmpty });
        var time = new TextBlock { FontSize = 12, Foreground = CompactIcons.Secondary, VerticalAlignment = VerticalAlignment.Center, MinWidth = 34, TextAlignment = TextAlignment.Right };
        time.Bind(TextBlock.TextProperty, new Binding("Track.DurationText"));
        var tail = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 0, 0, 0), Children = { bpm, key, time } };

        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(numberCell, Dock.Left);
        DockPanel.SetDock(tail, Dock.Right);
        row.Children.Add(numberCell);
        row.Children.Add(tail);
        row.Children.Add(text);
        var border = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(4, 4, 8, 4), Child = row };
        border.Bind(Border.BackgroundProperty, new Binding(nameof(PanelRow.IsCurrent)) { Converter = CurrentBackground });
        return border;
    }

    /// <summary>Тональность без цвета круга — серая плашка.</summary>
    private sealed class KeyBackground : IValueConverter
    {
        private static readonly CamelotBrushConverter Wheel = new();
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            Wheel.Convert(value, targetType, parameter, culture) is IBrush b && b != Brushes.Transparent ? b : new SolidColorBrush(Color.Parse("#8A9096"));
        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    private static PanelRow? RowFrom(object? source)
    {
        for (var c = source as StyledElement; c != null; c = c.Parent)
            if (c.DataContext is PanelRow row) return row;
        return null;
    }

    private List<PanelRow> Selected() => _list.SelectedItems?.OfType<PanelRow>().ToList() ?? [];

    // ── Действия ──────────────────────────────────────────────────────────────

    /// <summary>Играть строку: в очереди — переход к ней; в другом списке — список становится очередью (как в таблице).</summary>
    public void Play(PanelRow row)
    {
        if (row.Track.IsMissing) return;
        if (_current.IsQueue && row.QueueIndex is { } index)
        {
            _player.PlayQueueIndex(index);
            return;
        }
        var rows = _visible.Where(r => !r.Track.IsMissing).ToList();
        var at = rows.FindIndex(r => ReferenceEquals(r, row));
        if (at < 0) at = rows.FindIndex(r => r.Track.Id == row.Track.Id);
        if (at < 0) return;
        var (tracks, start) = Core.Player.QueueFromList.Build(rows.Select(r => r.Track).ToList(), at);
        _playingSource = _current.Source;
        _player.PlayList(tracks, start, _current.PlaylistId);
        _playingSignature = QueueSignature();
        if (_visible.Count == _rows.Count) _main.LinkQueueToPanel(_current.Source!, _rows.Select(ToTrackRow).ToList(), ToTrackRow(row));
        AppLog.Info($"Средний плеер: играть из «{_current.Title}», трек {start + 1} из {tracks.Count}");
    }

    /// <summary>Delete: убрать выбранное из очереди или из обычного плейлиста.</summary>
    public void RemoveSelected()
    {
        var rows = Selected();
        if (rows.Count == 0 || !CanRemove) return;
        _selectAfterRemove = rows.Min(r => _visible.IndexOf(r));
        if (_current.IsQueue)
        {
            _player.RemoveFromQueue(rows.Select(r => r.QueueIndex!.Value).ToList());
            return;
        }
        if (_current.PlaylistId is { } id && _main.PlaylistsForPanel.FirstOrDefault(p => p.Id == id) is { IsSmart: false })
            _ = _main.RemovePlaylistEntriesFromPanelAsync(rows.Where(r => r.EntryId != null).Select(r => r.EntryId!.Value).ToList());
    }

    private bool CanRemove => _current.IsQueue ||
        _current.PlaylistId is { } id && _main.PlaylistsForPanel.FirstOrDefault(p => p.Id == id) is { IsSmart: false };

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Delete or Key.Back) { RemoveSelected(); e.Handled = true; }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && Selected() is [var row, ..]) { Play(row); e.Handled = true; }
    }

    internal IReadOnlyList<Track> SelectedTracks() => Selected().Select(r => r.Track).ToList();

    internal void BuildRowMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        var rows = Selected();
        if (rows.Count == 0) return;
        var tracks = rows.Select(r => r.Track).ToList();
        void Add(ItemsControl parent, string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            parent.Items.Add(item);
        }
        Add(menu, L.T("Играть"), () => Play(rows[0]), !rows[0].Track.IsMissing);
        Add(menu, L.T("Играть следующим"), () => _player.PlayNext(tracks));
        _main.AddAfterPlayingItem(menu, tracks.Any(t => !t.IsMissing), async into =>
        {
            if (await _main.PlaceAfterPlayingAsync(tracks.Where(t => !t.IsMissing).Select(t => t.Id).ToList(), into) is { } note) ShowNote(note);
        });
        Add(menu, L.T("В конец очереди"), () => _player.AddToQueue(tracks));
        if (_current.IsQueue)
        {
            // Просьба тестера 27.12: выделил треки очереди — упорядочить их по BPM.
            menu.Items.Add(new Separator());
            menu.Items.Add(_main.QueueSortMenu(rows.Select(r => r.QueueIndex!.Value).ToList()));
            Add(menu, L.T("Выстроить очередь для сведения"), () => _ = _main.ArrangeQueueAsync(), _player.CanArrangeQueue);
        }
        else if (_current.PlaylistId is { } open)
        {
            var separator = new Separator();
            menu.Items.Add(separator);
            _main.AddArrangeItems((header, action, enabled) => Add(menu, header, action, enabled), open);
            if (ReferenceEquals(menu.Items[^1], separator)) menu.Items.Remove(separator); // умный плейлист не переставить
        }
        var regular = _main.PlaylistsForPanel.Where(p => !p.IsSmart).ToList();
        if (regular.Count > 0)
        {
            var add = new MenuItem { Header = L.T("Добавить в плейлист") };
            foreach (var p in regular) Add(add, p.Name, () => _ = _main.AppendToPlaylistFromPanelAsync(p.Id, tracks));
            menu.Items.Add(add);
        }
        if (CanRemove)
        {
            menu.Items.Add(new Separator());
            Add(menu, _current.IsQueue ? L.T("Убрать из очереди") : L.T("Убрать из плейлиста"), RemoveSelected);
        }
    }

    private void BuildPlaylistMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        if (_current.PlaylistId is { } id) FillPlaylistItems(menu.Items, id);
    }

    internal void BuildPlaylistItems(ContextMenu menu, long id)
    {
        menu.Items.Clear();
        FillPlaylistItems(menu.Items, id);
    }

    private void FillPlaylistItems(ItemCollection items, long id)
    {
        if (_main.PlaylistsForPanel.FirstOrDefault(p => p.Id == id) is not { } playlist) return;
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            items.Add(item);
        }
        Add(L.T("Играть"), () => _ = PlayPlaylistAsync(id));
        // Корень раздела Serato, rekordbox, Traktor… — то же, что в боковой панели: его состав и место ведёт синхронизация.
        if (_main.AddDJRootItems(id, (header, action) => Add(header, action))) return;
        _main.AddArrangeItems(Add, id);
        var order = _main.PlaylistSiblings(id);
        var place = order.ToList().IndexOf(id);
        if (order.Count > 1 && place >= 0)
        {
            Add(L.T("Переместить выше"), () => _ = _main.MovePlaylistFromPanelAsync(id, order[place - 1]), place > 0);
            Add(L.T("Переместить ниже"), () => _ = _main.MovePlaylistFromPanelAsync(id, order[place + 1]), place < order.Count - 1);
        }
        Add(L.T("Переименовать…"), () => _ = _main.RenamePlaylistFromPanelAsync(playlist));
        Add(L.T("Экспорт в M3U…"), () => _ = _main.ExportPlaylistFromPanelAsync(playlist));
        items.Add(new Separator());
        if (!playlist.IsSmart) Add(L.T("Очистить плейлист…"), () => _ = _main.ClearPlaylistAsync(id, playlist.Name, _owner), _main.HasOwnTracks(id));
        Add(L.T("Удалить плейлист…"), () => _ = _main.DeletePlaylistFromPanelAsync(playlist));
    }

    /// <summary>Открыть плейлист в панели и сыграть с начала.</summary>
    private async Task PlayPlaylistAsync(long id)
    {
        if (_options.FirstOrDefault(o => o.PlaylistId == id) is not { } option) return;
        if (_current != option) Select(option);
        MarkQuick();
        if (!string.IsNullOrEmpty(_search.Text)) ApplySearchNow(""); // «Играть» — плейлист целиком, а не найденное в нём
        for (var i = 0; i < 200 && IsLoading && _current == option; i++) await Task.Delay(50);
        if (_current == option && !IsLoading && _rows.FirstOrDefault(r => !r.Track.IsMissing) is { } first) Play(first);
    }

    // ── Порядок кнопок плейлистов ─────────────────────────────────────────────

    private static readonly DataFormat<string> QuickFormat = DataFormat.CreateInProcessFormat<string>("donskikh.quick-playlist");

    private void SetupQuickDrag(ToggleButton button, long id)
    {
        PointerPressedEventArgs? press = null;
        Point start = default;
        button.AddHandler(PointerPressedEvent, (_, e) =>
        {
            press = e.GetCurrentPoint(button).Properties.IsLeftButtonPressed ? e : null;
            start = e.GetPosition(button);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        button.AddHandler(PointerReleasedEvent, (_, _) => press = null, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        button.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (press is not { } from || Math.Abs(e.GetPosition(button).X - start.X) < 8) return;
            press = null;
            var item = new DataTransferItem();
            item.Set(QuickFormat, id.ToString(CultureInfo.InvariantCulture));
            var data = new DataTransfer();
            data.Add(item);
            _ = DragQuickAsync(from, data);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.SetAllowDrop(button, true);
        button.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (QuickId(e) is not { } moved) return; // файлы принимает окно
            e.DragEffects = moved != id && _main.PlaylistSiblings(id).Contains(moved) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        });
        button.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (QuickId(e) is not { } moved) return;
            e.Handled = true;
            if (moved != id && _main.PlaylistSiblings(id).Contains(moved)) _ = _main.MovePlaylistFromPanelAsync(moved, id);
        });
    }

    private static long? QuickId(DragEventArgs e) =>
        long.TryParse(e.DataTransfer.TryGetValue(QuickFormat), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static async Task DragQuickAsync(PointerPressedEventArgs press, DataTransfer data)
    {
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move); }
        catch (Exception ex) { AppLog.Warn($"Плейлист не переставлен: {ex.Message}"); }
    }

    private async Task CreatePlaylistAsync()
    {
        var before = _main.PlaylistsForPanel.Select(p => p.Id).ToHashSet();
        await _main.CreatePlaylistFromPanelAsync();
        RebuildOptions();
        // Новый плейлист сразу открывается в панели (как на Mac).
        if (_main.PlaylistsForPanel.FirstOrDefault(p => !before.Contains(p.Id)) is { } created &&
            _options.FirstOrDefault(o => o.PlaylistId == created.Id) is { } option)
            Select(option);
        _owner.Activate();
    }
}

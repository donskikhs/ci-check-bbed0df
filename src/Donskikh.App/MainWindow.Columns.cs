using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Колонки таблицы: набор как на Mac, видимость и ширина — через меню заголовка, запоминаются.</summary>
public partial class MainWindow
{
    // «win.columns2» (0.18.0): набор колонок как на Mac — у всех новый вид, прежние ширины не переносятся.
    private const string ColumnsSettingKey = "win.columns2";

    private sealed record ColumnSpec(string Key, string Header, string? Path, string? SortPath, double Width, bool Star,
        bool Visible, Func<IDataTemplate>? Template = null);

    private static readonly ColumnSpec[] ColumnSpecs =
    [
        new("num", "№", null, null, 44, false, true, NumberTemplate),
        new("fav", "♥", null, "Track.IsFavorite", 34, false, false, FavoriteTemplate),
        new("title", L.T("Название"), null, "Track.DisplayTitle", 2, true, true, TitleTemplate),
        new(WaveColumn, L.T("Волна"), null, null, 180, false, false, WaveTemplate),
        new("artist", L.T("Исполнитель"), "Track.DisplayArtist", "Track.DisplayArtist", 1.4, true, true),
        new("album", L.T("Альбом"), "Track.DisplayAlbum", "Track.DisplayAlbum", 1.2, true, true),
        new("genre", L.T("Жанр"), "Track.Genre", "Track.Genre", 110, false, false),
        new("bpm", "BPM", "Track.BpmText", "Track.Bpm", 72, false, true),
        new("key", L.T("Тональность"), null, "Track.CamelotKey", 112, false, true, KeyTemplate),
        new("duration", L.T("Время"), "Track.DurationText", "Track.Duration", 74, false, true),
        new("rating", L.T("Рейтинг"), null, "Track.Rating", 92, false, false, RatingTemplate),
        new("plays", L.T("Прослушивания"), "Track.PlayCountText", "Track.PlayCount", 130, false, false),
        new("year", L.T("Год"), "Track.YearText", "Track.Year", 64, false, false),
        new("format", L.T("Формат"), null, "Track.Format", 80, false, true, FormatTemplate),
        new("replaygain", "ReplayGain", "Track.ReplayGainText", "Track.RgTrackGain", 110, false, false),
        new("bitrate", L.T("Битрейт"), "Track.BitrateText", "Track.Bitrate", 106, false, true),
        new("samplerate", L.T("Частота"), "Track.SampleRateText", "Track.SampleRate", 86, false, true),
        new("quality", L.T("Качество"), null, "Track.QualityKey", 170, false, false, QualityTemplate),
        new("comment", L.T("Комментарий"), "Track.Comment", "Track.Comment", 160, false, false),
        new("composer", L.T("Композитор"), "Track.Composer", "Track.Composer", 140, false, false),
        new("grouping", L.T("Группировка"), "Track.Grouping", "Track.Grouping", 130, false, false),
        new("label", L.T("Лейбл"), "Track.Label", "Track.Label", 120, false, false),
        new("added", L.T("Добавлен"), "Track.DateAddedText", "Track.DateAdded", 104, false, false),
        new("lastplayed", L.T("Последнее"), "Track.LastPlayedText", "Track.LastPlayed", 140, false, false),
        new("size", L.T("Размер"), "Track.SizeText", "Track.FileSize", 90, false, false),
        new("file", L.T("Имя файла"), "Track.FileName", "Track.FileName", 200, false, false),
        new("folder", L.T("Расположение"), "Track.FolderText", "Track.FolderText", 240, false, false),
        new("played", L.T("Сыграно"), "PlayedAtText", "PlayedAt", 140, false, true),
        new("group", L.T("Группа"), "GroupText", "DuplicateGroup", 74, false, true),
    ];

    /// <summary>Колонки, которые показываются только в своём разделе.</summary>
    private static readonly Dictionary<string, Func<TrackSource, bool>> SourceColumns = new()
    {
        ["played"] = s => s is TrackSource.History,
        ["group"] = s => s is TrackSource.Duplicates,
    };

    /// <summary>Числа — вправо; серым — они, имя файла, расположение и комментарий (Mac TrackTableView).</summary>
    private static readonly HashSet<string> NumberColumns = ["bpm", "duration", "plays", "year", "replaygain", "bitrate", "samplerate", "size"];
    private static readonly HashSet<string> SecondColumns = [.. NumberColumns, "num", "file", "folder", "comment", "added", "lastplayed", "played"];

    private readonly Dictionary<string, DataGridColumn> _columns = [];
    private readonly HashSet<string> _hiddenColumns = [];

    /// <summary>«№»: место строки в списке; у играющего — значок динамика (как на Mac). Текст — Tag строки (SetRowClasses).</summary>
    private static IDataTemplate NumberTemplate() => new FuncDataTemplate<TrackRow>((_, _) =>
    {
        var text = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0),
        };
        var tag = new Binding("Tag") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(DataGridRow) } };
        text.Bind(TextBlock.TextProperty, tag);
        // У играющего вместо номера — динамик цвета схемы.
        var speaker = new PathIcon
        {
            Classes = { "mark" }, Data = (Geometry?)Application.Current?.FindResource("IconVolumeMax"), Width = 13, Height = 13,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 6, 0),
        };
        speaker.Bind(IsVisibleProperty, new Binding("Tag") { RelativeSource = tag.RelativeSource, Converter = new Avalonia.Data.Converters.FuncValueConverter<object?, bool>(v => v is "") });
        return new Panel { Children = { text, speaker } };
    });

    /// <summary>«Название» с сердечком избранного справа (как на Mac).</summary>
    private static IDataTemplate TitleTemplate() => new FuncDataTemplate<TrackRow>((_, _) =>
    {
        var heart = new PathIcon
        {
            Data = (Geometry?)Application.Current?.FindResource("IconHeart"), Width = 11, Height = 11, Margin = new Thickness(6, 0, 0, 0),
            Classes = { "mark" }, VerticalAlignment = VerticalAlignment.Center,
        };
        heart.Bind(IsVisibleProperty, new Binding("Track.IsFavorite"));
        DockPanel.SetDock(heart, Dock.Right);
        var title = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        title.Bind(TextBlock.TextProperty, new Binding("Track.DisplayTitle"));
        var listen = ListenButton(); // наушники — прослушка (MainWindow.Preview.cs)
        DockPanel.SetDock(listen, Dock.Left);
        return new DockPanel { Margin = new Thickness(4, 0, 6, 0), LastChildFill = true, Children = { heart, listen, title } };
    });

    private static IDataTemplate FavoriteTemplate() => new FuncDataTemplate<TrackRow>((_, _) =>
    {
        var button = new Button { Classes = { "transport" }, Padding = new Thickness(0), Focusable = false };
        var heart = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center };
        button.DataContextChanged += (_, _) =>
            heart.Text = button.DataContext is TrackRow { Track.IsFavorite: true } ? "♥" : "♡";
        button.Content = heart;
        ToolTip.SetTip(button, L.T("В избранное"));
        button.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(button) is MainWindow window && button.DataContext is TrackRow row)
                await window.ToggleRowFavoriteAsync(row.Track);
        };
        return button;
    });

    /// <summary>
    /// Рейтинг — пять звёзд, щелчок по звезде ставит оценку сразу, по той же звезде — снимает (как на Mac,
    /// <c>RatingCell</c>). Правый щелчок — прежнее меню «Без рейтинга … ★★★★★».
    /// </summary>
    private static IDataTemplate RatingTemplate() => new FuncDataTemplate<TrackRow>((_, _) =>
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 1 };
        var stars = new TextBlock[5];
        for (var i = 0; i < 5; i++)
        {
            var star = i + 1;
            var text = new TextBlock { Text = "☆", FontSize = 11 };
            var hit = new Border { Background = Brushes.Transparent, Padding = new Thickness(1, 0), Child = text, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
            hit.PointerPressed += async (_, e) =>
            {
                if (!e.GetCurrentPoint(hit).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                if (TopLevel.GetTopLevel(hit) is MainWindow window && panel.DataContext is TrackRow row)
                    await window.RateFromStarAsync(row.Track, star);
            };
            stars[i] = text;
            panel.Children.Add(hit);
        }
        panel.DataContextChanged += (_, _) =>
        {
            var rating = panel.DataContext is TrackRow row ? Math.Clamp(row.Track.Rating, 0, 5) : 0;
            for (var i = 0; i < 5; i++)
            {
                stars[i].Text = i < rating ? "★" : "☆";
                stars[i].Classes.Set("mark", i < rating);
                stars[i].Classes.Set("dim", i >= rating);
            }
        };
        ToolTip.SetTip(panel, L.T("Рейтинг"));
        panel.ContextFlyout = LiveMenu.Create(flyout =>
        {
            if (TopLevel.GetTopLevel(panel) is MainWindow window && panel.DataContext is TrackRow row)
                window.AddRatingItems(flyout.Items, [row.Track]);
        });
        return panel;
    });

    /// <summary>Оценка от щелчка по звезде: та же звезда, что уже стоит, — оценка снимается (как на Mac).</summary>
    internal static int RatingAfterStarClick(int current, int star) => star == current ? 0 : Math.Clamp(star, 1, 5);

    internal Task RateFromStarAsync(Track track, int star) => SetTrackRatingAsync([track], RatingAfterStarClick(track.Rating, star));

    /// <summary>«Формат» — серая плашка (как на Mac).</summary>
    private static IDataTemplate FormatTemplate() => new FuncDataTemplate<TrackRow>((_, _) =>
    {
        var text = new TextBlock { FontSize = 10, FontWeight = FontWeight.Medium, Classes = { "dim" } };
        text.Bind(TextBlock.TextProperty, new Binding("Track.Format"));
        var border = new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1), Margin = new Thickness(8, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Classes = { "badge" }, Child = text,
        };
        border.Bind(IsVisibleProperty, new Binding("Track.Format") { Converter = Avalonia.Data.Converters.StringConverters.IsNotNullOrEmpty });
        return border;
    });

    private static IDataTemplate KeyTemplate() => new FuncDataTemplate<TrackRow>((_, _) =>
    {
        var text = new TextBlock { FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#111111")) };
        text.Bind(TextBlock.TextProperty, new Binding("Track.DisplayKey"));
        var border = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1),
            Margin = new Thickness(8, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = text,
        };
        border.Bind(Border.BackgroundProperty, new Binding("Track.CamelotKey") { Converter = new CamelotBrushConverter() });
        return border;
    });

    /// <summary>Поля заголовка (App.axaml: Padding 10,0,4,0) и место под стрелку сортировки, когда она видна.</summary>
    private const double HeaderChrome = 10 + 4 + SortIconSpace + 2;
    private const double SortIconSpace = 14;

    /// <summary>Сколько нужно заголовку, чтобы надпись не обрезалась.</summary>
    internal static double HeaderWidth(string header)
    {
        var probe = new TextBlock { Text = header, FontSize = 12 };
        probe.Measure(Avalonia.Size.Infinity);
        return Math.Ceiling(probe.DesiredSize.Width + HeaderChrome);
    }

    /// <summary>
    /// Шаблон заголовка DataGrid держит под стрелку сортировки колонку минимум 32 пикселя, даже когда сортировки нет:
    /// у «Время» из 41 пикселя тексту оставалось 9 (W6, 14.12). Колонка стрелки — по её размеру, когда стрелка видна.
    /// </summary>
    private static bool _headerFixRegistered;

    private static void RegisterHeaderFix()
    {
        if (_headerFixRegistered) return;
        _headerFixRegistered = true;
        Avalonia.Controls.Primitives.TemplatedControl.TemplateAppliedEvent.AddClassHandler<DataGridColumnHeader>((header, e) =>
        {
            if (e.NameScope.Find<Control>("SortIcon") is not { Parent: Grid grid } icon || grid.ColumnDefinitions.Count < 2) return;
            var sortColumn = grid.ColumnDefinitions[^1];
            sortColumn.MinWidth = 0;
            sortColumn.Width = GridLength.Auto;
            icon.Margin = new Thickness(4, 0, 0, 0);
        });
    }

    // ── Сузить колонку уже её заголовка (e8d84a: «Тональность» занимает место, а в ней «8A») ──

    /// <summary>Наименьшая ширина, до которой колонку сжимает сама таблица; уже — только если так сделал пользователь.</summary>
    private readonly Dictionary<string, double> _columnFloors = [];
    private const double NarrowestColumn = 44;

    private void SetupNarrowing()
    {
        DataGridColumn? narrowing = null;
        TrackGrid.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) is not { } header) return;
            // Граница колонок — последние пиксели заголовка слева или первые — заголовка справа.
            var x = e.GetPosition(header).X;
            var shown = TrackGrid.Columns.Where(c => c.IsVisible).OrderBy(c => c.DisplayIndex).ToList();
            var at = shown.FindIndex(c => Equals(c.Header, header.Content));
            if (at >= 0 && x <= GripWidth) at--;
            else if (x < header.Bounds.Width - GripWidth) return;
            if (at < 0 || shown[at] is not { CanUserResize: true, Width.IsStar: false } column) return;
            narrowing = column;
            column.MinWidth = NarrowestColumn;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        void Finish()
        {
            if (narrowing is not { } column) return;
            narrowing = null;
            KeepUserWidth(column, column.ActualWidth);
        }
        TrackGrid.AddHandler(PointerReleasedEvent, (_, _) => Finish(), RoutingStrategies.Bubble, handledEventsToo: true);
        TrackGrid.AddHandler(PointerCaptureLostEvent, (_, _) => Finish(), RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private const double GripWidth = 6;

    private void KeepUserWidth(DataGridColumn column, double width) =>
        column.MinWidth = Math.Min(_columnFloors[(string)column.Tag!], Math.Max(NarrowestColumn, Math.Floor(width)));

    private void SetupColumns()
    {
        RegisterHeaderFix();
        foreach (var spec in ColumnSpecs)
        {
            DataGridColumn column = spec.Template is { } template
                ? new DataGridTemplateColumn { CellTemplate = template() }
                : new DataGridTextColumn { Binding = new Binding(spec.Path!) };
            column.Header = spec.Header;
            column.Tag = spec.Key;
            column.SortMemberPath = spec.SortPath;
            column.Width = new DataGridLength(spec.Width, spec.Star ? DataGridLengthUnitType.Star : DataGridLengthUnitType.Pixel);
            // Узкое окно (экран 1280 при 125 %): название, исполнитель и альбом не сжимаются в ничто — лучше прокрутка вбок.
            if (spec.Star) column.MinWidth = spec.Key switch { "title" => 150, "artist" => 100, _ => 80 };
            // Служебные колонки тоже не сжимаются в полоску: на Windows при нехватке места DataGrid ужимал их
            // («Тональность» — полоска в 10 пикселей, облако 09.12), а не растягиваемые. Пусть лучше прокрутка вбок.
            else column.MinWidth = Math.Round(spec.Width * 0.75);
            // «1411 кбит/с» — целиком.
            if (spec.Key == "bitrate") column.MinWidth = 100;
            // И не уже своего заголовка (W6, 14.12: «Вр», «BP», «Фо»): ширина надписи на текущем языке + поля + стрелка.
            column.MinWidth = Math.Max(column.MinWidth, HeaderWidth(spec.Header));
            if (column.Width.IsAbsolute && column.Width.Value < column.MinWidth)
                column.Width = new DataGridLength(column.MinWidth);
            _columnFloors[spec.Key] = column.MinWidth;
            // Цвет и выравнивание ячейки — стилями по классам: название — основным, числа — серым и вправо (как на Mac).
            if (spec.Key == "title") column.CellStyleClasses.Add("title");
            if (SecondColumns.Contains(spec.Key)) column.CellStyleClasses.Add("second");
            if (NumberColumns.Contains(spec.Key)) column.CellStyleClasses.Add("num");
            // «№» и «♥» — служебные, ширина постоянная. У тестера (15.12) «№» растянулся на треть таблицы и вытеснил названия.
            if (spec.Key is "num" or "fav") { column.CanUserResize = false; column.MaxWidth = column.Width.Value; }
            if (!spec.Visible) _hiddenColumns.Add(spec.Key);
            _columns[spec.Key] = column;
            TrackGrid.Columns.Add(column);
        }

        SetupNarrowing();

        // Окно сузили сразу после открытия (Windows ужимает окно под маленький экран): DataGrid не пересчитывал
        // растягиваемые колонки — служебные уезжали за край (снимок 1366×768 при 125 %). Пересчёт при смене ширины.
        TrackGrid.SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 1) return;
            foreach (var c in TrackGrid.Columns.Where(c => c.Width.IsStar).ToList())
                c.Width = new DataGridLength(c.Width.Value, DataGridLengthUnitType.Star);
        };

        // Меню заголовка: какие колонки показывать.
        var headerMenu = new ContextMenu();
        foreach (var spec in ColumnSpecs.Where(s => !SourceColumns.ContainsKey(s.Key)))
        {
            if (spec.Key == "num") continue;
            var item = new MenuItem { Header = spec.Header == "♥" ? L.T("♥ Избранное") : spec.Header, ToggleType = MenuItemToggleType.CheckBox, Tag = spec.Key };
            item.Click += (_, _) =>
            {
                if (!_hiddenColumns.Remove(spec.Key)) _hiddenColumns.Add(spec.Key);
                ApplyColumnVisibility();
                SaveColumns();
            };
            headerMenu.Items.Add(item);
        }
        headerMenu.Opening += (_, _) =>
        {
            foreach (var item in headerMenu.Items.OfType<MenuItem>())
                item.IsChecked = !_hiddenColumns.Contains((string)item.Tag!);
        };
        var style = new Style(x => x.OfType<DataGridColumnHeader>());
        style.Setters.Add(new Setter(ContextMenuProperty, headerMenu));
        TrackGrid.Styles.Add(style);

        TrackGrid.LoadingRow += (_, e) => SetRowClasses(e.Row);
    }

    /// <summary>Восстановить колонки из настроек: «ключ:видима:ширина[:узкая]» в порядке показа.</summary>
    private void LoadColumns(string? saved)
    {
        if (string.IsNullOrEmpty(saved)) { ApplyColumnVisibility(); return; }
        var index = 0;
        foreach (var part in saved.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var bits = part.Split(':');
            if (bits.Length < 3 || !_columns.TryGetValue(bits[0], out var column)) continue;
            if (bits[1] == "0") _hiddenColumns.Add(bits[0]); else _hiddenColumns.Remove(bits[0]);
            if (double.TryParse(bits[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w) && w > 20
                && bits[0] is not ("num" or "fav") && ColumnSpecs.First(s => s.Key == bits[0]) is { Star: false })
            {
                KeepUserWidth(column, bits.Length > 3 ? w : double.MaxValue); // сузил сам — иначе не уже заголовка
                column.Width = new DataGridLength(w);
            }
            column.DisplayIndex = Math.Min(index++, TrackGrid.Columns.Count - 1);
        }
        _columns["num"].DisplayIndex = 0;
        ApplyColumnVisibility();
    }

    internal void ApplySavedColumns(string saved) => LoadColumns(saved); // для проверок

    private void ApplyColumnVisibility()
    {
        foreach (var (key, column) in _columns)
        {
            var visible = !_hiddenColumns.Contains(key);
            if (SourceColumns.TryGetValue(key, out var forSource)) visible = forSource(_source);
            column.IsVisible = visible;
        }
    }

    private void SaveColumns()
    {
        if (_library == null) return;
        var value = string.Join('|', TrackGrid.Columns.OrderBy(c => c.DisplayIndex).Select(c =>
        {
            var key = (string)c.Tag!;
            var width = c.Width.IsAbsolute ? c.Width.Value : c.ActualWidth;
            return FormattableString.Invariant($"{key}:{(_hiddenColumns.Contains(key) ? 0 : 1)}:{width:0}{(c.MinWidth < _columnFloors[key] ? ":1" : "")}");
        }));
        _ = _library.Run(r => r.SetSetting(ColumnsSettingKey, value));
    }

    private void SetRowClasses(DataGridRow row)
    {
        var track = (row.DataContext as TrackRow)?.Track;
        var playing = track != null && track.Id == _player?.CurrentTrack?.Id;
        row.Classes.Set("missing", track?.IsMissing == true);
        var unreadable = track?.IsUnreadable == true;
        row.Classes.Set("unreadable", unreadable);
        ToolTip.SetTip(row, unreadable ? L.F("Файл не читается: {0}", track!.AnalysisError!) : null);
        row.Classes.Set("playing", playing);
        row.Classes.Set("alt", row.Index % 2 == 1);
        row.Tag = playing ? "" : (row.Index + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);
    }

    /// <summary>Подсветка играющего трека в уже показанных строках.</summary>
    private void RefreshRowClasses()
    {
        foreach (var row in TrackGrid.GetVisualDescendants().OfType<DataGridRow>()) SetRowClasses(row);
    }
}

internal static class VisualExtensions
{
    public static IEnumerable<Visual> GetVisualDescendants(this Visual visual) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(visual);
}

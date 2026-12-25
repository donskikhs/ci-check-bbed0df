using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// «Обзор» (сводка: треки, альбомы, исполнители, длительность, объём, папки, форматы, недавно добавленные) и
/// «Альбомы» (сетка обложек; щелчок — альбом списком) — как <c>LibraryOverviewView</c> и <c>AlbumGridView</c> на Mac.
/// </summary>
public partial class MainWindow
{
    private const int MaxAlbumCards = 3000;
    private CancellationTokenSource? _artCts;

    internal IReadOnlyList<AlbumGroup> ShownAlbums { get; private set; } = [];

    private IBrush? Res(string key) => this.FindResource(key) as IBrush;

    private string? _albumSignature;

    private void UpdateAltView()
    {
        switch (_source)
        {
            case TrackSource.Overview:
                _artCts?.Cancel();
                _albumSignature = null;
                AltView.Content = BuildOverview();
                break;
            case TrackSource.AllFolders:
                _artCts?.Cancel();
                _albumSignature = null;
                AltView.Content = BuildFoldersPage();
                break;
            case TrackSource.Downloads:
                _artCts?.Cancel();
                _albumSignature = null;
                AltView.Content = ShowDownloads();
                break;
            case TrackSource.Statistics when _library != null:
                _artCts?.Cancel();
                _albumSignature = null;
                if (AltView.Content is not StatisticsView) AltView.Content = BuildStatistics();
                break;
            case TrackSource.Albums:
                // Перечитывание медиатеки (анализ, громкость) не перестраивает сетку, если альбомы те же — не сбивается
                // прокрутка и не грузятся заново обложки.
                var albums = AlbumGroupsFiltered();
                var signature = string.Join('\n', albums.Select(a => a.Key + "\u0002" + a.TrackCount + "\u0002" + a.Representative.AudioPath));
                if (signature == _albumSignature && AltView.Content != null) break;
                _artCts?.Cancel();
                _albumSignature = signature;
                AltView.Content = BuildAlbumGrid(albums);
                break;
            default:
                _artCts?.Cancel();
                _albumSignature = null;
                AltView.Content = null;
                break;
        }
        AltView.IsVisible = AltView.Content != null;
        TrackGrid.IsVisible = !AltView.IsVisible;
        if (_source is TrackSource.Album(_, var title)) StatusText.Text = L.F("Альбом «{0}»", title);
    }

    // ── Обзор ─────────────────────────────────────────────────────────────────

    private Control BuildOverview()
    {
        var root = new StackPanel { Margin = new Thickness(28), Spacing = 26, MaxWidth = 1400, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (_all.Count == 0)
        {
            var add = new Button { Content = L.T("Добавить папку…") };
            add.Classes.Add("accent");
            add.Click += (s, e) => OnAddFolder(s, e);
            root.Children.Add(new TextBlock { Text = L.T("Добро пожаловать в DONSKIKH Media Player"), FontSize = 20, FontWeight = FontWeight.SemiBold });
            root.Children.Add(new TextBlock
            {
                Text = L.T("Добавьте музыкальную папку — плеер просканирует вложенные папки и прочитает теги. Файлы не копируются и не изменяются."),
                TextWrapping = TextWrapping.Wrap, Foreground = Res("TextSecondary"),
            });
            root.Children.Add(add);
            return root;
        }
        var stats = LibraryOverview.Make(_all);
        var cards = new Avalonia.Controls.Primitives.UniformGrid { Columns = 6 };
        void Card(string title, string value, string icon) => cards.Children.Add(new Border
        {
            Margin = new Thickness(0, 0, 12, 12), Padding = new Thickness(14, 12), CornerRadius = new CornerRadius(8),
            Background = Res("Surface"),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new PathIcon { Data = this.FindResource(icon) as Geometry, Width = 16, Height = 16, Foreground = Res("Accent"), HorizontalAlignment = HorizontalAlignment.Left },
                    new TextBlock { Text = value, FontSize = 20, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = title, FontSize = 12, Foreground = Res("TextSecondary") },
                },
            },
        });
        Card(L.T("Треки"), stats.Tracks.ToString("N0"), "IconNote");
        Card(L.T("Альбомы"), stats.Albums.ToString("N0"), "IconAlbums");
        Card(L.T("Исполнители"), stats.Artists.ToString("N0"), "IconAll");
        Card(L.T("Длительность"), LongDuration(stats.TotalSeconds), "IconRecentPlayed");
        Card(L.T("Объём"), FileSizeText(stats.TotalBytes), "IconOverview");
        Card(L.T("Папки"), (FolderTree.ItemsSource as System.Collections.ICollection)?.Count.ToString("N0") ?? "0", "IconFolder");
        root.Children.Add(cards);

        if (stats.Formats.Count > 0)
        {
            var formats = new StackPanel { Spacing = 6 };
            foreach (var (format, count) in stats.Formats)
            {
                var bar = new ProgressBar { Minimum = 0, Maximum = Math.Max(stats.Tracks, 1), Value = count, MinWidth = 200, VerticalAlignment = VerticalAlignment.Center, Foreground = Res("TextSecondary") };
                var row = new DockPanel();
                var name = new TextBlock { Text = format, Width = 64, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                var n = new TextBlock { Text = count.ToString("N0"), Width = 70, TextAlignment = TextAlignment.Right, FontSize = 12, Foreground = Res("TextSecondary"), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(name, Dock.Left);
                DockPanel.SetDock(n, Dock.Right);
                row.Children.Add(name);
                row.Children.Add(n);
                row.Children.Add(bar);
                formats.Children.Add(row);
            }
            root.Children.Add(Section(L.T("Форматы"), new Border { Padding = new Thickness(14), CornerRadius = new CornerRadius(8), Background = Res("Surface"), Child = formats }));
        }

        var recent = _all.OrderByDescending(t => t.DateAdded).ThenByDescending(t => t.Id).Take(12).ToList();
        if (recent.Count > 0)
        {
            var list = new StackPanel();
            for (var i = 0; i < recent.Count; i++)
            {
                var index = i;
                var t = recent[i];
                var line = new Border
                {
                    Padding = new Thickness(8, 4), CornerRadius = new CornerRadius(5), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new DockPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = t.DurationText, Foreground = Res("TextSecondary"), FontSize = 12, [DockPanel.DockProperty] = Dock.Right },
                            new Border
                            {
                                Width = 32, Height = 32, CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 10, 0),
                                Background = ArtworkPlaceholder.Brush(ArtworkSeed.For(t)), [DockPanel.DockProperty] = Dock.Left,
                                Child = new PathIcon { Data = this.FindResource("IconNote") as Geometry, Width = 12, Height = 12, Foreground = ArtworkPlaceholder.NoteBrush },
                            },
                            new StackPanel
                            {
                                VerticalAlignment = VerticalAlignment.Center,
                                Children =
                                {
                                    new TextBlock { Text = t.DisplayTitle, TextTrimming = TextTrimming.CharacterEllipsis },
                                    new TextBlock { Text = t.DisplayArtist, FontSize = 11, Foreground = Res("TextSecondary"), TextTrimming = TextTrimming.CharacterEllipsis },
                                },
                            },
                        },
                    },
                };
                ToolTip.SetTip(line, L.T("Двойной щелчок — играть"));
                line.DoubleTapped += (_, _) => _player?.PlayList(recent, index);
                list.Children.Add(line);
            }
            var all = new Button { Content = L.T("Показать все") };
            all.Click += (_, _) => SelectLibraryNode("recentAdded");
            var header = new DockPanel { Children = { new TextBlock { Text = L.T("Недавно добавленные"), FontSize = 15, FontWeight = FontWeight.SemiBold } } };
            all.SetValue(DockPanel.DockProperty, Dock.Right);
            header.Children.Insert(0, all);
            root.Children.Add(new StackPanel { Spacing = 8, Children = { header, new Border { Padding = new Thickness(6), CornerRadius = new CornerRadius(8), Background = Res("Surface"), Child = list } } });
        }
        return root;
    }

    private static Control Section(string title, Control body) =>
        new StackPanel { Spacing = 8, Children = { new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold }, body } };

    private static string LongDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalDays >= 1 ? L.F("{0} д {1} ч", (int)t.TotalDays, t.Hours) : L.F("{0} ч {1} мин", (int)t.TotalHours, t.Minutes);
    }

    private static string FileSizeText(long bytes) =>
        bytes >= 1L << 30 ? L.F("{0:0.0} ГБ", bytes / (double)(1L << 30)) : L.F("{0:0.0} МБ", bytes / (double)(1L << 20));

    private void SelectLibraryNode(string key)
    {
        if (LibraryList.ItemsSource is IEnumerable<SidebarNode> nodes && nodes.FirstOrDefault(n => n.Key == key) is { } node)
            LibraryList.SelectedItem = node;
    }

    // ── Альбомы ───────────────────────────────────────────────────────────────

    private Control BuildAlbumGrid(IReadOnlyList<AlbumGroup> albums)
    {
        ShownAlbums = albums;
        var grid = new WrapPanel { Margin = new Thickness(20) };
        var cts = _artCts = new CancellationTokenSource();
        var images = new List<(Image Image, AlbumGroup Album)>();
        var sized = new List<(Button Card, Border Art, Image Image)>();
        foreach (var album in albums.Take(MaxAlbumCards))
        {
            var image = new Image { Width = 160, Height = 160, Stretch = Stretch.UniformToFill };
            var art = new Border
            {
                Width = 160, Height = 160, CornerRadius = new CornerRadius(8), ClipToBounds = true,
                Background = ArtworkPlaceholder.Brush(ArtworkSeed.For(album.Representative)),
                Child = new Panel { Children = { new PathIcon { Data = this.FindResource("IconNote") as Geometry, Width = 44, Height = 44, Foreground = ArtworkPlaceholder.NoteBrush }, image } },
            };
            var details = Plural(album.TrackCount, "трек", "трека", "треков") + (album.Year is { } y ? $" · {y}" : "");
            var card = new Button
            {
                Width = 176, Margin = new Thickness(0, 0, 14, 18), Padding = new Thickness(8), Background = Brushes.Transparent,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        art,
                        new TextBlock { Text = album.Title, FontSize = 12, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) },
                        new TextBlock { Text = album.Artist, FontSize = 11, Foreground = Res("TextSecondary"), TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = details, FontSize = 10, Foreground = Res("TextSecondary"), Opacity = 0.75 },
                    },
                },
            };
            ToolTip.SetTip(card, $"{album.Title} — {album.Artist}");
            card.Click += (_, _) => _ = OpenAlbumAsync(album);
            card.DoubleTapped += (_, _) => PlayAlbum(album);
            sized.Add((card, art, image));
            card.PointerEntered += (_, _) => art.RenderTransform = new ScaleTransform(1.03, 1.03);
            card.PointerExited += (_, _) => art.RenderTransform = null;
            grid.Children.Add(card);
            images.Add((image, album));
        }
        if (albums.Count == 0)
            return new TextBlock { Text = L.T("Альбомов нет: у треков не заполнен тег «Альбом»."), Margin = new Thickness(28), Foreground = Res("TextSecondary") };
        _ = LoadAlbumArtAsync(images, cts.Token);
        var root = new StackPanel();
        if (albums.Count > MaxAlbumCards)
            root.Children.Add(new TextBlock { Text = L.F("Показаны первые {0} альбомов — уточните поиском.", MaxAlbumCards), Margin = new Thickness(28, 16, 0, 0), Foreground = Res("TextSecondary") });
        // Сетка тянется по ширине окна (карточки 150–200), как на Mac.
        grid.SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 1) return;
            var (cardWidth, artSize) = AlbumCardSize(e.NewSize.Width);
            foreach (var (card, art, image) in sized)
            {
                card.Width = cardWidth;
                art.Width = art.Height = image.Width = image.Height = artSize;
            }
        };
        root.Children.Add(grid);
        return root;
    }

    /// <summary>Ширина карточки и обложки для ширины сетки: столбцов столько, чтобы карточка была 150–200.</summary>
    internal static (double Card, double Art) AlbumCardSize(double width)
    {
        const double gap = 14, padding = 16;
        var columns = Math.Max(1, (int)Math.Floor(width / (170 + gap)));
        var card = Math.Min(200, Math.Floor(width / columns - gap - 0.5));
        return (card, Math.Max(60, card - padding));
    }

    /// <summary>Альбомы с учётом строки поиска (по названию альбома и исполнителю).</summary>
    private IReadOnlyList<AlbumGroup> AlbumGroupsFiltered()
    {
        var albums = LibraryOverview.AlbumGroups(_all);
        var query = SearchBox?.Text?.Trim();
        if (string.IsNullOrEmpty(query)) return albums;
        var words = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return albums.Where(a => Normalize(a.Title + " " + a.Artist) is var text && words.All(w => text.Contains(w, StringComparison.Ordinal))).ToList();
    }

    /// <summary>Обложки — в фоне, по порядку, по две за раз; уход из раздела отменяет загрузку.</summary>
    private static async Task LoadAlbumArtAsync(IReadOnlyList<(Image Image, AlbumGroup Album)> cards, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(2);
        var tasks = cards.Select(async c =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ct.IsCancellationRequested) return;
                var bytes = ArtworkReader.Read(c.Album.Representative.AudioPath);
                if (bytes == null) return;
                Bitmap? bitmap = null;
                try { using var stream = new MemoryStream(bytes); bitmap = Bitmap.DecodeToWidth(stream, 240); }
                catch (Exception) { return; } // битая обложка — остаётся значок
                await Dispatcher.UIThread.InvokeAsync(() => { if (!ct.IsCancellationRequested) c.Image.Source = bitmap; });
            }
            finally { gate.Release(); }
        });
        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }
    }

    internal async Task OpenAlbumAsync(AlbumGroup album)
    {
        _artCts?.Cancel();
        _source = new TrackSource.Album(album.Key, album.Title);
        SortBox.SelectedIndex = 0;
        await LoadRowsAsync();
    }

    private void PlayAlbum(AlbumGroup album)
    {
        var tracks = _all.Where(t => !string.IsNullOrWhiteSpace(t.Album) && LibraryOverview.AlbumKey(t) == album.Key)
            .OrderBy(t => t.DiscNumber ?? 0).ThenBy(t => t.TrackNumber ?? 0).ToList();
        if (tracks.Count > 0) _player?.PlayList(tracks, 0);
    }
}

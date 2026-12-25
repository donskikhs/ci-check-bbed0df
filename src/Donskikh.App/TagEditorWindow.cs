using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Donskikh.Core.Models;
using Donskikh.Core.Tags;

namespace Donskikh.App;

/// <summary>
/// Редактор тегов (как <c>TagEditorSheet</c> на Mac). У нескольких треков меняются только поля,
/// которые отредактировали; разные значения показаны подсказкой «Разные значения».
/// </summary>
public sealed class TagEditorWindow : Window
{
    private static readonly (TagField Field, string Title, bool Wide)[] Fields =
    [
        (TagField.Title, L.T("Название"), true), (TagField.Artist, L.T("Исполнитель"), true), (TagField.Album, L.T("Альбом"), true),
        (TagField.AlbumArtist, L.T("Исполнитель альбома"), true), (TagField.Genre, L.T("Жанр"), true),
        (TagField.Year, L.T("Год"), false), (TagField.TrackNumber, L.T("Трек №"), false), (TagField.DiscNumber, L.T("Диск №"), false),
        (TagField.Bpm, "BPM", false), (TagField.Key, L.T("Тональность"), false),
        (TagField.Composer, L.T("Композитор"), true), (TagField.Grouping, L.T("Группировка"), true), (TagField.Comment, L.T("Комментарий"), true),
    ];

    private readonly IReadOnlyList<Track> _tracks;
    private readonly Dictionary<TagField, TextBox> _boxes = [];
    private readonly Dictionary<TagField, string?> _initial = [];
    private readonly Image _art = new() { Width = 120, Height = 120, Stretch = Stretch.UniformToFill };
    private byte[]? _artwork;

    private TagEditorWindow(IReadOnlyList<Track> tracks, Bitmap? currentArt)
    {
        _tracks = tracks;
        var multiple = tracks.Count > 1;
        Title = multiple ? L.F("Теги: {0}", MainWindow.Plural(tracks.Count, "трек", "трека", "треков")) : L.F("Теги: {0}", tracks[0].Title);
        Width = 560;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        _art.Source = currentArt;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 6, ColumnSpacing = 10 };
        var row = 0;
        foreach (var (field, title, _) in Fields)
        {
            var values = tracks.Select(t => Value(t, field)).Distinct().ToList();
            var same = values.Count == 1;
            var box = new TextBox { Text = same ? values[0] : "", PlaceholderText = same ? "" : L.T("Разные значения") };
            _initial[field] = box.Text;
            _boxes[field] = box;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(label, row);
            Grid.SetRow(box, row);
            Grid.SetColumn(box, 1);
            grid.Children.Add(label);
            grid.Children.Add(box);
            row++;
        }

        var writable = tracks.Count(t => !t.IsCueTrack && TagWriter.CanWrite(t.FilePath));
        var note = new TextBlock
        {
            Text = writable == tracks.Count ? L.T("✓ Изменения запишутся в файлы и в медиатеку.")
                : writable == 0 ? L.T("ℹ Для этого формата (или трека из CUE) изменения сохранятся только в медиатеке.")
                : L.F("ℹ В файлы запишутся {0} из {1}; остальные — только в медиатеке.", writable, tracks.Count),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.Gray,
        };
        var subtitle = new TextBlock
        {
            Text = multiple ? L.T("Меняются только поля, которые вы отредактируете.") : System.IO.Path.GetFileName(tracks[0].AudioPath),
            FontSize = 12, Foreground = Brushes.Gray, TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var canArt = tracks.All(t => !t.IsCueTrack && TagWriter.CanWriteArtwork(t.FilePath));
        var choose = new Button { Content = L.T("Выбрать…"), IsEnabled = canArt };
        choose.Click += async (_, _) => await ChooseArtwork();
        var remove = new Button { Content = L.T("Убрать"), IsEnabled = canArt };
        remove.Click += (_, _) => { _artwork = []; _art.Source = null; };
        if (!canArt) ToolTip.SetTip(choose, L.T("Обложку можно записать только в MP3, FLAC, M4A и AIFF"));
        var artPanel = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new Border { Width = 120, Height = 120, CornerRadius = new CornerRadius(6), ClipToBounds = true, Background = Brushes.DimGray, Child = _art },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { choose, remove } },
            },
        };

        var cancel = new Button { Content = L.T("Отмена") };
        cancel.Click += (_, _) => Close(null);
        var save = new Button { Content = L.T("Сохранить"), IsDefault = true };
        save.Classes.Add("accent");
        save.Click += (_, _) => Close(BuildEdit());

        var top = new DockPanel();
        DockPanel.SetDock(artPanel, Dock.Right);
        artPanel.Margin = new Thickness(14, 0, 0, 0);
        top.Children.Add(artPanel);
        top.Children.Add(grid);
        Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 12,
            Children =
            {
                subtitle, top, note,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, save } },
            },
        };
    }

    private static string Value(Track t, TagField field) => field switch
    {
        TagField.Title => t.Title,
        TagField.Artist => t.Artist ?? "",
        TagField.Album => t.Album ?? "",
        TagField.AlbumArtist => t.AlbumArtist ?? "",
        TagField.Genre => t.Genre ?? "",
        TagField.Year => t.Year?.ToString() ?? "",
        TagField.TrackNumber => t.TrackNumber?.ToString() ?? "",
        TagField.DiscNumber => t.DiscNumber?.ToString() ?? "",
        TagField.Bpm => t.BpmText,
        TagField.Key => t.MusicalKey ?? "",
        TagField.Composer => t.Composer ?? "",
        TagField.Grouping => t.Grouping ?? "",
        TagField.Comment => t.Comment ?? "",
        _ => "",
    };

    private async Task ChooseArtwork()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Обложка"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(L.T("Картинки")) { Patterns = ["*.jpg", "*.jpeg", "*.png"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        _artwork = await File.ReadAllBytesAsync(path);
        using var stream = new MemoryStream(_artwork);
        _art.Source = Bitmap.DecodeToWidth(stream, 240);
    }

    private TagEdit BuildEdit()
    {
        var edit = new TagEdit { Artwork = _artwork };
        foreach (var (field, box) in _boxes)
        {
            var text = box.Text ?? "";
            if (text == (_initial[field] ?? "")) continue; // не трогали — не меняем
            edit.Values[field] = text;
        }
        return edit;
    }

    public static Task<TagEdit?> Edit(Window owner, IReadOnlyList<Track> tracks, Bitmap? currentArt) =>
        new TagEditorWindow(tracks, currentArt).ShowDialog<TagEdit?>(WindowOwner.Visible(owner));
}

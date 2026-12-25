using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>
/// «Убрать несколько папок…» (Mac 1.1.15): список папок медиатеки с галочками; файлы на диске не трогаются.
/// Возвращает id отмеченных папок или null («Отмена»).
/// </summary>
public sealed class RemoveFoldersWindow : Window
{
    private readonly List<(long Id, CheckBox Box)> _boxes = [];
    private readonly Button _remove = new() { IsDefault = true };

    private RemoveFoldersWindow(IReadOnlyList<(long Id, string Title, int Tracks)> folders, IReadOnlySet<long> preselected)
    {
        Title = L.T("Убрать папки");
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;

        var list = new StackPanel { Spacing = 2 };
        foreach (var (id, title, tracks) in folders)
        {
            var box = new CheckBox { Content = L.F("{0} — {1}", title, MainWindow.Plural(tracks, "трек", "трека", "треков")), IsChecked = preselected.Contains(id) };
            box.IsCheckedChanged += (_, _) => Update();
            _boxes.Add((id, box));
            list.Children.Add(box);
        }
        var all = new Button { Content = L.T("Отметить все") };
        all.Click += (_, _) =>
        {
            var check = _boxes.Any(b => b.Box.IsChecked != true);
            foreach (var (_, box) in _boxes) box.IsChecked = check;
        };
        var cancel = new Button { Content = L.T("Отмена") };
        cancel.Click += (_, _) => Close(null);
        _remove.Classes.Add("accent");
        _remove.Click += (_, _) => Close(Checked);

        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = L.T("Отмеченные папки уберутся из медиатеки. Файлы на диске останутся. Избранное, рейтинг и история их треков пропадут."),
                },
                new ScrollViewer { MaxHeight = 360, Content = list },
                new DockPanel
                {
                    Children =
                    {
                        all,
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, _remove } },
                    },
                },
            },
        };
        Update();
    }

    internal IReadOnlyList<long> Checked => _boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Id).ToList();

    private void Update()
    {
        var count = _boxes.Count(b => b.Box.IsChecked == true);
        _remove.Content = count == 0 ? L.T("Убрать") : L.F("Убрать ({0})", count);
        _remove.IsEnabled = count > 0;
    }

    internal void CheckAllForTest() { foreach (var (_, box) in _boxes) box.IsChecked = true; }
    internal void ConfirmForTest() => Close(Checked);

    public static RemoveFoldersWindow Create(IReadOnlyList<(long Id, string Title, int Tracks)> folders, IReadOnlySet<long> preselected) =>
        new(folders, preselected);
}

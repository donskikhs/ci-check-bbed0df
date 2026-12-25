using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>«Все папки» — таблица папок медиатеки (как <c>FoldersView</c> на Mac): папка, расположение, треков, статус, проверка; меню.</summary>
public partial class MainWindow
{
    internal IReadOnlyList<LibraryFolder> FoldersPageRows { get; private set; } = [];

    /// <summary>Подпись статуса папки: недоступна, проверяется, частично, готово.</summary>
    internal static string FolderStatusText(LibraryFolder folder, bool available) =>
        !available ? L.T("Недоступна")
        : folder.ScanStatus switch
        {
            "pending" => L.T("Ожидает проверки"),
            "partial" => L.T("Есть нечитаемые файлы"),
            _ => L.T("Готово"),
        };

    private Control BuildFoldersPage()
    {
        var root = new StackPanel { Margin = new Thickness(28, 20), Spacing = 14 };
        var add = new Button { Content = L.T("Добавить папку…"), HorizontalAlignment = HorizontalAlignment.Right };
        add.Click += (s, e) => OnAddFolder(s, e);
        var header = new DockPanel();
        DockPanel.SetDock(add, Dock.Right);
        header.Children.Add(add);
        header.Children.Add(new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = L.T("Все папки"), FontSize = 22, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = L.T("Добавленные папки сканируются вместе со всеми вложенными папками."), Foreground = Res("TextSecondary"), FontSize = 12 },
            },
        });
        root.Children.Add(header);

        FoldersPageRows = _libraryFolders;
        var counts = RootFolders().ToDictionary(r => r.Id, r => r.Tracks);
        const string columns = "2*,3*,70,170,140";
        var table = new StackPanel();
        table.Children.Add(Row(columns, true, L.T("Папка"), L.T("Расположение"), L.T("Треков"), L.T("Статус"), L.T("Проверена")));
        foreach (var folder in _libraryFolders)
        {
            var available = Directory.Exists(folder.Path);
            var scanned = folder.DateScanned is { } d ? DateTimeOffset.FromUnixTimeSeconds((long)d).LocalDateTime.ToString("g") : "—";
            var row = Row(columns, false, folder.Name, folder.Path, counts.GetValueOrDefault(folder.Id).ToString("N0"), FolderStatusText(folder, available), scanned);
            row.Opacity = available ? 1 : 0.55;
            var f = folder;
            var menu = new ContextMenu();
            AddItem(menu, L.T("Открыть"), () => SelectFolderNode(f.Id));
            AddItem(menu, L.T("Проверить папку"), () => _ = RescanAsync([f.Id], L.T("меню")));
            AddItem(menu, OperatingSystem.IsWindows() ? L.T("Показать в Проводнике") : L.T("Показать в Finder"), () => Reveal(f.Path, isFolder: true), enabled: available);
            menu.Items.Add(new Separator());
            AddItem(menu, L.T("Убрать папку из медиатеки…"), () => _ = RemoveFolderAsync(f.Id, f.Name));
            row.ContextMenu = menu;
            row.DoubleTapped += (_, _) => SelectFolderNode(f.Id);
            table.Children.Add(row);
        }
        root.Children.Add(new Border { CornerRadius = new CornerRadius(8), Background = Res("Surface"), Padding = new Thickness(6), Child = table });
        root.Children.Add(new TextBlock { Text = L.T("Двойной щелчок — открыть папку, правый щелчок — меню. Файлы на диске не удаляются."), FontSize = 11, Foreground = Res("TextSecondary") });
        return new ScrollViewer { Content = root };
    }

    private Border Row(string columns, bool header, params string[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(columns) };
        for (var i = 0; i < cells.Length; i++)
        {
            var text = new TextBlock
            {
                Text = cells[i], TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0),
                FontSize = header ? 12 : 13, FontWeight = header ? FontWeight.SemiBold : FontWeight.Normal,
            };
            if (header || i == 1) text.Foreground = Res("TextSecondary");
            if (!header) ToolTip.SetTip(text, cells[i]);
            Grid.SetColumn(text, i);
            grid.Children.Add(text);
        }
        return new Border { Child = grid, Height = header ? 30 : 34, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent };
    }

    private void SelectFolderNode(long folderId)
    {
        if (FolderTree.ItemsSource is IEnumerable<SidebarNode> nodes && nodes.FirstOrDefault(n => n.FolderId == folderId) is { } node)
            FolderTree.SelectedItem = node;
    }
}

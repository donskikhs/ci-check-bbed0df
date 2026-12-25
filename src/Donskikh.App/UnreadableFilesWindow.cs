using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core.Database;

namespace Donskikh.App;

/// <summary>
/// «Нечитаемые файлы» (как <c>UnreadableFilesSheet</c> на Mac): файлы, которые плеер не смог открыть при проверке
/// папок — повреждены, недокачаны или к ним нет доступа. Отсюда их можно найти в Проводнике.
/// </summary>
public sealed class UnreadableFilesWindow : Window
{
    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple, MinHeight = 260 };

    private UnreadableFilesWindow(IReadOnlyList<LibraryRepository.UnreadableFile> files, Action<string> reveal)
    {
        Title = L.T("Нечитаемые файлы");
        Width = 660;
        Height = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        var secondary = (IBrush?)Application.Current?.FindResource("TextSecondary");

        _list.ItemsSource = files;
        _list.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<LibraryRepository.UnreadableFile>((f, _) =>
        {
            var reason = new TextBlock
            {
                Text = f.NoAudio ? L.T("Видео без звука") : f.Reason, Foreground = secondary, FontSize = 12, Width = 240,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(10, 0, 0, 0),
            };
            DockPanel.SetDock(reason, Dock.Right);
            var name = new TextBlock { Text = Path.GetFileName(f.Path), TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(name, f.Path);
            ToolTip.SetTip(reason, f.Reason);
            return new DockPanel { Children = { reason, name } };
        });

        var show = new Button { Content = OperatingSystem.IsWindows() ? L.T("Показать в Проводнике") : L.T("Показать в Finder"), IsEnabled = files.Count > 0 };
        show.Click += (_, _) =>
        {
            var chosen = _list.SelectedItems?.OfType<LibraryRepository.UnreadableFile>().ToList() is { Count: > 0 } s ? s : files.Take(1).ToList();
            foreach (var f in chosen.Take(10)) reveal(f.Path);
        };
        var done = new Button { Content = L.T("Готово"), IsDefault = true, Classes = { "accent" } };
        done.Click += (_, _) => Close();
        var total = new TextBlock { Text = L.F("Всего: {0}", files.Count), FontSize = 11, Foreground = secondary, VerticalAlignment = VerticalAlignment.Center };

        var bottom = new DockPanel
        {
            Children =
            {
                total,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { show, done } },
            },
        };
        DockPanel.SetDock(bottom, Dock.Bottom);
        var head = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = L.T("Нечитаемые файлы"), FontWeight = FontWeight.SemiBold, FontSize = 15 },
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = secondary,
                    Text = files.Count == 0 ? L.T("Все файлы медиатеки читаются.")
                        : L.T("Плеер не смог открыть эти файлы: они повреждены, недокачаны или к ним нет доступа. Исправленный или заменённый файл добавится сам при следующей проверке папок."),
                },
            },
        };
        DockPanel.SetDock(head, Dock.Top);
        Content = new DockPanel
        {
            Margin = new Thickness(20), LastChildFill = true,
            Children = { head, bottom, new Border { Margin = new Thickness(0, 12), Child = _list } },
        };
    }

    internal static UnreadableFilesWindow Create(IReadOnlyList<LibraryRepository.UnreadableFile> files, Action<string> reveal) => new(files, reveal);

    internal int ItemCount => (_list.ItemsSource as System.Collections.ICollection)?.Count ?? 0;
}

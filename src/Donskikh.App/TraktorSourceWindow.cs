using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>
/// Откуда читать Traktor: найденная библиотека, своя папка или файл .nml. Отдельное окно — потому что системное окно
/// выбора Windows показывает либо папки, либо файлы (на Mac — и то и другое сразу).
/// </summary>
public sealed class TraktorSourceWindow : Window
{
    public enum Choice { Cancel, Found, Folder, File }

    internal TraktorSourceWindow(string? found)
    {
        Title = L.F("Синхронизация с {0}", "Traktor");
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        var body = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        body.Children.Add(new TextBlock
        {
            Text = L.T("Выберите папку «Native Instruments» — плеер прочитает из неё плейлисты и рейтинг Traktor (в Traktor ничего не меняется). Свежие изменения видны после закрытия Traktor."),
            TextWrapping = TextWrapping.Wrap,
        });
        if (found != null)
        {
            body.Children.Add(new TextBlock { Text = L.T("Найдена библиотека Traktor:"), TextWrapping = TextWrapping.Wrap });
            body.Children.Add(new TextBlock { Text = found, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
        }
        // Переносится на вторую строку: на некоторых языках подписи длиннее окна.
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        void Add(string text, Choice choice, bool accent = false)
        {
            var button = new Button { Content = text, Tag = choice, IsDefault = accent };
            if (accent) button.Classes.Add("accent");
            button.Click += (_, _) => Close(choice);
            buttons.Children.Add(button);
        }
        Add(L.T("Отмена"), Choice.Cancel);
        Add(L.T("Выбрать файл .nml…"), Choice.File);
        Add(L.T("Выбрать папку…"), Choice.Folder, accent: found == null);
        if (found != null) Add(L.T("Синхронизировать"), Choice.Found, accent: true);
        body.Children.Add(buttons);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(Choice.Cancel); };
        Content = body;
    }

    internal static Task<Choice> Ask(Window owner, string? found) =>
        new TraktorSourceWindow(found).ShowDialog<Choice>(WindowOwner.Visible(owner));
}

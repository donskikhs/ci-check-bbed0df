using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>Окно ввода одной строки (название плейлиста).</summary>
public sealed class InputWindow : Window
{
    private readonly TextBox _box;

    private InputWindow(string title, string prompt, string initial, string ok)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        _box = new TextBox { Text = initial };
        _box.AttachedToVisualTree += (_, _) => { _box.Focus(); _box.SelectAll(); };
        var cancel = new Button { Content = L.T("Отмена") };
        cancel.Click += (_, _) => Close(null);
        var okButton = new Button { Content = ok, IsDefault = true };
        okButton.Classes.Add("accent");
        okButton.Click += (_, _) => Submit();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(null); };
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap },
                _box,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, okButton } },
            },
        };
    }

    private void Submit()
    {
        var text = _box.Text?.Trim();
        if (!string.IsNullOrEmpty(text)) Close(text);
    }

    /// <summary>Спросить строку; null — отмена или пусто.</summary>
    public static Task<string?> Ask(Window owner, string title, string prompt, string initial = "", string ok = "OK") =>
        new InputWindow(title, prompt, initial, ok).ShowDialog<string?>(WindowOwner.Visible(owner));
}

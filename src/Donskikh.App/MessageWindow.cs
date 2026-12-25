using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>Простое окно сообщения (в Avalonia нет встроенного MessageBox).</summary>
public sealed class MessageWindow : Window
{
    private readonly CheckBox? _option;

    private MessageWindow(string title, string text, string primary, string? secondary, string? option = null, bool cancelIsDefault = false)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (secondary != null)
        {
            var no = new Button { Content = secondary };
            no.Click += (_, _) => Close(false);
            if (cancelIsDefault)
            {
                // Опасное действие: Enter, Esc и пробел — «Отмена», согласие — только щелчком или с Tab.
                no.IsDefault = no.IsCancel = true;
                Opened += (_, _) => no.Focus();
            }
            buttons.Children.Add(no);
        }
        var yes = new Button { Content = primary, IsDefault = !cancelIsDefault };
        yes.Classes.Add("accent");
        yes.Click += (_, _) => Close(true);
        buttons.Children.Add(yes);

        var body = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 18,
            Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } },
        };
        if (option != null) body.Children.Add(_option = new CheckBox { Content = option });
        body.Children.Add(buttons);
        Content = body;
    }

    /// <summary>Сообщение с галочкой («Больше не спрашивать»): (нажата ли основная кнопка, отмечена ли галочка).</summary>
    public static async Task<(bool Primary, bool Option)> ShowWithOption(Window owner, string title, string text, string option,
        string primary, string secondary)
    {
        var window = new MessageWindow(title, text, primary, secondary, option);
        var result = await window.ShowDialog<bool>(WindowOwner.Visible(owner));
        return (result, window._option?.IsChecked == true);
    }

    /// <summary>Показывает сообщение; true — нажата основная кнопка.</summary>
    public static async Task<bool> Show(Window owner, string title, string text, string primary = "OK", string? secondary = null,
        bool cancelIsDefault = false)
    {
        var window = new MessageWindow(title, text, primary, secondary, cancelIsDefault: cancelIsDefault);
        return await window.ShowDialog<bool>(WindowOwner.Visible(owner));
    }
}

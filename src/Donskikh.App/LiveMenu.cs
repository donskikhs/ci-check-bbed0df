using Avalonia.Controls;

namespace Donskikh.App;

/// <summary>
/// Всплывающее меню, пункты которого собираются при каждом открытии. Отзыв тестера 15.12 на 0.19.1: «нажимаешь — не реагирует».
/// Avalonia не показывает <see cref="MenuFlyout"/>, в котором к моменту щелчка нет ни одного пункта, даже если пункты
/// добавить в Opening: меню считается открытым (IsOpen), но на экране ничего нет — и так при каждом щелчке. Поэтому
/// в меню всегда лежит хотя бы один пункт. Новые меню с пунктами «на лету» — только через этот класс.
/// </summary>
internal static class LiveMenu
{
    public static MenuFlyout Create(Action<MenuFlyout> build)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Nothing());
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            build(menu);
            if (menu.Items.Count == 0) menu.Items.Add(Nothing());
        };
        return menu;
    }

    private static MenuItem Nothing() => new() { Header = L.T("Нет доступных действий"), IsEnabled = false };
}

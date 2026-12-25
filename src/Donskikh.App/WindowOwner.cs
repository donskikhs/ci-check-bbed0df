using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace Donskikh.App;

/// <summary>
/// Окно-хозяин, у которого можно показать другое окно. Avalonia не показывает окно над скрытым хозяином
/// («Cannot show window with non-visible owner») — а главное окно скрыто, пока открыт средний или мини-плеер,
/// и в первые мгновения запуска. Тогда хозяином становится видимое окно программы; если такого нет — главное
/// окно показывается (отчёт тестера 09.12: окно отчёта после сбоя не открылось).
/// </summary>
internal static class WindowOwner
{
    public static Window Visible(Window owner)
    {
        if (owner.IsVisible) return owner;
        if (owner is MainWindow { CompactWindow: { IsVisible: true } compact }) return compact;
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && (desktop.Windows.FirstOrDefault(w => w.IsVisible && w.IsActive) ?? desktop.Windows.FirstOrDefault(w => w.IsVisible)) is { } shown)
            return shown;
        owner.Show();
        return owner;
    }
}

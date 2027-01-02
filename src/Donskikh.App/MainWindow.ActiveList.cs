using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Donskikh.App;

/// <summary>
/// Чьё выделение цветное (как на Mac): у списка, с которым работают, — цвет схемы и тёмный текст, у остальных и в
/// неактивном окне — серая подложка. Кнопки и меню фокус у списка не отнимают: щелчок по «играть» выделение не гасит.
/// </summary>
public partial class MainWindow
{
    private enum ActivePane { None, Sidebar, List, Queue }
    private ActivePane _activePane = ActivePane.Sidebar;
    private bool _windowActive = true;

    private void SetupActiveList()
    {
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (e.Source is not Visual v) return;
            if (v.FindAncestorOfType<TextBox>(true) != null) SetActivePane(ActivePane.None);
            else if (v.FindAncestorOfType<Button>(true) != null) return;
            else if (Inside(TrackGrid, v) || (_selectionList is { } s && Inside(s, v))) SetActivePane(ActivePane.List);
            else if (Inside(QueueList, v)) SetActivePane(ActivePane.Queue);
            else if (Inside(SidebarPanel, v)) SetActivePane(ActivePane.Sidebar);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        Activated += (_, _) => { _windowActive = true; ShowActivePane(); };
        Deactivated += (_, _) => { _windowActive = false; ShowActivePane(); };
    }

    private static bool Inside(Visual area, Visual v) => ReferenceEquals(area, v) || area.IsVisualAncestorOf(v);

    private void SetActivePane(ActivePane pane)
    {
        if (_activePane == pane) return;
        _activePane = pane;
        ShowActivePane();
    }

    private void ShowActivePane()
    {
        void Hot(StyledElement element, ActivePane pane)
        {
            var on = _windowActive && _activePane == pane;
            if (element.Classes.Contains("hot") != on) element.Classes.Set("hot", on);
        }
        Hot(SidebarPanel, ActivePane.Sidebar);
        Hot(TrackGrid, ActivePane.List);
        if (_selectionList != null) Hot(_selectionList, ActivePane.List);
        Hot(QueuePanel, ActivePane.Queue);
    }
}

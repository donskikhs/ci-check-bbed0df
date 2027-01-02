using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Donskikh.App;

/// <summary>Сворачивание разделов боковой панели (Медиатека, Папки, Плейлисты) — как на Mac; запоминается.</summary>
public partial class MainWindow
{
    internal const string SidebarCollapsedSettingKey = "win.sidebar.collapsed";
    private readonly HashSet<string> _collapsedSections = [];

    internal const string SidebarHiddenSettingKey = "win.sidebar.hidden", SidebarWidthSettingKey = "win.sidebar.width";
    private const double SidebarMinWidth = 200, SidebarMaxWidth = 320;

    private void OnToggleSidebar(object? sender, RoutedEventArgs e) => ToggleSidebar();

    internal void ToggleSidebar()
    {
        SidebarPanel.IsVisible = !SidebarPanel.IsVisible;
        var hidden = SidebarPanel.IsVisible ? "0" : "1";
        if (_library != null) _ = _library.Run(r => r.SetSetting(SidebarHiddenSettingKey, hidden));
    }

    /// <summary>Ширина панели — мышью за правую границу (200–320, как на Mac), запоминается.</summary>
    private void SetupSidebarGrip()
    {
        double? from = null;
        var start = 0.0;
        SidebarGrip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(SidebarGrip).Properties.IsLeftButtonPressed) return;
            (from, start) = (SidebarPanel.Width, e.GetPosition(this).X);
            e.Pointer.Capture(SidebarGrip);
            e.Handled = true;
        };
        SidebarGrip.PointerMoved += (_, e) =>
        {
            if (from is { } width) SetSidebarWidth(width + e.GetPosition(this).X - start);
        };
        SidebarGrip.PointerCaptureLost += (_, _) =>
        {
            if (from == null) return;
            from = null;
            var value = SidebarPanel.Width.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
            if (_library != null) _ = _library.Run(r => r.SetSetting(SidebarWidthSettingKey, value));
        };
        SidebarGrip.PointerReleased += (_, e) => e.Pointer.Capture(null);
    }

    internal void SetSidebarWidth(double width) => SidebarPanel.Width = Math.Round(Math.Clamp(width, SidebarMinWidth, SidebarMaxWidth));

    private void RestoreSidebarPanel(string? hidden, string? width)
    {
        SidebarPanel.IsVisible = hidden != "1";
        if (double.TryParse(width, System.Globalization.CultureInfo.InvariantCulture, out var w)) SetSidebarWidth(w);
    }

    private Control? SectionBody(string key) => key switch
    {
        "Library" => LibraryList,
        "Folders" => FoldersSection,
        "Playlists" => PlaylistsSection,
        _ => null,
    };

    private Button? SectionToggle(string key) => key switch
    {
        "Library" => LibraryToggle,
        "Folders" => FoldersToggle,
        "Playlists" => PlaylistsToggle,
        _ => null,
    };

    private void OnToggleSection(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;
        SetSectionCollapsed(key, !_collapsedSections.Contains(key));
        var value = string.Join(',', _collapsedSections.Order());
        if (_library != null) _ = _library.Run(r => r.SetSetting(SidebarCollapsedSettingKey, value));
    }

    internal void SetSectionCollapsed(string key, bool collapsed)
    {
        if (collapsed) _collapsedSections.Add(key); else _collapsedSections.Remove(key);
        if (SectionBody(key) is { } body) body.IsVisible = !collapsed;
        SectionToggle(key)?.Classes.Set("collapsed", collapsed);
    }

    /// <summary>Настройка медиатеки (для проверок).</summary>
    internal Task<string?> LibrarySettingAsync(string key) => _library!.Run(r => r.Setting(key));

    internal bool IsSectionCollapsed(string key) => _collapsedSections.Contains(key);

    /// <summary>Восстановить свёрнутые разделы из настройки.</summary>
    private void RestoreSidebarSections(string? value)
    {
        foreach (var key in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            SetSectionCollapsed(key, true);
    }
}

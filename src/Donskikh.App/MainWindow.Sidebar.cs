using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Donskikh.App;

/// <summary>Сворачивание разделов боковой панели (Медиатека, Папки, Плейлисты) — как на Mac; запоминается.</summary>
public partial class MainWindow
{
    internal const string SidebarCollapsedSettingKey = "win.sidebar.collapsed";
    private readonly HashSet<string> _collapsedSections = [];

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

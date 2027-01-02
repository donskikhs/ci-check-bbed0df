using Donskikh.Core.DJ;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Пункт боковой панели: раздел медиатеки, папка или подпапка.</summary>
public sealed class SidebarNode : INotifyPropertyChanged
{
    private bool _isExpanded, _isPlaying;

    public SidebarNode(string key, string title, string icon, TrackSource source, int? count = null)
    {
        Key = key;
        Title = title;
        Icon = icon;
        Source = source;
        Count = count;
    }

    /// <summary>Постоянный ключ (выбор и раскрытие сохраняются между перезагрузками списка).</summary>
    public string Key { get; }
    public string Title { get; }
    /// <summary>Имя контура значка из ресурсов окна.</summary>
    public string Icon { get; set; }
    public TrackSource Source { get; }
    public int? Count { get; }
    public string CountText => Count is > 0 ? Count.Value.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) : "";
    public List<SidebarNode> Children { get; } = [];

    /// <summary>Корневая папка медиатеки (её можно убрать), а не подпапка (её можно исключить).</summary>
    public long? FolderId => Source switch
    {
        TrackSource.Folder f => f.FolderId,
        TrackSource.Subfolder s => s.FolderId,
        _ => null,
    };

    public string? FolderPathOnDisk { get; init; }
    public long? PlaylistId { get; init; }
    public bool IsSmart { get; init; }
    /// <summary>Корень раздела DJ-программы (синхронизация): Serato, rekordbox, VirtualDJ, iTunes, Traktor.</summary>
    public DJLibrarySync.Source? DJSource { get; set; }
    public bool IsRootFolder => Source is TrackSource.Folder;
    public bool IsUnavailable { get; init; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded != value) { _isExpanded = value; OnChanged(); } }
    }

    /// <summary>Из этого плейлиста играет трек: вместо значка — динамик, название цветом (просьба тестера 28.12).</summary>
    public bool IsPlaying
    {
        get => _isPlaying;
        set { if (_isPlaying != value) { _isPlaying = value; OnChanged(); OnChanged(nameof(ShownIcon)); } }
    }

    public string ShownIcon => _isPlaying ? "IconVolume" : Icon;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

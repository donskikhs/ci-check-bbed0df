using Avalonia.Controls;
using Avalonia.Threading;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>«Расставить hot cue…» в меню списка (Mac 1.1.17): метки на начала частей у выделенных треков.</summary>
public partial class MainWindow
{
    private const string KeyAutoCuesWriteTags = "win.autoCuesWriteTags";

    private void AddAutoCuesItem(ContextMenu menu, IReadOnlyList<Track> tracks)
    {
        AddItem(menu, L.T("Расставить hot cue…"), () => _ = PlaceHotCuesAsync(tracks), enabled: _library != null && tracks.Any(t => !t.IsCueTrack));
        if (menu.Items[^1] is MenuItem item) ToolTip.SetTip(item, L.T("Метки на начала частей трека: вступление, брейк, дроп… Ваши метки не меняются."));
    }

    private async Task PlaceHotCuesAsync(IReadOnlyList<Track> tracks)
    {
        if (await CreateAutoCuesWindowAsync(tracks) is { } window) await window.ShowDialog(WindowOwner.Visible(this));
    }

    internal async Task<AutoCuesWindow?> CreateAutoCuesWindowAsync(IReadOnlyList<Track> tracks)
    {
        if (_library is not { } library) return null;
        // Не задано — как общая настройка «записывать метки в теги»: новым пользователям файлы без спроса не меняются.
        var stored = await library.Run(r => r.Setting(KeyAutoCuesWriteTags));
        var ids = tracks.Select(t => t.Id).ToList();
        return new AutoCuesWindow(ids.Count, stored == null ? _player?.WriteCuesToTags == true : stored == "1",
            value => _ = library.Run(r => r.SetSetting(KeyAutoCuesWriteTags, value ? "1" : "0")),
            async (writeTags, progress, ct) =>
            {
                var report = await AutoCuePlacer.PlaceAsync(library, ids, writeTags, progress,
                    id => Dispatcher.UIThread.InvokeAsync(() => _player?.CuesAddedForAsync(id) ?? Task.CompletedTask), ct, CuesSyncedAsync);
                if (report.Placed > 0)
                {
                    InvalidateRowCues();
                    StatusText.Text = L.F("Поставлено меток: {0}, треков: {1}.", report.Placed, report.TracksWithNewCues); // и после «Отмены»
                }
                return report;
            });
    }
}

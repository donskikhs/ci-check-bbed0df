using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Копировать / вырезать / вставить треки (Ctrl+C, Ctrl+X, Ctrl+V) — как на Mac: копируются файлы (вставляются
/// в Проводник, Telegram, почту) и их пути текстом; «вырезать» в плейлисте убирает записи из плейлиста; вставка
/// в открытый плейлист добавляет треки в конец, в остальных списках — добавляет файлы в медиатеку.
/// </summary>
public partial class MainWindow
{
    private bool HandleClipboardKeys(KeyEventArgs e)
    {
        if (e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Meta)) return false;
        switch (e.Key)
        {
            case Key.C: _ = CopySelectionAsync(); return true;
            case Key.X: _ = CutSelectionAsync(); return true;
            case Key.V: _ = PasteAsync(); return true;
            default: return false;
        }
    }

    private List<TrackRow> SelectedRows() => TrackGrid.SelectedItems.OfType<TrackRow>().ToList();

    internal async Task<int> CopySelectionAsync(IReadOnlyList<TrackRow>? selected = null)
    {
        var rows = selected ?? SelectedRows();
        if (rows.Count == 0 || Clipboard is not { } clipboard) return 0;
        var data = new DataTransfer();
        var text = new DataTransferItem();
        text.Set(DataFormat.Text, string.Join(Environment.NewLine, rows.Select(r => r.Track.FilePath)));
        data.Add(text);
        foreach (var t in rows.Select(r => r.Track).Where(t => !t.IsCueTrack && !t.IsMissing).DistinctBy(t => t.FilePath).Take(500))
        {
            if (await StorageProvider.TryGetFileFromPathAsync(t.FilePath) is { } file)
            {
                var item = new DataTransferItem();
                item.SetFile(file);
                data.Add(item);
            }
        }
        await clipboard.SetDataAsync(data);
        StatusText.Text = L.F("Скопировано: {0}", Plural(rows.Count, "трек", "трека", "треков"));
        return rows.Count;
    }

    internal async Task CutSelectionAsync(IReadOnlyList<TrackRow>? selected = null)
    {
        var rows = selected ?? SelectedRows();
        if (await CopySelectionAsync(rows) == 0) return;
        if (_source is not TrackSource.Playlist || IsSmartSource()) return; // вырезать можно только из обычного плейлиста
        var entries = rows.Where(r => r.EntryId != null).Select(r => r.EntryId!.Value).ToList();
        if (entries.Count > 0) await ChangePlaylistsAsync(r => r.RemovePlaylistEntries(entries));
    }

    internal async Task PasteAsync()
    {
        if (Clipboard is not { } clipboard || _library == null) return;
        var paths = new List<string>();
        if (await clipboard.TryGetFilesAsync() is { } files)
            paths.AddRange(files.Select(f => f.TryGetLocalPath()).OfType<string>());
        if (paths.Count == 0 && await clipboard.TryGetTextAsync() is { } text)
            paths.AddRange(text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                // Сетевые пути из текста не трогаем: проверка «есть ли файл» уже обращалась бы к чужому серверу (аудит 01.12).
                .Select(p => p.Trim('"')).Where(p => Path.IsPathRooted(p) && !StartupOptions.IsNetworkPath(p) && (File.Exists(p) || Directory.Exists(p))));
        if (paths.Count == 0) return;
        var ids = await ImportDroppedAsync(paths);
        if (ids.Count > 0 && _source is TrackSource.Playlist(var pid) && !IsSmartPlaylist(pid)) await AddToPlaylistAsync(pid, ids);
    }
}

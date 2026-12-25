using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Donskikh.Core;
using Donskikh.Core.Database;

namespace Donskikh.App;

/// <summary>
/// Перенос медиатеки на другой компьютер: «Сохранить медиатеку в файл…» (копия базы: треки, метки, анализ, плейлисты,
/// история, настройки; музыка не копируется), на новом компьютере — «Открыть медиатеку из файла…» (через проверенное
/// восстановление из копии) и «Указать новое место папки…» для папок, которые теперь лежат по другому пути.
/// </summary>
public partial class MainWindow
{
    private static readonly FilePickerFileType LibraryFileType = new(L.T("Медиатека DONSKIKH")) { Patterns = ["*.donskikhlibrary"] };

    private void AddTransferMenu(ItemCollection menu)
    {
        var transfer = new MenuItem { Header = L.T("Перенос на другой компьютер") };
        var save = new MenuItem { Header = L.T("Сохранить медиатеку в файл…") };
        save.Click += async (_, _) => await ExportLibraryAsync();
        var open = new MenuItem { Header = L.T("Открыть медиатеку из файла…") };
        open.Click += async (_, _) => await ImportLibraryAsync();
        transfer.Items.Add(save);
        transfer.Items.Add(open);
        menu.Add(transfer);
    }

    private async Task ExportLibraryAsync()
    {
        if (_library == null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Сохранить медиатеку в файл…"), DefaultExtension = "donskikhlibrary",
            SuggestedFileName = $"DONSKIKH-{DateTime.Now:yyyy-MM-dd}.donskikhlibrary", FileTypeChoices = [LibraryFileType],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            await ExportLibraryToAsync(path);
            await MessageWindow.Show(this, L.T("Перенос на другой компьютер"),
                L.F("Медиатека сохранена: {0}\n\nНа другом компьютере: «Меню» → «Перенос на другой компьютер» → «Открыть медиатеку из файла…». Музыку перенесите отдельно; если папки там лежат по другому пути — щёлкните папку правой кнопкой → «Указать новое место папки…».", Path.GetFileName(path)));
        }
        catch (Exception ex) when (ex is LibraryBackup.BackupException or IOException or UnauthorizedAccessException)
        {
            await MessageWindow.Show(this, L.T("Медиатека не сохранена"), ex.Message);
        }
    }

    /// <summary>Копия базы в файл (через резервную копию — целостная, без остановки плеера).</summary>
    internal async Task ExportLibraryToAsync(string path)
    {
        var backup = await _library!.Run(r => LibraryBackup.Create(r.Database, LibraryBackup.ManualKind));
        File.Copy(backup, path, overwrite: true);
        AppLog.Info($"Медиатека сохранена для переноса: {Path.GetFileName(path)}");
    }

    private async Task ImportLibraryAsync()
    {
        if (_library == null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Открыть медиатеку из файла…"), AllowMultiple = false, FileTypeFilter = [LibraryFileType],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        if (!await MessageWindow.Show(this, L.T("Открыть медиатеку из файла…"),
                L.T("Текущая медиатека этого компьютера будет заменена медиатекой из файла (перед этим плеер сохранит её резервную копию). Плеер перезапустится."),
                primary: L.T("Заменить и перезапустить"), secondary: L.T("Отмена"))) return;
        try
        {
            ScheduleLibraryImport(path);
            Restart();
        }
        catch (Exception ex) when (ex is LibraryBackup.BackupException or IOException or UnauthorizedAccessException)
        {
            await MessageWindow.Show(this, L.T("Медиатека не открыта"), ex.Message + "\n\n" + L.T("Медиатека не изменилась."));
        }
    }

    /// <summary>Файл копируется к резервным копиям (флешку можно вынуть), проверяется и ставится на восстановление при запуске.</summary>
    internal void ScheduleLibraryImport(string path)
    {
        var dbPath = _library!.Path;
        var dir = LibraryBackup.DirectoryFor(dbPath);
        Directory.CreateDirectory(dir);
        var local = Path.Combine(dir, $"library-{DateTime.Now:yyyyMMdd-HHmmss}-import.sqlite");
        File.Copy(path, local, overwrite: true);
        try { LibraryBackup.ScheduleRestore(dbPath, local); }
        catch { File.Delete(local); throw; }
        AppLog.Info($"Медиатека из файла будет открыта при запуске: {Path.GetFileName(path)}");
    }

    /// <summary>Папка теперь по другому пути (другой диск или компьютер) — указать новое место; треки сохраняют всё своё.</summary>
    private async Task RelocateFolderAsync(long folderId, string title)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.F("Где теперь папка «{0}»?", title), AllowMultiple = false,
        });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path) return;
        await RelocateFolderToAsync(folderId, path);
    }

    internal async Task<int> RelocateFolderToAsync(long folderId, string path)
    {
        var moved = 0;
        try
        {
            if (!await ProtectedChangeAsync(r => moved = r.RelocateFolder(folderId, path))) return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            AppLog.Warn($"Папка не перенесена: {ex.Message}");
            await MessageWindow.Show(this, L.T("Папка не перенесена"), ex.Message);
            return 0;
        }
        AppLog.Info($"Папка перенесена: треков {moved}");
        StatusText.Text = L.F("Папка перенесена: {0}", Plural(moved, "трек", "трека", "треков"));
        await RescanAsync([folderId], L.T("перенос папки"));
        return moved;
    }
}

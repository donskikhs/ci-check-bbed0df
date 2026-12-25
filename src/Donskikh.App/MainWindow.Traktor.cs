using Avalonia.Platform.Storage;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>Синхронизация с Traktor (Mac 1.1.17; только чтение): плейлисты с папками и рейтинг из <c>collection.nml</c>.</summary>
public partial class MainWindow
{
    internal const string KeyTraktorSource = "win.traktorSource";

    /// <summary>«Документы» (бывают в OneDrive — поэтому через систему). Только Windows: вне неё сами ничего не ищем.</summary>
    internal static Func<string?> TraktorDocuments { get; set; } = () =>
        OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) : null;

    /// <summary>
    /// Меню: выбранный раньше или найденный в «Документах» источник предлагается в окне — там же выбор другой папки или
    /// файла. «Синхронизировать снова» (<paramref name="again"/>) берёт запомненный без вопроса, как на Mac.
    /// </summary>
    internal async Task SyncTraktorAsync(bool again = false)
    {
        if (_library == null) return;
        var saved = await _library.Run(r => r.Setting(KeyTraktorSource));
        var documents = TraktorDocuments();
        var (source, file) = await Task.Run(() =>
        {
            foreach (var candidate in new[] { saved, TraktorLibrary.FindIn(documents) })
                if (!string.IsNullOrEmpty(candidate) && TraktorLibrary.Collection(candidate) is { } found) return (candidate, found);
            return ((string?)null, (string?)null);
        });
        if (!again || source == null || source != saved)
        {
            source = await TraktorSourceWindow.Ask(this, file) switch
            {
                TraktorSourceWindow.Choice.Found => source,
                TraktorSourceWindow.Choice.Folder => await PickTraktorFolderAsync(source ?? documents),
                TraktorSourceWindow.Choice.File => await PickTraktorFileAsync(file == null ? documents : Path.GetDirectoryName(file)),
                _ => null,
            };
        }
        if (source != null) await SyncTraktorFromAsync(source);
    }

    /// <summary>Синхронизация из выбранного. Запоминается всё, кроме «здесь нет Traktor»: недописанный файл — выбор верный.</summary>
    internal async Task SyncTraktorFromAsync(string source)
    {
        bool? right = null;
        await ApplySyncAsync(DJLibrarySync.Source.Traktor, ct =>
        {
            try
            {
                var library = TraktorLibrary.Read(source, ct);
                right = true;
                return library;
            }
            catch (DJLibrarySync.SyncException ex)
            {
                right = ex.Damaged;
                throw;
            }
        });
        if (_library == null || right == null || _closing) return;
        await _library.Run(r =>
        {
            if (right.Value) r.SetSetting(KeyTraktorSource, source);
            else if (r.Setting(KeyTraktorSource) == source) r.SetSetting(KeyTraktorSource, "");
        });
    }

    private async Task<IStorageFolder?> TraktorStartAsync(string? start) =>
        string.IsNullOrEmpty(start) ? null : await StorageProvider.TryGetFolderFromPathAsync(start);

    private async Task<string?> PickTraktorFolderAsync(string? start)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("Синхронизация с Traktor: выберите папку Native Instruments (обычно Документы → Native Instruments)"),
            SuggestedStartLocation = await TraktorStartAsync(start),
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private async Task<string?> PickTraktorFileAsync(string? start)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Синхронизация с Traktor: выберите файл collection.nml"),
            FileTypeFilter = [new FilePickerFileType("Traktor nml") { Patterns = ["*.nml"] }],
            SuggestedStartLocation = await TraktorStartAsync(start),
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }
}

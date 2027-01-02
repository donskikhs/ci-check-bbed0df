using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Donskikh.Core;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>DJ: панель меток и петель, клавиши меток, выгрузка и синхронизация с DJ-программами (пункты — в строке меню, MainWindow.MenuBar.cs).</summary>
public partial class MainWindow
{
    private const string KeyCuePads = "win.cuePads", KeySeratoFolder = "win.djsync.serato";
    private CuePadsPanel? _cuePads;

    internal CuePadsPanel? CuePads => _cuePads;

    private void SetupDJ()
    {
        if (_player == null) return;
        _ = LoadCuePadsSettingAsync();
        _ = SetupControllerAsync();
    }

    private async Task LoadCuePadsSettingAsync()
    {
        if (_library == null) return;
        // Отчёт тестера 02.12 («не вижу метки»): панель меток и петель видна по умолчанию; скрыть — «Вид → Метки и петли».
        if (await _library.Run(r => r.Setting(KeyCuePads)) != "0") ShowCuePads(true);
    }

    internal void ShowCuePads(bool show)
    {
        if (_player == null) return;
        if (show && _cuePads == null)
        {
            _cuePads = new CuePadsPanel(_player, (title, value) => InputWindow.Ask(this, title, L.T("Имя:"), value, L.T("Сохранить")));
            _cuePads.Fit(PlayerBar.Bounds.Width);
            // Узкое окно: панель меток прокручивается вбок, а не обрезается (сохранённые петли были не видны).
            CuePadsHost.Child = new ScrollViewer
            {
                Content = _cuePads, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            };
        }
        else if (!show && _cuePads != null)
        {
            _cuePads.Detach();
            CuePadsHost.Child = null;
            _cuePads = null;
        }
        CuePadsHost.IsVisible = show;
        CuePadsButton.IsChecked = show;
        _ = _library?.Run(r => r.SetSetting(KeyCuePads, show ? "1" : "0"));
    }

    /// <summary>Клавиши панели меток (пока она открыта): 1–8 — метки (Shift — удалить), I/O — начало/конец петли, L — петля, −/= — ½ и ×2.</summary>
    private bool HandleCueKeys(KeyEventArgs e)
    {
        if (_cuePads == null || _player == null) return false;
        var digit = e.Key is >= Key.D1 and <= Key.D8 ? e.Key - Key.D1 : e.Key is >= Key.NumPad1 and <= Key.NumPad8 ? e.Key - Key.NumPad1 : -1;
        if (digit >= 0 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            if (e.KeyModifiers == KeyModifiers.Shift) _player.DeleteCue(CueKind.Hot, digit); else _player.TriggerHotCue(digit);
            return true;
        }
        if (e.KeyModifiers != KeyModifiers.None) return false;
        switch (e.Key)
        {
            case Key.I: _player.MarkLoopIn(); return true;
            case Key.O: _player.MarkLoopOut(); return true;
            case Key.L: _player.ToggleLoop(); return true;
            // Beat Jump: [ и ] (в русской раскладке — Х и Ъ, те же клавиши).
            case Key.OemOpenBrackets: _player.BeatJump(-_player.BeatJumpBeats); return true;
            case Key.OemCloseBrackets: _player.BeatJump(_player.BeatJumpBeats); return true;
            case Key.OemMinus or Key.Subtract: _player.ResizeLoop(0.5); return true;
            case Key.OemPlus or Key.Add: _player.ResizeLoop(2); return true;
            default: return false;
        }
    }

    // ── Выгрузка ─────────────────────────────────────────────────────────────

    private string AppVersion => typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";

    private async Task ExportRekordboxAsync()
    {
        if (_library == null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Экспорт для rekordbox"), SuggestedFileName = "DONSKIKH-rekordbox.xml", DefaultExtension = "xml",
            FileTypeChoices = [new FilePickerFileType("rekordbox xml") { Patterns = ["*.xml"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            var version = AppVersion;
            var snapshot = await _library.Run(r => DJLibrarySnapshot.Make(r));
            await File.WriteAllTextAsync(path, RekordboxXml.Encode(snapshot, version), new System.Text.UTF8Encoding(false));
            var cueCount = snapshot.Cues.Values.Sum(c => c.Count);
            var message = L.F("Треков: {0}, меток и петель: {1}, плейлистов: {2}.\n\n", snapshot.Tracks.Count, cueCount, snapshot.PlaylistCount) +
                          L.T("В rekordbox: Настройки → Дополнительно → База данных → rekordbox xml — выберите этот файл. Плейлисты появятся в разделе «rekordbox xml» слева; перетащите их в коллекцию.");
            if (snapshot.SkippedCueTracks > 0) message += L.F("\n\nТреки из CUE-образов ({0}) пропущены: rekordbox не умеет ссылаться на часть файла.", snapshot.SkippedCueTracks);
            AppLog.Info($"Экспорт для rekordbox: {snapshot.Tracks.Count} треков, {cueCount} меток, {snapshot.PlaylistCount} плейлистов");
            await MessageWindow.Show(this, L.T("Экспорт для rekordbox готов"), message);
        }
        catch (Exception ex)
        {
            AppLog.Error("Экспорт для rekordbox не выполнен", ex);
            await MessageWindow.Show(this, L.T("Экспорт не выполнен"), ex.Message);
        }
    }

    private async Task ExportSeratoAsync()
    {
        if (_library == null) return;
        var start = await SuggestedSeratoFolderAsync();
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("Экспорт в Serato DJ: выберите папку _Serato_ (обычно Музыка → _Serato_)"),
            SuggestedStartLocation = start == null ? null : await StorageProvider.TryGetFolderFromPathAsync(start),
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } folder) return;
        try
        {
            var snapshot = await _library.Run(r => DJLibrarySnapshot.Make(r, includeWholeLibrary: false));
            var crates = SeratoCrates.Crates(snapshot);
            var conflicts = SeratoCrates.Conflicts(crates, folder);
            if (conflicts.Count > 0 && !await MessageWindow.Show(this, L.T("Заменить crates в Serato?"),
                    L.F("Crates с такими же именами уже есть: {0}. Перед заменой они будут скопированы в папку «DONSKIKH backup» рядом с Subcrates.", conflicts.Count),
                    L.T("Заменить"), L.T("Отмена"))) return;
            var writeCues = snapshot.Cues.Count > 0 && await MessageWindow.Show(this, L.T("Метки и петли"),
                L.T("Записать метки и петли в теги файлов (MP3, FLAC)? Serato их покажет. Звук файлов не меняется."), L.T("Записать"), L.T("Не записывать"));
            var (written, backedUp) = SeratoCrates.Write(crates, folder);
            var message = L.F("Crates: {0}. Закройте и снова откройте Serato DJ, чтобы увидеть их.", written);
            if (backedUp > 0) message += L.F("\nПрежние crates сохранены в «DONSKIKH backup»: {0}.", backedUp);
            if (writeCues)
            {
                var (ok, failed, disputed) = await WriteSeratoCuesAsync(_library, snapshot, CuesSyncedAsync);
                message += L.F("\n\nМетки записаны в файлы: {0}.", ok) + (failed > 0 ? L.F(" Не удалось: {0} (формат без поддержки или нет доступа).", failed) : "");
                if (disputed > 0) message += "\n" + L.F("Метки изменены и в Serato, и в плеере: {0}. Файлы не тронуты — откройте трек и нажмите «≠» у меток.", disputed);
            }
            if (snapshot.SkippedCueTracks > 0) message += L.F("\n\nТреки из CUE-образов ({0}) пропущены: Serato не умеет ссылаться на часть файла.", snapshot.SkippedCueTracks);
            await _library.Run(r => r.SetSetting(KeySeratoFolder, folder));
            AppLog.Info($"Экспорт в Serato: {written} crates, прежних {backedUp}");
            await MessageWindow.Show(this, L.T("Экспорт в Serato готов"), message);
        }
        catch (Exception ex)
        {
            AppLog.Error("Экспорт в Serato не выполнен", ex);
            await MessageWindow.Show(this, L.T("Экспорт не выполнен"), ex.Message);
        }
    }

    /// <summary>Панель звучащего трека держит свою копию меток: пришедшее из файла и спор она должна увидеть.</summary>
    private Task CuesSyncedAsync(long trackId, CueMerge? merge) => _player?.CuesSyncedAsync(trackId, merge) ?? Task.CompletedTask;

    /// <summary>Тем же путём, что панель меток: сначала забираются новые метки Serato из файла, иначе запись стёрла бы их.</summary>
    internal static async Task<(int Written, int Failed, int Disputed)> WriteSeratoCuesAsync(LibraryService library, DJLibrarySnapshot snapshot,
        Func<long, CueMerge?, Task>? synced = null)
    {
        int written = 0, failed = 0, disputed = 0;
        foreach (var track in snapshot.Tracks)
        {
            if (!snapshot.Cues.TryGetValue(track.Id, out var cues) || cues.Count == 0) continue;
            if (!SeratoTags.CanWrite(track.FilePath)) { failed++; continue; }
            try
            {
                var merge = await SeratoCueSync.WriteAsync(library, track).ConfigureAwait(false);
                if (merge?.Dispute != null) disputed++; else written++;
                if (synced != null) await synced(track.Id, merge).ConfigureAwait(false);
            }
            catch (Exception ex) { failed++; AppLog.Warn($"Метки не записаны в файл трека #{track.Id}: {ex.Message}"); }
        }
        return (written, failed, disputed);
    }

    private async Task<string?> SuggestedSeratoFolderAsync()
    {
        var saved = _library == null ? null : await _library.Run(r => r.Setting(KeySeratoFolder));
        if (saved != null && Directory.Exists(saved)) return saved;
        var music = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "_Serato_");
        return Directory.Exists(music) ? music : null;
    }

    // ── Синхронизация ────────────────────────────────────────────────────────

    private async Task SyncSeratoAsync()
    {
        var start = await SuggestedSeratoFolderAsync();
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("Синхронизация с Serato: выберите папку _Serato_ (обычно Музыка → _Serato_)"),
            SuggestedStartLocation = start == null ? null : await StorageProvider.TryGetFolderFromPathAsync(start),
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } folder) return;
        await ApplySyncAsync(DJLibrarySync.Source.Serato, ct => DJLibrarySync.Serato(folder, ct));
        _ = _library?.Run(r => r.SetSetting(KeySeratoFolder, folder));
    }

    private async Task SyncRekordboxAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Синхронизация с rekordbox: выгрузка коллекции (в rekordbox: Файл → Экспортировать коллекцию в формате xml)"),
            FileTypeFilter = [new FilePickerFileType("rekordbox xml") { Patterns = ["*.xml"] }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        await ApplySyncAsync(DJLibrarySync.Source.Rekordbox, ct => DJLibrarySync.Rekordbox(File.ReadAllText(path), ct));
    }

    /// <summary>VirtualDJ (Mac 1.1.13): папка «VirtualDJ» — обычно «Документы → VirtualDJ» или «AppData\\Local\\VirtualDJ».</summary>
    private async Task SyncVirtualDJAsync()
    {
        var saved = _library == null ? null : await _library.Run(r => r.Setting("win.virtualdjFolder"));
        var start = new[] { saved, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VirtualDJ"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VirtualDJ") }
            .FirstOrDefault(p => p != null && Directory.Exists(p));
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("Синхронизация с VirtualDJ: выберите папку VirtualDJ (обычно Документы → VirtualDJ)"),
            SuggestedStartLocation = start == null ? null : await StorageProvider.TryGetFolderFromPathAsync(start),
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } folder) return;
        await ApplySyncAsync(DJLibrarySync.Source.VirtualDJ, ct => DJLibrarySync.VirtualDJ(folder, ct));
        _ = _library?.Run(r => r.SetSetting("win.virtualdjFolder", folder));
    }

    /// <summary>iTunes (Mac 1.1.13, «Музыка»): файл «iTunes Library.xml» — обычно «Музыка → iTunes».</summary>
    private async Task SyncITunesAsync()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "iTunes");
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Синхронизация с iTunes: файл «iTunes Library.xml» (обычно Музыка → iTunes)"),
            FileTypeFilter = [new FilePickerFileType("iTunes Library.xml") { Patterns = ["*.xml"] }],
            SuggestedStartLocation = Directory.Exists(folder) ? await StorageProvider.TryGetFolderFromPathAsync(folder) : null,
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        await ApplySyncAsync(DJLibrarySync.Source.ITunes, ct => DJLibrarySync.ITunesXml(File.ReadAllText(path), ct));
    }

    /// <summary>
    /// Синхронизация (только чтение файлов программы): меняются только плейлисты, созданные синхронизацией;
    /// пропавшие в программе убираются после вопроса «Оставить / Убрать» (как на Mac 1.1.9). Закрытие окна отменяет
    /// чтение и запись; запись — одна транзакция, поэтому наполовину ничего не остаётся.
    /// </summary>
    private async Task ApplySyncAsync(DJLibrarySync.Source source, Func<CancellationToken, DJLibrarySync.Library> read)
    {
        if (_library == null) return;
        var ct = _closeScans.Token;
        try
        {
            var library = await Task.Run(() => read(ct), ct);
            ct.ThrowIfCancellationRequested(); // окно закрылось за время чтения: очереди медиатеки уже нет
            var result = await _library.Run(r => DJLibrarySync.Synchronize(r, library, source, ct));
            if (_closing) return;
            var report = result.Report;
            AppLog.Info($"Синхронизация {source.Key()}: плейлистов {report.Playlists}, создано {report.Created}, найдено {report.Found}, " +
                        $"недоступно {report.Unavailable}, рейтингов {report.Rated}, разных оценок у одного трека {report.RatingConflicts}, нет в программе {result.Stale.Count}");
            await ReloadAsync();
            if (result.Stale.Count > 0)
            {
                var names = string.Join("\n", result.Stale.Take(12).Select(x => "• " + x.Name)) + (result.Stale.Count > 12 ? "\n…" : "");
                var remove = await MessageWindow.Show(this, L.F("Синхронизация с {0}", source.RootName()),
                    L.F("Этих плейлистов больше нет в {0}:\n\n{1}\n\nУбрать их из плеера? Треки останутся в медиатеке; ваши плейлисты, вложенные в них, сохранятся.",
                        source.RootName(), names),
                    primary: L.T("Убрать"), secondary: L.T("Оставить"));
                if (remove)
                    report.Removed = await _library.Run(r => DJLibrarySync.RemoveStale(r, source, result.Stale.Select(x => x.Key)));
                await ReloadAsync();
            }
            var text = report.Describe() + (result.Legacy != null ? "\n\n" + L.F("Прежняя папка синхронизации осталась у вас как «{0}».", result.Legacy) : "");
            await MessageWindow.Show(this, L.F("Синхронизация с {0} завершена", source.RootName()), text);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            AppLog.Info($"Синхронизация {source.Key()} отменена: окно закрывается, ничего не изменено");
        }
        catch (Exception ex)
        {
            AppLog.Error($"Синхронизация {source.Key()} не выполнена", ex);
            if (_closing) return;
            await MessageWindow.Show(this, L.F("Синхронизация с {0} не выполнена", source.RootName()), ex.Message);
        }
    }

    // ── Разделы DJ-программ в боковой панели (как на Mac) ─────────────────────

    private Dictionary<long, DJLibrarySync.Source> _djRoots = [];

    /// <summary>Корни зеркал синхронизации: id плейлиста → программа.</summary>
    private static Dictionary<long, DJLibrarySync.Source> ReadDJRoots(Donskikh.Core.Database.LibraryRepository r)
    {
        var roots = new Dictionary<long, DJLibrarySync.Source>();
        foreach (var source in Enum.GetValues<DJLibrarySync.Source>())
            if (DJLibrarySync.Ownership.FromJson(r.Setting(DJLibrarySync.OwnedKey(source))).Root is { } root) roots[root] = source;
        return roots;
    }

    /// <summary>Разделы программ — после своих плейлистов, со значком синхронизации и меню «Синхронизировать снова / Убрать раздел».</summary>
    private List<SidebarNode> OrderDJSections(List<SidebarNode> top)
    {
        foreach (var node in top)
            if (node.PlaylistId is { } id && _djRoots.TryGetValue(id, out var source))
            {
                node.DJSource = source;
                node.Icon = "IconRefresh";
            }
        return top.Where(n => n.DJSource == null).Concat(top.Where(n => n.DJSource != null).OrderBy(n => n.DJSource)).ToList();
    }

    private Task ResyncDJAsync(DJLibrarySync.Source source) => source switch
    {
        DJLibrarySync.Source.Serato => SyncSeratoAsync(),
        DJLibrarySync.Source.Rekordbox => SyncRekordboxAsync(),
        DJLibrarySync.Source.VirtualDJ => SyncVirtualDJAsync(),
        DJLibrarySync.Source.Traktor => SyncTraktorAsync(again: true),
        _ => SyncITunesAsync(),
    };

    internal async Task RemoveDJSectionAsync(DJLibrarySync.Source source, bool ask = true)
    {
        if (_library == null) return;
        if (ask && !await MessageWindow.Show(this, L.F("Убрать раздел «{0}»?", source.RootName()),
                L.F("Плейлисты, созданные синхронизацией с {0}, будут убраны из плеера. Треки останутся в медиатеке, в самой программе ничего не изменится, ваши плейлисты внутри сохранятся. Следующая синхронизация создаст раздел заново.", source.RootName()),
                primary: L.T("Убрать"), secondary: L.T("Отмена")))
            return;
        string? kept = null;
        await ChangeAsync(r => kept = DJLibrarySync.RemoveSection(r, source));
        StatusText.Text = kept != null ? L.F("Раздел убран; ваши треки остались в «{0}».", kept) : L.F("Раздел «{0}» убран.", source.RootName());
    }
}

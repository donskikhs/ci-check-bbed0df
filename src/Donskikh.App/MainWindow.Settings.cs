using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Окно «Настройки» (0.21.0, как <c>SettingsView</c> на Mac): открытие (Ctrl+, и «Меню ▾ → Настройки…»), размер текста
/// в списке, прокрутка к играющему треку, цветовая схема на ходу и всё, что вкладкам нужно от главного окна.
/// </summary>
public partial class MainWindow
{
    internal static readonly KeyGesture SettingsGesture = new(Key.OemComma, KeyModifiers.Control);
    private SettingsWindow? _settingsWindow;

    internal SettingsWindow? SettingsWindowInstance => _settingsWindow;

    /// <summary>Открыть «Настройки» (одно окно; уже открыто — на передний план и на нужную вкладку).</summary>
    internal void OpenSettings() => OpenSettings(null);

    internal void OpenSettings(SettingsWindow.Tab? tab)
    {
        if (_player == null || _library == null) return;
        if (_settingsWindow is not { IsVisible: true })
        {
            _settingsWindow = new SettingsWindow(this);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show(WindowOwner.Visible(this));
        }
        else _settingsWindow.Activate();
        if (tab is { } t) _settingsWindow.Select(t);
        AppLog.Info($"Настройки открыты{(tab is { } x ? $": {x}" : "")}");
    }

    /// <summary>Ctrl+, — «Настройки…» (как ⌘, на Mac); ловится до таблицы и поиска.</summary>
    private void SetupSettingsShortcut()
    {
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!SettingsGesture.Matches(e)) return;
            e.Handled = true;
            OpenSettings();
        }, RoutingStrategies.Tunnel);
        ApplyListTextSize(UiSettings.Load().ListTextSizeClamped);
    }

    // ── Основные ──────────────────────────────────────────────────────────────

    internal Task ChangeLanguageFromSettingsAsync(string code)
    {
        // Вернули язык, который сейчас на экране, — перезапуск не нужен, но выбор «на потом» отменяется.
        if (code == L.Current) { (UiSettings.Load() with { Language = code }).Save(); return Task.CompletedTask; }
        return ChangeLanguageAsync(code);
    }

    internal void RestartNow() => Restart();

    /// <summary>
    /// Цветовая схема сразу (как на Mac): цвета приложения меняются на ходу — окна настроек, эквалайзера, меню, кнопки
    /// и выделение берут новые; элементы главного окна с постоянными цветами обновятся после перезапуска.
    /// </summary>
    internal void ApplyThemeLive(ThemeSettings theme)
    {
        (UiSettings.Load() with { Theme = theme }).Save();
        if (Application.Current is { } app) theme.Apply(app.Resources);
        UpdateAutomixButton();
        AppLog.Info($"Цветовая схема: {theme.Preset}/{theme.AccentId}/{theme.Background}");
    }

    /// <summary>Размер текста в списке треков (11 / 13 / 15 / 17): шрифт таблицы и высота строк.</summary>
    internal void ApplyListTextSize(int size)
    {
        TrackGrid.FontSize = size;
        TrackGrid.RowHeight = Math.Round(size * 2.0);
    }

    internal void SetListTextSize(int size)
    {
        (UiSettings.Load() with { ListTextSize = size }).Save();
        ApplyListTextSize(size);
        AppLog.Info($"Размер текста в списке: {size}");
    }

    /// <summary>
    /// Показать строку играющего трека по настройке «Играющий трек в списке»: в центре, только если не виден, не
    /// прокручивать. Центр — две прокрутки: строка на полэкрана ниже, затем на полэкрана выше оказываются у края.
    /// </summary>
    internal void ScrollToPlaying(object row)
    {
        var mode = UiSettings.Load().FollowPlaying;
        if (mode == UiSettings.FollowOff) return;
        if (row is TrackRow shown && IsInCollapsedGroup(shown)) return; // свернули — не раскрываем
        // С разделами — без «центра»: соседняя строка могла бы раскрыть свёрнутый раздел.
        if (mode != UiSettings.FollowCenter || _shownGroups.Count > 0 || _visible.Count == 0 || TrackGrid.RowHeight <= 0)
        {
            TrackGrid.ScrollIntoView(row, null);
            return;
        }
        var index = _visible.IndexOf((TrackRow)row);
        if (index < 0) { TrackGrid.ScrollIntoView(row, null); return; }
        var half = Math.Max(0, (int)(TrackGrid.Bounds.Height / TrackGrid.RowHeight / 2) - 1);
        TrackGrid.ScrollIntoView(_visible[Math.Min(_visible.Count - 1, index + half)], null);
        TrackGrid.ScrollIntoView(_visible[Math.Max(0, index - half)], null);
        TrackGrid.ScrollIntoView(row, null);
    }

    /// <summary>«Проигрыватель по умолчанию»: параметры Windows «Приложения по умолчанию» (файлы не меняются).</summary>
    internal static void OpenDefaultAppsSettings()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Error("Не открылись «Приложения по умолчанию»", ex); }
    }

    // ── Воспроизведение ──────────────────────────────────────────────────────

    internal Task<string> LoudnessStatsFromSettingsAsync() => LoudnessStatsAsync();

    internal bool CuePadsShown => _cuePads != null;

    // ── Автосведение ─────────────────────────────────────────────────────────

    internal AutomixSettingsPanel CreateAutomixPanel()
    {
        var library = _library!;
        return new AutomixSettingsPanel(_player!,
            () => library.Run(r => r.AnalysisCounts()),
            () => _analysis?.AnalyzePending(),
            () => _autoAnalyze,
            value =>
            {
                _autoAnalyze = value;
                _ = library.Run(r => r.SetSetting(AutoAnalyzeSettingKey, value ? "1" : "0"));
                if (value) StartAnalysisIfEnabled();
            })
        { ArrangeQueue = ArrangeQueueAsync, QualityDuringAnalysis = (() => _qualityDuringAnalysis, SetQualityDuringAnalysis) };
    }

    // ── Контроллер ───────────────────────────────────────────────────────────

    internal bool ControllerEnabled => _controllerEnabled;

    internal void SetControllerEnabled(bool value)
    {
        if (_controllerEnabled == value) return;
        _controllerEnabled = value;
        _ = _library?.Run(r => r.SetSetting(KeyController, value ? "1" : "0"));
        if (value) StartController(); else StopController();
        AppLog.Info($"Контроллер: {(value ? "включён" : "выключен")}");
    }

    internal string ControllerStatus => !_controllerEnabled ? L.T("Выключено")
        : _controller?.ConnectedName is { } name ? L.F("Подключён: {0}", name) : L.T("Контроллер не найден — подключите DDJ-XP2 по USB");

    internal void OpenMidiMapping()
    {
        SetControllerEnabled(true);
        ShowSingle(ref _midiWindow, () => new MidiMappingWindow(this));
    }

    // ── Медиатека ────────────────────────────────────────────────────────────

    internal sealed record LibrarySummary(
        IReadOnlyList<(long Id, string Path, int Tracks)> Folders, IReadOnlyList<string> Excluded,
        int Tracks, int Playlists, int Missing, int Hidden, string DatabasePath);

    internal async Task<LibrarySummary> LibrarySummaryAsync()
    {
        var library = _library!;
        var all = _all;
        var (folders, excluded, hidden) = await library.Run(r => (r.Folders(), r.ExcludedPaths(), r.HiddenTracks().Count));
        var counts = all.Where(t => t.FolderId != null).GroupBy(t => t.FolderId!.Value).ToDictionary(g => g.Key, g => g.Count());
        return new LibrarySummary(
            folders.Select(f => (f.Id, f.Path, counts.GetValueOrDefault(f.Id))).ToList(), excluded,
            all.Count, _playlists.Count, all.Count(t => t.IsMissing), hidden, library.Path);
    }

    internal void AddFolderFromSettings() => OnAddFolder(null, new RoutedEventArgs());

    internal Task RescanFromSettingsAsync(IReadOnlyCollection<long>? folderIds) => RescanAsync(folderIds, L.T("настройки"));

    internal Task RemoveFolderFromSettingsAsync(long id, string name) => RemoveFolderAsync(id, name);

    internal Task RemoveMissingFromSettingsAsync() => RemoveMissingAsync();

    /// <summary>«Исключить папку…»: подпапка одной из папок медиатеки — её треки уходят, проверка их не возвращает.</summary>
    internal async Task ExcludeFolderFromSettingsAsync(Window owner)
    {
        if (_library == null) return;
        var picked = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.T("Исключить папку…"), AllowMultiple = false });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path) return;
        var roots = await _library.Run(r => r.Folders());
        if (!roots.Any(f => FolderPath.Contains(f.Path, path)))
        {
            await MessageWindow.Show(owner, L.T("Исключить папку"), L.T("Исключить можно только папку внутри папок медиатеки."));
            return;
        }
        await ExcludeAsync(path, Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
    }

    internal async Task RemoveExclusionFromSettingsAsync(string path)
    {
        if (_library == null) return;
        await _library.Run(r => r.RemoveExclusion(path));
        await RescanAsync(null, L.T("возврат исключения"));
    }

    internal void SetWatchFolders(bool value)
    {
        (UiSettings.Load() with { WatchFolders = value }).Save();
        if (_library != null) _library.WatchEnabled = value;
        AppLog.Info($"Слежение за папками: {(value ? "включено" : "выключено")}");
    }

    /// <summary>Резервные копии во вкладке «Медиатека»: восстановление запланировано — предложить перезапуск.</summary>
    internal BackupsSettingsPanel CreateBackupsPanel(Window owner)
    {
        var panel = new BackupsSettingsPanel(_library!);
        panel.RestoreScheduled += async () =>
        {
            if (await MessageWindow.Show(owner, L.T("Восстановить медиатеку"),
                    L.T("Медиатека будет восстановлена при следующем запуске плеера. Перезапустить сейчас?"),
                    primary: L.T("Перезапустить"), secondary: L.T("Позже")))
                Restart();
        };
        return panel;
    }
}

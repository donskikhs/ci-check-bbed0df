using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Обход окон со снимками (<c>--ui-tour &lt;папка&gt;</c>) — для проверки без человека (навык player-check-windows):
/// главное окно в размерах ноутбуков с масштабом 125–150 %, «Обзор», «Альбомы», панель меток, эквалайзер, справка,
/// назначения MIDI, «Границы и метки», статистика, средний и мини-плеер. Снимок — в настоящем масштабе экрана;
/// фактические размеры окна и снимка — в имени файла и в tour.csv.
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// Размеры окна в точках интерфейса (как на экранах 1366×768 и 1280×800 при 125 %, 1920×1080 при 150 %) и узкие
    /// окна 960/1024. Это размер окна, а не масштаб экрана: масштаб снимка — настоящий масштаб экрана (W6).
    /// </summary>
    private static readonly (int W, int H, string Name)[] TourSizes =
        [(1093, 614, "w1093"), (1280, 720, "w1280"), (1024, 640, "w1024"), (960, 600, "w960"), (1093, 614, "w1093-again")];

    /// <summary>Проверка не мешает работать за основным экраном: есть второй монитор — обход идёт на нём.</summary>
    private void MoveToSpareScreen()
    {
        if (Screens.All.FirstOrDefault(s => !s.IsPrimary) is not { } spare) return;
        var at = new PixelPoint(spare.WorkingArea.X + 40, spare.WorkingArea.Y + 40);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = at;
        _compactPrefs = _compactPrefs with { MediumPlace = [at.X, at.Y], MiniPlace = [at.X, at.Y] };
        _compactPrefsLoaded = true;
        AppLog.Info($"Обход окон — на втором экране: {spare.Bounds}, масштаб {spare.Scaling:0.##}");
    }

    internal async Task RunUiTourAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var shots = 0;
        async Task Settle(int ms = 500)
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < until) { Dispatcher.UIThread.RunJobs(); await Task.Delay(30); }
        }
        // W6 (14.12): снимок «1920-150» вышел 1285×900 — имя было из задуманного размера, а рендер всегда в 1,25.
        // Теперь масштаб — настоящий масштаб экрана, в имени и в tour.csv — фактические размеры окна и снимка.
        var index = Path.Combine(folder, "tour.csv");
        File.WriteAllText(index, "file;name;window_w;window_h;render_scaling;png_w;png_h\n");
        void Save(Window w, string name)
        {
            try
            {
                var scale = w.RenderScaling > 0 ? w.RenderScaling : 1;
                var size = new PixelSize((int)Math.Ceiling(w.Bounds.Width * scale), (int)Math.Ceiling(w.Bounds.Height * scale));
                if (size.Width <= 0 || size.Height <= 0) { AppLog.Warn($"Обход окон: «{name}» без размера"); return; }
                using var bitmap = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
                bitmap.Render(w);
                var file = $"{++shots:00}-{name}-{w.Bounds.Width:0}x{w.Bounds.Height:0}@{scale * 100:0}.png";
                bitmap.Save(Path.Combine(folder, file), new PngBitmapEncoderOptions());
                File.AppendAllText(index, string.Join(";", file, name, w.Bounds.Width.ToString("0", System.Globalization.CultureInfo.InvariantCulture),
                    w.Bounds.Height.ToString("0", System.Globalization.CultureInfo.InvariantCulture),
                    scale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), size.Width, size.Height) + "\n");
            }
            catch (Exception ex) { AppLog.Error($"Обход окон: снимок «{name}» не сделан", ex); }
        }
        async Task Shot(Window w, string name) { await Settle(); Save(w, name); }
        async Task Child(Window w, string name)
        {
            w.Show(WindowOwner.Visible(this));
            await Shot(w, name);
            w.Close();
            await Settle(150);
        }

        AppLog.Info($"Обход окон: {folder}");
        ShowCuePads(true);
        await Settle(1500); // первая отрисовка окна (иначе первый снимок пустой)
        foreach (var (w, h, name) in TourSizes)
        {
            Width = w;
            Height = h;
            await Shot(this, $"main-{name}");
        }
        Width = 1280; Height = 760;
        if (_options.FillDemo != null && _library != null && _playlists.Count == 0)
        {
            // Тестовая медиатека: плейлисты и метки, чтобы их было видно на снимках.
            var sample = _all.Take(6).ToList();
            await _library.Run(r =>
            {
                foreach (var name in new[] { "Свадьба", "Фон НГ", "Тёплый зал", "Танцы 120+", "Медляки", "Разогрев и встреча гостей" })
                    r.AppendToPlaylist(r.CreatePlaylist(name, null), sample.Select(x => x.Id).ToList());
                foreach (var x in sample.Where(x => x.Duration > 30))
                    for (var s = 0; s < 4; s++)
                        r.SaveCue(new Core.DJ.CuePoint { TrackId = x.Id, Kind = Core.DJ.CueKind.Hot, Slot = s, Start = x.Duration * (0.05 + s * 0.22) }, x.Duration);
                return 0;
            });
            await ReloadAsync();
        }
        // Подпапки в плейлисте (0.19.11): разделы и свёрнутый вид по папкам на диске.
        if (_options.FillDemo != null && _library != null && _playlists.FirstOrDefault(p => p.Name == "Свадьба") is { } wedding)
        {
            var before = (_source, _selectedKey);
            await _library.Run(r =>
            {
                foreach (var name in new[] { "Встреча гостей", "Танцы" })
                    r.AppendToPlaylist(r.CreatePlaylist(name, wedding.Id), _all.Skip(6).Take(4).Select(x => x.Id).ToList());
                return 0;
            });
            _source = new Core.Models.TrackSource.Playlist(wedding.Id);
            _selectedKey = "playlist:" + wedding.Id;
            await ReloadAsync();
            await Shot(this, "playlist-subfolders");
            (_source, _selectedKey) = before;
            await ReloadAsync();
        }
        var waveColumn = WaveColumnOn;
        SetWaveColumn(true);
        await Settle(1200);
        await Shot(this, "wave-column");
        SetWaveColumn(waveColumn);
        await TourQualityAsync(Shot); // колонка «Качество» и окно «Спектр» (MainWindow.Quality.cs)
        var selectionView = SelectionViewOn;
        SetSelectionView(true);
        await Settle(800);
        await Shot(this, "selection");
        SetSelectionView(selectionView);
        if (LibraryList.ItemsSource is IEnumerable<SidebarNode> nodes)
        {
            if (nodes.FirstOrDefault(n => n.Key == "overview") is { } overview) { LibraryList.SelectedItem = overview; await Shot(this, "overview"); }
            ShowAlbumsView();
            await Shot(this, "albums");
            if (AllFoldersList.ItemsSource is IEnumerable<SidebarNode> af && af.FirstOrDefault(n => n.Source is Core.Models.TrackSource.AllFolders) is { } foldersNode) { AllFoldersList.SelectedItem = foldersNode; await Shot(this, "all-folders"); }
            if (nodes.FirstOrDefault(n => n.Key == "all") is { } all) LibraryList.SelectedItem = all;
        }
        await Settle();
        if (_player != null)
        {
            if (_all.FirstOrDefault() is { } track)
                await Child(BoundsCuesWindow.Create(track, _player, [], () => Task.FromResult<(double, double)?>(null)), "bounds-cues");
            if (await CreateAutoCuesWindowAsync([.. _all.Take(3)]) is { } autoCues) await Child(autoCues, "auto-cues");
            OpenEqualizer();
            if (_equalizerWindow is { } eq) { await Shot(eq, "equalizer"); eq.Close(); }
            // «Настройки» (0.21.0): каждая вкладка отдельным снимком.
            OpenSettings();
            if (_settingsWindow is { } settings)
            {
                foreach (var tab in Enum.GetValues<SettingsWindow.Tab>()) { settings.Select(tab); await Shot(settings, $"settings-{tab.ToString().ToLowerInvariant()}"); }
                foreach (var tab in new[] { SettingsWindow.Tab.Playback, SettingsWindow.Tab.Automix })
                {
                    // Нижние разделы длинных страниц: «Фейд», «Выстроить».
                    settings.Select(tab);
                    await Settle();
                    foreach (var scroll in settings.GetVisualDescendants().OfType<ScrollViewer>().Where(s => s.IsEffectivelyVisible && s.Extent.Height > s.Viewport.Height + 100))
                        scroll.Offset = new Vector(0, 560);
                    await Shot(settings, $"settings-{tab.ToString().ToLowerInvariant()}-lower");
                }
                settings.Close();
            }
            {
                // «Найти треки…»: ввод и итог по списку (в сеть обход не ходит).
                var find = CreateFindTracksWindow();
                find.Show(WindowOwner.Visible(this));
                find.ListSection.IsExpanded = true;
                await Shot(find, "find-tracks");
                find.ListBoxText.Text = string.Join("\n", _all.Take(6).Select((t, i) => $"{t.Artist} — {t.Title}{(i % 3 == 2 ? " (Club Mix)" : "")}")) + "\nНеизвестный — Нет такого трека";
                await find.FindAsync();
                await Shot(find, "find-tracks-results");
                find.Close();
            }
            await Child(new HelpWindow(), "help");
            await Child(new MidiMappingWindow(this), "midi-mapping");
            { var gate = OpenDonor(DonorWindow.Mode.Tester); await Shot(gate, "tester-gate"); gate.Close(); }
            OpenStatistics();
            await Settle();
            await Shot(this, "statistics");
            if (LibraryList.ItemsSource is IEnumerable<SidebarNode> back && back.FirstOrDefault(n => n.Key == "all") is { } allNode) LibraryList.SelectedItem = allNode;
            var player = _player;
            foreach (var mode in new[] { CompactMode.Medium, CompactMode.Mini })
            {
                ShowCompact(mode);
                if (_compact is { } c)
                {
                    await Shot(c, mode == CompactMode.Medium ? "medium" : "mini");
                    if (mode == CompactMode.Medium) await CheckCompactMenusAsync(c, Settle);
                    c.Close(); // возвращает главное окно сам
                }
                await Settle(400);
                AppLog.Info($"Обход: возврат в главное окно — плеер {(ReferenceEquals(player, _player) ? "тот же" : "ДРУГОЙ")}");
            }
            if (_options.FillDemo != null && _library != null) await TourPlayingPlaylistAsync(folder, Settle, Shot);
        }
        AppLog.Info($"Обход окон закончен: снимков {shots}");
        Close();
    }

    /// <summary>Играющий плейлист в среднем плеере: пометка на кнопке, играющая и выделенные строки в чёрно-оранжевом (тестер 27.12).</summary>
    private async Task TourPlayingPlaylistAsync(string folder, Func<int, Task> settle, Func<Window, string, Task> shot)
    {
        var files = Path.Combine(folder, "silence");
        Directory.CreateDirectory(files);
        var paths = Enumerable.Range(1, 5).Select(i => Path.Combine(files, $"Трек {i}.wav")).ToList();
        foreach (var path in paths)
        {
            const int bytes = 8000 * 2 * 60;
            await using var w = new BinaryWriter(File.Create(path)); // тишина: обход не должен быть слышен
            w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(8000); w.Write(16000); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(bytes); w.Write(new byte[bytes]);
        }
        var ids = await ImportDroppedAsync(paths);
        long playlist = 0;
        await ChangeAsync(r => { playlist = r.CreatePlaylist("Играет", null); r.AppendToPlaylist(playlist, ids.ToList()); });
        if (Find((IEnumerable<SidebarNode>?)PlaylistTree.ItemsSource ?? [], "playlist:" + playlist) is not { } node) return;
        PlayPlaylist(node);
        await settle(800);
        var before = UiSettings.Load().Theme;
        ApplyThemeLive(ThemeSettings.Default("blackOrange"));
        ShowCompact(CompactMode.Medium);
        if (_compact is { Panel: { } panel } compact)
        {
            foreach (var (name, source) in new[] { ("medium-playing", panel.Options.First(o => o.PlaylistId == playlist)), ("medium-queue", PanelSource.Queue) })
            {
                panel.Select(source);
                await settle(500);
                panel.List.Selection.Clear();
                panel.List.Selection.SelectRange(1, 2);
                await shot(compact, name);
            }
            ShowAnalysisProgress(new(312, 840, "Трек 3", TimeSpan.FromMinutes(14)));
            await settle(300);
            await shot(compact, "medium-analysis");
            ShowAnalysisProgress(null);
            var menu = new ContextMenu();
            panel.BuildRowMenu(menu);
            AppLog.Info("Обход: меню строки очереди — " + string.Join(" | ", menu.Items.OfType<MenuItem>().Select(i => $"{i.Header}{(i.IsEnabled ? "" : " (серый)")}")));
            compact.Close();
        }
        ApplyThemeLive(before);
        // Главное окно — после закрытия среднего: пока он открыт, оно спрятано и снимок пустой.
        var width = Width;
        foreach (var w in new[] { 1280, 960 })
        {
            Width = w;
            ShowAnalysisProgress(new(312, 840, "Трек 3", TimeSpan.FromMinutes(14)));
            await settle(500);
            await shot(this, "main-analysis");
        }
        ShowAnalysisProgress(null);
        Width = width;
        await settle(300);
    }

    /// <summary>
    /// Всплывающие меню среднего плеера на настоящих окнах системы: каждая кнопка нажимается дважды (открыть, закрыть), в журнал —
    /// открылось ли меню, сколько пунктов и какого размера вышло (отзыв тестера 15.12: два меню не открывались).
    /// </summary>
    private async Task CheckCompactMenusAsync(CompactPlayerWindow compact, Func<int, Task> settle)
    {
        if (compact.Panel is { } panel && panel.Options.FirstOrDefault(o => o.PlaylistId != null) is { } playlist)
        {
            panel.Select(playlist);
            await settle(400);
        }
        foreach (var button in compact.GetVisualDescendants().OfType<Button>().Where(b => b.Flyout != null && b.IsEffectivelyVisible).ToList())
        {
            var name = ToolTip.GetTip(button) as string ?? "?";
            for (var round = 1; round <= 2; round++)
            {
                Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(button)
                    .GetProvider<Avalonia.Automation.Provider.IInvokeProvider>()?.Invoke();
                await settle(400);
                var menu = button.Flyout as MenuFlyout;
                var root = (menu?.Items.OfType<MenuItem>().FirstOrDefault() is { } first ? TopLevel.GetTopLevel(first) : null);
                var size = root == null ? "" : $", окно меню {root.GetType().Name} {root.ClientSize.Width:0}×{root.ClientSize.Height:0}, строка {menu!.Items.OfType<MenuItem>().First().Bounds.Width:0}×{menu.Items.OfType<MenuItem>().First().Bounds.Height:0}";
                AppLog.Info($"Обход: меню «{name}», раз {round}: {(button.Flyout!.IsOpen ? "открыто" : "НЕ ОТКРЫТО")}" + (menu != null ? $", пунктов {menu.Items.Count}{size}" : ""));
                button.Flyout!.Hide();
                await settle(200);
            }
        }
    }
}

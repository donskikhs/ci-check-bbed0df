using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.Playlists;

namespace Donskikh.App.Tests;

/// <summary>
/// Шаг 0.23.0: строка меню окна (как на Mac), сочетания клавиш из раздела 4 сверки, Ctrl+Tab по плейлистам,
/// поля умного плейлиста, «К долям» и палитра в «Границах и метках».
/// </summary>
public sealed class MenuBarTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-menu-").FullName;

    public MenuBarTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "MenuTest");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 20_000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException($"Не дождались: {what}");
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenDemoAsync(int count)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, count));
        window.Show();
        // Медиатека открывается в фоне: без неё импорт в пустом окне молча пропускался (облако 09.12).
        await WaitUntil(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == count, $"{count} строк в таблице");
        return window;
    }

    private static void Press(Window window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, null);
        window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
    }

    private const RawInputModifiers Ctrl = RawInputModifiers.Control, CtrlAlt = RawInputModifiers.Control | RawInputModifiers.Alt,
        CtrlShift = RawInputModifiers.Control | RawInputModifiers.Shift;

    private static IEnumerable<MenuItem> AllItems(ItemsControl menu) =>
        menu.Items.OfType<MenuItem>().SelectMany(i => new[] { i }.Concat(AllItems(i)));

    [AvaloniaFact]
    public async Task MenuBarHasSixMenusLikeMacAndOldButtonsAreGone()
    {
        var window = await OpenDemoAsync(20);
        var bar = Assert.IsType<Menu>(window.MenuBar);
        Assert.Equal(["_Файл", "_Правка", "_Вид", "_Управление", "_Медиатека", "_Справка"],
            bar.Items.OfType<MenuItem>().Select(i => (string)i.Header!));
        // Прежние кнопки «Меню ▾» и «DJ ▾» убраны из шапки.
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Content as string is "DJ ▾" or "Меню ▾");
        var items = AllItems(bar).ToList();
        string? Header(string id) => items.FirstOrDefault(i => (string?)i.Tag == id)?.Header as string;
        // DJ-синхронизация — в «Файл → Синхронизировать», выгрузка — в «Медиатека → Экспорт», «Настройки…» — в «Файл».
        var file = bar.Items.OfType<MenuItem>().First();
        var sync = file.Items.OfType<MenuItem>().Single(i => (string?)i.Header == "Синхронизировать");
        Assert.Equal(["syncSerato", "syncRekordbox", "syncVirtualDJ", "syncITunes", "syncTraktor"], sync.Items.OfType<MenuItem>().Select(i => (string?)i.Tag));
        Assert.Contains(file.Items.OfType<MenuItem>(), i => (string?)i.Tag == "settings");
        var library = bar.Items.OfType<MenuItem>().ElementAt(4);
        var export = library.Items.OfType<MenuItem>().Single(i => (string?)i.Header == "Экспорт");
        Assert.Equal(["exportRekordbox", "exportSerato"], export.Items.OfType<MenuItem>().Select(i => (string?)i.Tag));
        // Все пункты прежних меню на месте: перенос, «Убраны вручную», обновления, отчёт, доны, MIDI, справка.
        foreach (var header in new[] { "Перенос на другой компьютер", "Убраны вручную…", "Проверить обновления…", "Отчёт о проблеме…",
                     "Предложить улучшение…", "Стать доном (VK Donut)…", "Подключать MIDI-контроллеры", "Свои назначения MIDI…" })
            Assert.Contains(items, i => (string?)i.Header == header);
        Assert.NotNull(Header("about"));
        Assert.NotNull(Header("help"));
        window.Close();
    }

    [AvaloniaFact]
    public async Task ShortcutsMatchMacWithCtrlAndAreUnique()
    {
        var window = await OpenDemoAsync(5);
        var commands = window.MenuCommands;
        void Has(string id, Key key, KeyModifiers modifiers)
        {
            var gesture = commands[id].Gesture;
            Assert.True(gesture != null && gesture.Key == key && gesture.KeyModifiers == modifiers, $"{id}: {gesture}");
        }
        var ctrl = KeyModifiers.Control;
        var ctrlShift = KeyModifiers.Control | KeyModifiers.Shift;
        var ctrlAlt = KeyModifiers.Control | KeyModifiers.Alt;
        Has("newPlaylist", Key.N, ctrl);
        Has("addFiles", Key.O, ctrl);
        Has("addFolder", Key.O, ctrlShift);
        Has("exportPlaylist", Key.E, ctrlShift);
        Has("importCrates", Key.I, ctrlShift);                             // «Файл → Импорт кретов Serato…», как ⇧⌘I на Mac
        Has("saveQueue", Key.S, ctrlShift);
        Has("stop", Key.OemPeriod, ctrl);
        Has("seekForward", Key.Right, ctrlShift);
        Has("seekBackward", Key.Left, ctrlShift);
        Has("volumeUp", Key.Up, ctrl);
        Has("volumeDown", Key.Down, ctrl);
        Has("favorite", Key.L, ctrl);
        Has("modeFull", Key.D1, ctrlAlt);
        Has("modeMedium", Key.D2, ctrlAlt);
        Has("modeMini", Key.D3, ctrlAlt);
        Has("equalizer", Key.E, ctrlAlt);
        Has("cuePads", Key.C, ctrlAlt);
        Has("rescan", Key.R, ctrl);
        Has("editCurrentTags", Key.I, ctrl);
        Has("moveUp", Key.Up, ctrlAlt);
        Has("moveDown", Key.Down, ctrlAlt);
        Has("sortKeyUp", Key.K, ctrlAlt);
        Has("sortKeyDown", Key.K, ctrlAlt | KeyModifiers.Shift);
        Has("sortTempoUp", Key.B, ctrlAlt);
        Has("sortTempoDown", Key.B, ctrlAlt | KeyModifiers.Shift);
        Has("nextPlaylist", Key.Tab, ctrl);
        Has("previousPlaylist", Key.Tab, ctrlShift);
        Has("settings", Key.OemComma, ctrl);
        for (var i = 0; i < 7; i++)
            Assert.Contains(commands.Values, c => c.Id.StartsWith("section", StringComparison.Ordinal) && c.Gesture?.Key == Key.D1 + i && c.Gesture.KeyModifiers == ctrl);
        Assert.Contains(commands["rescan"].Extra!, g => g.Key == Key.F5);
        // Подписи в меню — по-человечески, без «Oem» и «D1».
        Assert.Equal("Ctrl+,", MainWindow.GestureText(commands["settings"].Gesture!));
        Assert.Equal("Ctrl+.", MainWindow.GestureText(commands["stop"].Gesture!));
        Assert.Equal("Ctrl+Alt+1", MainWindow.GestureText(commands["modeFull"].Gesture!));
        Assert.Equal("Ctrl+Alt+Shift+K", MainWindow.GestureText(commands["sortKeyDown"].Gesture!));
        Assert.Equal("Ctrl+↑", MainWindow.GestureText(commands["volumeUp"].Gesture!));
        // Одно сочетание — одна команда.
        var gestures = commands.Values.SelectMany(c => (c.Extra ?? []).Prepend(c.Gesture!)).Where(g => g != null).Select(g => g.ToString()).ToList();
        Assert.Equal(gestures.Count, gestures.Distinct().Count());
        window.Close();
    }

    [AvaloniaFact]
    public async Task CtrlDigitsSelectLibrarySectionsButNotWhileTyping()
    {
        var window = await OpenDemoAsync(20);
        window.TrackGrid.Focus();
        Press(window, Key.D4, Ctrl);
        await WaitUntil(() => window.SelectedSidebarKey == "favorites", "Ctrl+4 — избранное");
        Press(window, Key.D2, Ctrl);
        await WaitUntil(() => window.SelectedSidebarKey == "all", "Ctrl+2 — все треки");
        Press(window, Key.D6, Ctrl);
        await WaitUntil(() => window.SelectedSidebarKey == "duplicates", "Ctrl+6 — дубликаты");
        Press(window, Key.D2, Ctrl);
        await WaitUntil(() => window.SelectedSidebarKey == "all", "Ctrl+2 — все треки");
        // В поле поиска Ctrl+цифра — не команда меню.
        window.SearchBox.Focus();
        Press(window, Key.D4, Ctrl);
        Assert.Equal("all", window.SelectedSidebarKey);
        window.Close();
    }

    [AvaloniaFact]
    public async Task CtrlTabStepsThroughPlaylistsInSidebarOrder()
    {
        var window = await OpenDemoAsync(10);
        var ids = await window.Library!.Run(r =>
        {
            var a = r.CreatePlaylist("A");
            var b = r.CreatePlaylist("B");
            var child = r.CreatePlaylist("B1", b);
            return new[] { a, b, child };
        });
        await window.ReloadAsync();
        Assert.Equal(ids.Select(i => $"playlist:{i}"), window.PlaylistNavigationOrder());
        window.TrackGrid.Focus();
        Press(window, Key.Tab, Ctrl);
        await WaitUntil(() => window.SelectedSidebarKey == $"playlist:{ids[0]}", "Ctrl+Tab — первый плейлист");
        Press(window, Key.Tab, Ctrl);
        Press(window, Key.Tab, Ctrl);
        await WaitUntil(() => window.SelectedSidebarKey == $"playlist:{ids[2]}", "Ctrl+Tab — вложенный плейлист");
        Press(window, Key.Tab, Ctrl);
        await WaitUntil(() => window.SelectedSidebarKey == $"playlist:{ids[0]}", "Ctrl+Tab — по кругу");
        Press(window, Key.Tab, CtrlShift);
        await WaitUntil(() => window.SelectedSidebarKey == $"playlist:{ids[2]}", "Ctrl+Shift+Tab — назад");
        window.Close();
    }

    [AvaloniaFact]
    public async Task OldKeysWinAndRunOnlyOnce()
    {
        var window = await OpenDemoAsync(10);
        window.TrackGrid.Focus();
        // Ctrl+Alt+C — прежняя клавиша окна; строка меню показывает её, но не выполняет второй раз.
        var before = window.CuePads != null;
        Press(window, Key.C, CtrlAlt);
        Assert.NotEqual(before, window.CuePads != null);
        Press(window, Key.C, CtrlAlt);
        Assert.Equal(before, window.CuePads != null);
        // Ctrl+Alt+A — автосведение переключается один раз.
        var automix = window.Player!.Automix.IsEnabled;
        Press(window, Key.A, CtrlAlt);
        Assert.NotEqual(automix, window.Player.Automix.IsEnabled);
        Press(window, Key.A, CtrlAlt);
        Assert.Equal(automix, window.Player.Automix.IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public async Task VolumeSortAndPlayerModeKeysWork()
    {
        var window = await OpenDemoAsync(10);
        window.TrackGrid.Focus();
        window.VolumeSlider.Value = 0.5;
        Press(window, Key.Up, Ctrl);
        Assert.True(window.VolumeSlider.Value > 0.5);
        Press(window, Key.Down, Ctrl);
        Press(window, Key.Down, Ctrl);
        Assert.True(window.VolumeSlider.Value < 0.5);
        Press(window, Key.B, CtrlAlt);
        Assert.Equal(3, window.SortBox.SelectedIndex);
        Press(window, Key.K, CtrlAlt | RawInputModifiers.Shift);
        Assert.Equal(2, window.SortBox.SelectedIndex);
        Assert.True(window.RunMenuCommand("sortNone"));
        Assert.Equal(0, window.SortBox.SelectedIndex);
        // Ctrl+Alt+2 — средний плеер, в нём Ctrl+Alt+1 — обратно в полный.
        Press(window, Key.D2, CtrlAlt);
        var compact = Assert.IsType<CompactPlayerWindow>(window.CompactWindow);
        Assert.Equal(CompactMode.Medium, compact.Mode);
        compact.KeyPress(Key.D1, CtrlAlt, PhysicalKey.None, null); // окно закрывается на нажатии — без отпускания
        Dispatcher.UIThread.RunJobs();
        await WaitUntil(() => window.CompactWindow == null && window.IsVisible, "Ctrl+Alt+1 — полный плеер");
        window.Close();
    }

    [AvaloniaFact]
    public async Task OpeningMenuRebuildsItemsAndWritesToLog()
    {
        var window = await OpenDemoAsync(5);
        var control = window.MenuBar!.Items.OfType<MenuItem>().ElementAt(3);
        control.IsSubMenuOpen = true;
        Dispatcher.UIThread.RunJobs();
        var play = control.Items.OfType<MenuItem>().First(i => (string?)i.Tag == "playPause");
        Assert.Equal("Воспроизвести", play.Header);
        var stop = control.Items.OfType<MenuItem>().First(i => (string?)i.Tag == "stop");
        Assert.Equal("Ctrl+.", stop.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PART_InputGestureText").Text);
        control.IsSubMenuOpen = false;
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(Donskikh.Core.AppLog.FilePath);
        var log = await File.ReadAllTextAsync(Donskikh.Core.AppLog.FilePath);
        Assert.Contains("Меню «Управление»: открыто", log);
        Assert.Contains("Меню «Управление»: закрыто", log);
        window.Close();
    }

    [Fact]
    public void AdjacentGoesRoundAndStartsAtEdges()
    {
        string[] order = ["a", "b", "c"];
        Assert.Equal("a", MainWindow.Adjacent(order, null, 1));
        Assert.Equal("c", MainWindow.Adjacent(order, null, -1));
        Assert.Equal("a", MainWindow.Adjacent(order, "c", 1));
        Assert.Equal("c", MainWindow.Adjacent(order, "a", -1));
        Assert.Null(MainWindow.Adjacent(Array.Empty<string>(), null, 1));
        Assert.Equal([2L, 1, 3], MainWindow.MoveBlock([1, 2, 3], [2], -1));
        Assert.Equal([2L, 1, 3], MainWindow.MoveBlock([2, 1, 3], [2], -1)); // двигать некуда
        Assert.Equal([1L, 2, 4, 3], MainWindow.MoveBlock([2, 1, 4, 3], [2, 4], 1)); // выделенные — вместе
    }

    // ── Умный плейлист ───────────────────────────────────────────────────────

    [AvaloniaFact]
    public void SmartPlaylistOffersEveryFieldAndOperatorsByType()
    {
        Assert.Equal([SmartOperator.EqualTo, SmartOperator.NotEqualTo], SmartPlaylistWindow.OperatorsFor(SmartField.HasBeatgrid));
        Assert.Contains(SmartOperator.Before, SmartPlaylistWindow.OperatorsFor(SmartField.DateAdded));
        Assert.Contains(SmartOperator.NotPlayedForDays, SmartPlaylistWindow.OperatorsFor(SmartField.LastPlayed));
        Assert.DoesNotContain(SmartOperator.NotPlayedForDays, SmartPlaylistWindow.OperatorsFor(SmartField.DateAdded));
        Assert.Contains(SmartOperator.GreaterOrEqual, SmartPlaylistWindow.OperatorsFor(SmartField.SampleRate));
        Assert.DoesNotContain(SmartOperator.GreaterThan, SmartPlaylistWindow.OperatorsFor(SmartField.Title));
        var definition = new SmartPlaylistDefinition
        {
            Root = new SmartRuleGroup
            {
                Rules =
                [
                    new SmartRule { Field = SmartField.DateAdded, Operator = SmartOperator.After, Value = "1767225600" },
                    new SmartRule { Field = SmartField.HasBeatgrid, Operator = SmartOperator.EqualTo, Value = "0" },
                    new SmartRule { Field = SmartField.SampleRate, Operator = SmartOperator.GreaterOrEqual, Value = "48000" },
                    new SmartRule { Field = SmartField.Explicit, Operator = SmartOperator.EqualTo, Value = "1" },
                ],
            },
        };
        var window = SmartPlaylistWindow.CreateForTest(definition);
        var built = window.BuildForTest();
        // Окно не теряет ни одного поля: всё, что пришло (из Mac или Serato), уходит обратно тем же.
        Assert.Equal(definition.Root.Rules, built.Root.Rules);
        SmartPlaylistSql.Compile(built);
        // Даты — «ГГГГ-ММ-ДД» в окне, секунды в правиле.
        Assert.Equal("2025-06-01", SmartPlaylistWindow.DateText(SmartPlaylistWindow.DateValue("2025-06-01")));
        Assert.Equal("2025-06-01", SmartPlaylistWindow.DateText(SmartPlaylistWindow.DateValue("01.06.2025")));
    }

    // ── Границы и метки ──────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task BoundsSnapCheckboxPaletteAndSpace()
    {
        var window = await OpenDemoAsync(10);
        var track = window.AllTracks.First() with { AnalyzedAt = 1, AnalyzedBpm = 120, BeatOffset = 0.25, GridConfidence = 0.9, Bpm = null, SeratoBpm = null, SeratoFirstBeat = null };
        var bounds = BoundsCuesWindow.Create(track, window.Player!, [], () => Task.FromResult<(double, double)?>(null));
        bounds.Show(window);
        Dispatcher.UIThread.RunJobs();
        Assert.True(bounds.SnapBox.IsEnabled);
        Assert.True(bounds.Detail.SnapEnabled);
        var rows = ((StackPanel)bounds.Content!).Children.OfType<StackPanel>().First(p => p.Children.Count == 8 && p.Children.All(c => c is StackPanel));
        Button ToCursor(int slot) => ((StackPanel)rows.Children[slot]).Children.OfType<Button>().First();
        // «К долям» включено — «Поставить в курсор» ставит на ближайшую долю.
        bounds.Detail.CursorTime = 3.4;
        ToCursor(0).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(3.25, bounds.EditedCues[0].Start, 6);
        // Выключено — точно в курсор.
        bounds.SnapBox.IsChecked = false;
        Assert.False(bounds.Detail.SnapEnabled);
        ToCursor(1).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(3.4, bounds.EditedCues[1].Start, 6);
        // Палитра: кружок цвета меняет цвет метки.
        var blue = Donskikh.Core.DJ.CuePoint.DefaultColors[2];
        bounds.SetCueColorForTest(0, blue);
        Assert.Equal(blue, bounds.EditedCues[0].DisplayColor);
        // Пробел в окне — прослушка с курсора, ещё раз — стоп (в поле имени пробел остаётся пробелом).
        Press(bounds, Key.Space);
        if (window.Player!.PreviewTrackId == track.Id)
        {
            Press(bounds, Key.Space);
            Assert.Null(window.Player.PreviewTrackId);
        }
        bounds.Close();
        window.Close();
    }
}

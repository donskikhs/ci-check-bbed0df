using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>Отзывы тестера на 0.19.1 (15.12.2026, отчёт 9864ba, два видео).</summary>
public sealed class TesterFeedback0191Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-fb-").FullName;

    public TesterFeedback0191Tests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "Feedback");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    internal static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 20_000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            // На машине без звуковой карты (облако) трек не заиграет — проверять нечего; со звуком эти тесты идут в windows-sound.
            if (watch.ElapsedMilliseconds > 3000 && what.StartsWith("игра", StringComparison.Ordinal)) Assert.SkipWhen(Donskikh.Audio.AudioOutput.Scan().Count == 0, "нет звуковой карты");
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException($"Не дождались: {what}");
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenDemoAsync(int count)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, count));
        window.Show();
        await WaitUntil(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == count, $"{count} строк в таблице");
        return window;
    }

    private static CompactPlayerWindow OpenMedium(MainWindow window)
    {
        window.ShowCompact(CompactMode.Medium);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        return Assert.IsType<CompactPlayerWindow>(window.CompactWindow);
    }

    private static Button ByTip(Window window, string tip) =>
        window.GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b) as string == tip);

    internal static void Click(Window window, Control target)
    {
        var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)
                     ?? throw new InvalidOperationException("элемент не на экране");
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Звук играл после «Стоп» и закрытия: возврат из среднего плеера снова вызывал Opened главного окна, и в том же
    /// процессе создавались второй плеер и вторая медиатека, а первый плеер продолжал играть без управления.
    /// </summary>
    [AvaloniaFact]
    public async Task ReturningFromCompactKeepsTheSamePlayerAndLibrary()
    {
        var window = await OpenDemoAsync(20);
        var player = window.Player;
        var library = window.Library;
        foreach (var mode in new[] { CompactMode.Medium, CompactMode.Mini, CompactMode.Medium })
        {
            window.ShowCompact(mode);
            Dispatcher.UIThread.RunJobs();
            window.CompactWindow!.Close();
            await WaitUntil(() => window.IsVisible && window.CompactWindow == null, "возврат в полный плеер");
            await Task.Delay(400, TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(library, window.Library);
            Assert.Same(player, window.Player);
        }
        window.Close();
    }

    [AvaloniaFact]
    public async Task CuePanelMenuOpensAndApplies()
    {
        var window = await OpenDemoAsync(20);
        var compact = OpenMedium(window);
        var button = ByTip(compact, L.T("Панель меток: что показывать"));
        Click(compact, button);
        var menu = Assert.IsType<MenuFlyout>(button.Flyout);
        Assert.Null(WhyNotVisible(menu));
        MenuItem Item(string title) => menu.Items.OfType<MenuItem>().First(i => i.Header as string == title);
        void Choose(string title)
        {
            if (!menu.IsOpen) Click(compact, button);
            Assert.Null(WhyNotVisible(menu));
            Item(title).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            Dispatcher.UIThread.RunJobs();
        }
        // Скрыть панель меток и вернуть; переключить блок «Beat Jump».
        Assert.True(compact.Pads!.IsVisible);
        Choose(L.T("Панель меток"));
        Assert.False(compact.Pads.IsVisible);
        Choose(L.T("Панель меток"));
        Assert.True(compact.Pads.IsVisible);
        var jump = window.CompactPrefs.Has(CompactPrefs.BeatJump);
        Choose("Beat Jump");
        Assert.Equal(!jump, window.CompactPrefs.Has(CompactPrefs.BeatJump));
        compact.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task PlaylistMenuOpensForPlaylist()
    {
        var window = await OpenDemoAsync(20);
        var ids = window.VisibleRows.Take(3).Select(r => r.Track.Id).ToList();
        await window.Library!.Run(r => r.AppendToPlaylist(r.CreatePlaylist("фон НГ", null), ids));
        await window.ReloadAsync();
        var compact = OpenMedium(window);
        var panel = compact.Panel!;
        panel.Select(panel.Options.First(o => o.Title == "фон НГ"));
        await WaitUntil(() => !panel.IsLoading && panel.VisibleRows.Count == 3, "плейлист в панели");
        var button = ByTip(compact, L.T("Действия с плейлистом"));
        Click(compact, button);
        var menu = Assert.IsType<MenuFlyout>(button.Flyout);
        Assert.Null(WhyNotVisible(menu));
        Assert.Contains(menu.Items.OfType<MenuItem>(), i => i.Header as string == L.T("Переименовать…"));
        compact.Close();
        window.Close();
    }

    /// <summary>Видно ли меню на деле: пункты на экране и с размером (IsOpen бывает true и у пустого окошка).</summary>
    internal static string? WhyNotVisible(MenuFlyout menu)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        if (!menu.IsOpen) return "не открыто";
        var items = menu.Items.OfType<MenuItem>().ToList();
        if (items.Count == 0) return "пунктов нет";
        var hidden = items.Where(i => TopLevel.GetTopLevel(i) == null || i.Bounds.Height < 5 || i.Bounds.Width < 5).Select(i => i.Header).ToList();
        return hidden.Count == 0 ? null : $"не на экране: {string.Join(", ", hidden)}";
    }

    /// <summary>Каждая кнопка с меню — в главном окне и в среднем плеере — показывает пункты с первого, второго и третьего щелчка.</summary>
    [AvaloniaFact]
    public async Task EveryMenuButtonShowsItsItems()
    {
        var window = await OpenDemoAsync(20);
        var ids = window.VisibleRows.Take(3).Select(r => r.Track.Id).ToList();
        await window.Library!.Run(r => r.AppendToPlaylist(r.CreatePlaylist("фон НГ", null), ids));
        await window.ReloadAsync();
        var bad = new List<string>();
        var seen = 0;
        void Check(Window w, string where)
        {
            foreach (var button in w.GetVisualDescendants().OfType<Button>().Where(b => b.Flyout is MenuFlyout && b.IsEffectivelyVisible && b.IsEffectivelyEnabled).ToList())
            {
                seen++;
                for (var round = 1; round <= 3; round++)
                {
                    var menu = (MenuFlyout)button.Flyout!;
                    Click(w, button);
                    if (WhyNotVisible(menu) is { } why) bad.Add($"{where} «{ToolTip.GetTip(button)}», щелчок {round}: {why}");
                    menu.Hide();
                    Dispatcher.UIThread.RunJobs();
                }
            }
        }
        Check(window, "главное");
        var compact = OpenMedium(window);
        var panel = compact.Panel!;
        panel.Select(panel.Options.First(o => o.Title == "фон НГ"));
        await WaitUntil(() => !panel.IsLoading && panel.VisibleRows.Count == 3, "плейлист в панели");
        Check(compact, "средний");
        compact.Close();
        window.Close();
        Assert.True(seen >= 6, $"кнопок с меню {seen}");
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    internal static void WriteTone(string path, double hz, double seconds)
    {
        const int rate = 44100;
        var frames = (int)(rate * seconds);
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + frames * 4); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
        w.Write("data"u8); w.Write(frames * 4);
        for (var i = 0; i < frames; i++) { var v = (short)(Math.Sin(i * 2 * Math.PI * hz / rate) * 8000); w.Write(v); w.Write(v); }
    }

    /// <summary>Плеер посреди перехода: три тона, кроссфейд 8 с, громкость 0 (звук идёт на устройство, но не слышен).</summary>
    private async Task<(MainWindow Window, PlayerController Player)> InTransitionAsync()
    {
        var music = Directory.CreateDirectory(Path.Combine(_dir, "Музыка")).FullName;
        for (var i = 1; i <= 3; i++) WriteTone(Path.Combine(music, $"{i}.wav"), 200 * i, 30);
        var window = new MainWindow(new StartupOptions(music, false, null));
        window.Show();
        await WaitUntil(() => window.Library != null && window.VisibleRows.Count == 3, "три трека");
        var player = window.Player!;
        player.Volume = 0;
        player.Automix = player.Automix with { IsEnabled = true, Mode = Donskikh.Core.Mixing.AutomixMode.Crossfade, CrossfadeSeconds = 8 };
        window.PlayFromList(window.VisibleRows[0].Track);
        await WaitUntil(() => player.IsPlaying, "игра началась");
        MainWindowTests.SkipWithoutSound(window, player); // без карты переход не начнётся
        player.Seek(0.65);
        await WaitUntil(() => player.TransitionProgress is > 0.05, "переход идёт: " + player.SoundState, 30_000);
        return (window, player);
    }

    /// <summary>Отчёт 6ec836: волна нового трека появлялась только после перехода. Теперь видна во время него и не пропадает в конце.</summary>
    [AvaloniaFact]
    public async Task IncomingWaveIsShownDuringTransition()
    {
        var (window, player) = await InTransitionAsync();
        var compact = OpenMedium(window);
        await WaitUntil(() => compact.Wave.Incoming != null, "волна нового трека");
        var incoming = compact.Wave.Incoming!;
        Assert.NotSame(player.CurrentWaveform, incoming.Levels);
        Assert.InRange(incoming.Progress, 0, 0.5);
        var blank = false;
        player.WaveformChanged += levels => blank |= levels == null;
        await WaitUntil(() => player.TransitionProgress == null, "переход закончен", 30_000);
        await WaitUntil(() => compact.Wave.Incoming == null, "обычная волна");
        Assert.Same(incoming.Levels, player.CurrentWaveform);
        Assert.Same(incoming.Levels, compact.Wave.Levels);
        Assert.False(blank); // волна не мигает пустой
        window.Close();
    }

    /// <summary>0.19.11: таймер успел раньше сообщения о конце перехода — переход не отменяется, вид и темп не теряются.</summary>
    [AvaloniaFact]
    public async Task TimerBeforeTheEndMessageKeepsTheTransition()
    {
        var (window, player) = await InTransitionAsync();
        Assert.True(player.HasPreparedMix);
        // Окно занято: переход доиграл, а сообщение о конце ещё не разобрано.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (player.TransitionProgress != null && watch.Elapsed.TotalSeconds < 30) Thread.Sleep(5);
        Assert.Null(player.TransitionProgress);
        player.UpdateAutomix();
        Assert.True(player.HasPreparedMix);
        await WaitUntil(() => !player.HasPreparedMix, "конец перехода разобран");
        window.Close();
    }

    /// <summary>Быстрые «Играть/пауза» и «Стоп» посреди перехода: тишина — в обеих деках, «Стоп» отменяет переход.</summary>
    [AvaloniaFact]
    public async Task PauseAndStopDuringTransitionSilenceBothDecks()
    {
        var (window, player) = await InTransitionAsync();
        Assert.False(player.IsSilent, player.SoundState);
        player.TogglePlayPause();
        await WaitUntil(() => player.IsSilent, "пауза: тишина — " + player.SoundState, 1000);
        Assert.NotNull(player.TransitionProgress);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.True(player.IsSilent, player.SoundState);
        for (var i = 0; i < 5; i++) player.TogglePlayPause(); // нечётное число — снова играет
        Assert.True(player.IsPlaying);
        player.TogglePlayPause();
        await WaitUntil(() => player.IsSilent, "после серии нажатий: тишина — " + player.SoundState, 1000);
        player.TogglePlayPause();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        player.Stop();
        await WaitUntil(() => player.IsSilent, "стоп: тишина — " + player.SoundState, 1000);
        Assert.Null(player.TransitionProgress);
        await Task.Delay(1500, TestContext.Current.CancellationToken); // ничего не вступает само
        Assert.True(player.IsSilent, player.SoundState);
        window.Close();
    }

    /// <summary>
    /// Точный ход тестера: переход в среднем плеере → полный плеер → снова средний. Плеер один, пауза глушит всё; закрытие посреди
    /// перехода — из главного окна и из среднего — закрывает звук.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingDuringTransitionStopsAllSound(bool fromCompact)
    {
        var (window, player) = await InTransitionAsync();
        OpenMedium(window);
        window.CompactWindow!.Close();
        await WaitUntil(() => window.IsVisible && window.CompactWindow == null, "возврат в полный плеер");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(player, window.Player);
        Assert.False(player.IsSilent, player.SoundState); // переход не прервался от смены окна
        if (fromCompact)
        {
            OpenMedium(window);
            (UiSettings.Load() with { ConfirmQuit = false }).Save();
            await window.QuitFromCompactAsync();
        }
        else window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.True(player.IsSilent, player.SoundState);
        Assert.Contains("вывод закрыт", player.SoundState);
        Assert.Null(window.CompactWindow);
    }

    /// <summary>Быстрые плейлисты: сколько помещается по ширине, щелчок открывает, порядок не прыгает, любой другой — через выбор списка.</summary>
    [AvaloniaTheory]
    [InlineData(340, 3)]
    [InlineData(380, 4)]
    [InlineData(700, 8)]
    public async Task QuickPlaylistsFitAndSwitch(double width, int minButtons)
    {
        var window = await OpenDemoAsync(20);
        var ids = window.VisibleRows.Take(5).Select(r => r.Track.Id).ToList();
        await window.Library!.Run(r =>
        {
            for (var i = 1; i <= 10; i++) r.AppendToPlaylist(r.CreatePlaylist($"Плейлист с длинным именем {i}", null), ids.Take(1 + i % 5).ToList());
            return 0;
        });
        await window.ReloadAsync();
        var compact = OpenMedium(window);
        compact.Width = width;
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        var panel = compact.Panel!;
        var buttons = panel.QuickButtons;
        Assert.True(buttons.Count >= minButtons, $"кнопок {buttons.Count} при ширине {width}");
        foreach (var b in buttons)
        {
            var left = b.TranslatePoint(new Point(0, 0), compact)!.Value.X;
            Assert.True(left >= 0 && left + b.Bounds.Width <= width + 0.5, $"кнопка за краем: {left:0}+{b.Bounds.Width:0} при {width}");
            Assert.True(b.Bounds.Width >= 60, $"узкая кнопка {b.Bounds.Width:0}");
        }
        Click(compact, buttons[1]);
        await WaitUntil(() => !panel.IsLoading && panel.Current.PlaylistId == (long)buttons[1].Tag!, "плейлист по кнопке");
        Assert.True(panel.QuickButtons[1].IsChecked);
        Click(compact, panel.QuickButtons[1]); // ещё раз — остаётся отмеченным
        Assert.True(panel.QuickButtons[1].IsChecked);
        // Плейлист не из быстрых — через выбор списка; он появляется среди кнопок, порядок — как в боковой панели.
        var last = panel.Options.Last(o => o.PlaylistId != null);
        panel.Select(last);
        await WaitUntil(() => !panel.IsLoading && panel.Current == last, "последний плейлист");
        var shown = panel.QuickButtons.Select(b => (long)b.Tag!).ToList();
        Assert.Contains(last.PlaylistId!.Value, shown);
        Assert.Equal(shown, window.PlaylistsForPanel.Select(p => p.Id).Where(shown.Contains).ToList());
        compact.Close();
        window.Close();
    }

    /// <summary>Поиск — значок; щелчок и Ctrl+F разворачивают поле, Esc и уход курсора — сворачивают; без плейлистов поле на месте.</summary>
    [AvaloniaFact]
    public async Task CompactSearchOpensAndCollapses()
    {
        var window = await OpenDemoAsync(20);
        var compact = OpenMedium(window);
        Assert.True(compact.Panel!.SearchIsOpen); // плейлистов нет — место под поиск
        compact.Close();
        await window.Library!.Run(r => r.CreatePlaylist("Один", null));
        await window.ReloadAsync();
        compact = OpenMedium(window);
        var panel = compact.Panel!;
        panel.Select(panel.Options.First(o => o.Source is TrackSource.AllTracks));
        await WaitUntil(() => !panel.IsLoading && panel.VisibleRows.Count == 20, "все треки");
        Assert.False(panel.SearchIsOpen);
        Click(compact, panel.SearchButton);
        Assert.True(panel.SearchIsOpen);
        Assert.True(panel.SearchBox.IsFocused);
        panel.ApplySearchNow("нет такого трека 123");
        Assert.Empty(panel.VisibleRows);
        panel.List.Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.True(panel.SearchIsOpen); // есть текст — поле видно
        panel.SearchBox.Focus();
        compact.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(panel.SearchIsOpen);
        Assert.Equal(20, panel.VisibleRows.Count);
        compact.Close();
        window.Close();
    }

    /// <summary>«Вид → Отбор» и кнопка — одно и то же состояние; значок — третий в капсуле видов при любой ширине (как на Mac), имя — в подсказке.</summary>
    [AvaloniaTheory]
    [InlineData(760)]
    [InlineData(960)]
    [InlineData(1093)]
    [InlineData(1280)]
    public async Task SelectionIsVisibleAndInViewMenu(double width)
    {
        var window = await OpenDemoAsync(20);
        window.Width = width;
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        var toggle = window.SelectionToggle!;
        var left = toggle.TranslatePoint(new Point(0, 0), window)!.Value.X;
        Assert.True(toggle.IsEffectivelyVisible && left >= 0 && left + toggle.Bounds.Width <= width, $"«Отбор» за краем: {left:0}+{toggle.Bounds.Width:0} при {width}");
        Assert.Same(window.ViewListButton.Parent, toggle.Parent);
        Assert.StartsWith("Отбор", ToolTip.GetTip(toggle) as string);
        Assert.False(window.SelectionViewOn);
        window.RunMenuCommand("selectionView");
        Assert.True(window.SelectionViewOn);
        Assert.True(toggle.IsChecked);
        Assert.False(window.ViewListButton.IsChecked); // в капсуле горит что-то одно
        Assert.True((window.MenuCommands["selectionView"].IsChecked!()));
        Click(window, toggle);
        Assert.True(window.ViewListButton.IsChecked);
        Assert.False(window.SelectionViewOn);
        Assert.False((window.MenuCommands["selectionView"].IsChecked!()));
        window.RunMenuCommand("selectionView");
        await WaitUntil(() => window.Library!.Run(r => r.Setting(MainWindow.SelectionViewSettingKey)).Result == "1", "режим сохранён");
        window.Close();
    }

    /// <summary>Столбец «Волна»: с метками, без меток, без файла; новая метка видна сразу; скрывается; большой список не грузит все строки.</summary>
    [AvaloniaFact]
    public async Task WaveColumnShowsCuesOfVisibleRows()
    {
        var window = await OpenDemoAsync(5000);
        window.Width = 1600;
        Assert.False(window.WaveColumnOn);
        var first = window.VisibleRows[0].Track;
        await window.Library!.Run(r =>
        {
            r.SaveCue(new Donskikh.Core.DJ.CuePoint { TrackId = first.Id, Kind = Donskikh.Core.DJ.CueKind.Hot, Slot = 0, Start = first.Duration * 0.25 }, first.Duration);
            return r.SaveCue(new Donskikh.Core.DJ.CuePoint { TrackId = first.Id, Kind = Donskikh.Core.DJ.CueKind.Loop, Slot = 0, Start = first.Duration * 0.5, End = first.Duration * 0.6 }, first.Duration);
        });
        window.RunMenuCommand("waveColumn");
        Assert.True(window.WaveColumnOn);
        List<MiniWaveView> Waves()
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            return window.TrackGrid.GetVisualDescendants().OfType<MiniWaveView>().Where(w => w.IsEffectivelyVisible && w.Track != null).ToList();
        }
        await WaitUntil(() => Waves().FirstOrDefault(w => w.Track!.Id == first.Id)?.MarkCount == 2, "метка и петля первой строки");
        Assert.InRange(Waves().Count, 5, 80); // только видимые строки
        Assert.Equal(0, Waves().First(w => w.Track!.Id == window.VisibleRows[1].Track.Id).MarkCount);
        Assert.InRange(window.RowCuesCached, 5, 200);

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 5000; i += 250) { window.TrackGrid.ScrollIntoView(window.VisibleRows[i], null); Dispatcher.UIThread.RunJobs(); }
        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds < 4000, $"прокрутка 5000 строк — {watch.ElapsedMilliseconds} мс");
        window.RunMenuCommand("waveColumn");
        Assert.Empty(Waves());
        window.Close();
    }

    /// <summary>«№» не растягивается: у тестера он занял треть таблицы; сохранённая раньше ширина не возвращается.</summary>
    [AvaloniaFact]
    public async Task NumberColumnKeepsItsWidth()
    {
        var window = await OpenDemoAsync(20);
        var num = window.TrackGrid.Columns.First(c => (string?)c.Tag == "num");
        var width = num.ActualWidth;
        Assert.False(num.CanUserResize);
        window.ApplySavedColumns("num:1:310|title:1:200|bpm:1:90");
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        Assert.InRange(num.ActualWidth, 20, width + 1);
        window.Close();
    }
}

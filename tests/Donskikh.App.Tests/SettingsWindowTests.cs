using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.Database;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>
/// Окно «Настройки» и эквалайзер (0.21.0): робот открывает окно, как человек (Ctrl+,), переключает настройки и
/// проверяет, что они действуют на плеер, таблицу и медиатеку и сохраняются.
/// </summary>
public sealed class SettingsWindowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-settings-").FullName;

    public SettingsWindowTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "SettingsTest");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 20_000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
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

    private static SettingsWindow OpenTab(MainWindow window, SettingsWindow.Tab tab)
    {
        window.OpenSettings(tab);
        Dispatcher.UIThread.RunJobs();
        var settings = Assert.IsType<SettingsWindow>(window.SettingsWindowInstance);
        Assert.Equal(tab, settings.SelectedTab);
        Assert.NotNull(settings.TabFor(tab).Content);
        return settings;
    }

    private static ToggleSwitch Toggle(Window window, string name) =>
        window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == name);

    private static ComboBox ComboWith(Window window, string item) =>
        window.GetVisualDescendants().OfType<ComboBox>().First(c => c.Items.OfType<object>().Any(i => i as string == item));

    [AvaloniaFact]
    public async Task CtrlCommaOpensOneSettingsWindowWithSixWorkingTabs()
    {
        var window = await OpenDemoAsync(5);
        window.KeyPressQwerty(PhysicalKey.Comma, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        var settings = Assert.IsType<SettingsWindow>(window.SettingsWindowInstance);
        Assert.Equal(SettingsWindow.Tab.General, settings.SelectedTab);
        // Второй раз — то же окно, не второе.
        window.OpenSettings();
        Assert.Same(settings, window.SettingsWindowInstance);
        foreach (var tab in Enum.GetValues<SettingsWindow.Tab>())
        {
            settings.Select(tab);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(settings.TabFor(tab).Content);
        }
        Assert.Equal(6, Enum.GetValues<SettingsWindow.Tab>().Length);
        // Старые входы ведут в новое окно: «Настройки автосведения» → вкладка «Автосведение».
        window.OpenAutomixSettings();
        Assert.Equal(SettingsWindow.Tab.Automix, settings.SelectedTab);
        Assert.NotEmpty(settings.GetVisualDescendants().OfType<AutomixSettingsPanel>());
        settings.Close();
        Assert.Null(window.SettingsWindowInstance);
        window.Close();
    }

    [AvaloniaFact]
    public async Task PlaybackTogglesDriveThePlayerAndAreSaved()
    {
        var window = await OpenDemoAsync(5);
        var player = window.Player!;
        Assert.True(player.Gapless);
        Assert.False(player.SkipSilence);
        var settings = OpenTab(window, SettingsWindow.Tab.Playback);
        Toggle(settings, "Без паузы между треками (gapless)").IsChecked = false;
        Toggle(settings, "Не переходить к следующему треку").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.False(player.Gapless);
        Assert.True(player.StopAfterTrack);
        // Запись в базу идёт в очереди — ждём её без блокировки потока окна.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string? saved;
        while ((saved = await window.Library!.Run(r => r.Setting("win.gapless"))) != "0" && watch.ElapsedMilliseconds < 10_000) await Task.Delay(20);
        Assert.Equal("0", saved);
        Toggle(settings, "Не переходить к следующему треку").IsChecked = false;
        Toggle(settings, "Без паузы между треками (gapless)").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(player.Gapless);
        // ReplayGain теперь здесь (а не в окне эквалайзера).
        var mode = ComboWith(settings, "По альбому");
        mode.SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(Core.Sound.ReplayGainMode.Album, player.ReplayGain.Mode);
        mode.SelectedIndex = 0;
        settings.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task SkipSilenceTrimsSegmentButManualBoundsWin()
    {
        var window = await OpenDemoAsync(1);
        var player = window.Player!;
        var analyzed = new Track { Id = 1, FilePath = "/m/a.mp3", Title = "A", Format = "MP3", Duration = 120, CueIn = 2.5, CueOut = 110 };
        var manual = analyzed with { PlayStart = 10, PlayEnd = 60 };
        var noSilence = analyzed with { CueIn = 0.01, CueOut = 119.99 };
        // Без await между включением и выключением: значение общее для программы, другие проверки его не застанут.
        try
        {
            Assert.Equal((null, null), PlayerController.Segment(analyzed));
            player.SkipSilence = true;
            Assert.Equal((2.5, 110.0), PlayerController.Segment(analyzed));
            Assert.Equal((10.0, 60.0), PlayerController.Segment(manual));
            Assert.Equal((null, null), PlayerController.Segment(noSilence));
            Assert.Equal((32.5, 140.0), PlayerController.Segment(analyzed with { CueStart = 30, CueEnd = 150 }));
        }
        finally { player.SkipSilence = false; }
        Assert.Equal((null, null), PlayerController.Segment(analyzed));
        window.Close();
    }

    [AvaloniaFact]
    public async Task ListTextSizeAndFollowModeChangeTheTable()
    {
        var window = await OpenDemoAsync(5);
        Assert.Equal(13, window.TrackGrid.FontSize);
        var settings = OpenTab(window, SettingsWindow.Tab.General);
        var size = ComboWith(settings, "Очень крупный");
        Assert.Equal(4, size.ItemCount);
        size.SelectedIndex = 3;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(17, window.TrackGrid.FontSize);
        Assert.Equal(34, window.TrackGrid.RowHeight);
        Assert.Equal(17, UiSettings.Load().ListTextSize);
        ComboWith(settings, "Не прокручивать").SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(UiSettings.FollowOff, UiSettings.Load().FollowPlaying);
        Toggle(settings, "Спрашивать «Закрыть плеер?» при выходе").IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(UiSettings.Load().ConfirmQuit);
        settings.Close();
        window.Close();
        // Новый запуск берёт сохранённый размер.
        var again = await OpenDemoAsync(5);
        Assert.Equal(17, again.TrackGrid.FontSize);
        again.Close();
    }

    [AvaloniaFact]
    public async Task ColorSchemeCardsApplyAccentWithoutRestart()
    {
        var window = await OpenDemoAsync(3);
        var settings = OpenTab(window, SettingsWindow.Tab.General);
        try
        {
            var indigo = settings.GetVisualDescendants().OfType<Button>().First(b => Avalonia.Automation.AutomationProperties.GetName(b) == L.T("Индиго"));
            indigo.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("indigo", UiSettings.Load().Theme.Preset);
            var accent = Assert.IsAssignableFrom<ISolidColorBrush>(Application.Current!.FindResource("Accent"));
            Assert.Equal(Color.FromRgb(0x7C, 0x6C, 0xFF), accent.Color);
            // Кружок оттенка — тоже сразу.
            var light = settings.GetVisualDescendants().OfType<Button>().First(b => Avalonia.Automation.AutomationProperties.GetName(b) == L.T("Светлый"));
            light.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("light", UiSettings.Load().Theme.AccentId);
            Assert.Equal(Color.FromRgb(0x9D, 0x90, 0xFF), ((ISolidColorBrush)Application.Current!.FindResource("Accent")!).Color);
        }
        finally
        {
            // Цвета приложения общие для всех проверок — вернуть «Лайм на графите».
            window.ApplyThemeLive(ThemeSettings.Default("lime"));
        }
        Assert.Equal(Color.FromRgb(0xB8, 0xF0, 0x4A), ((ISolidColorBrush)Application.Current!.FindResource("Accent")!).Color);
        settings.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task LibraryTabWatchToggleAndBackupsWork()
    {
        var window = await OpenDemoAsync(3);
        var settings = OpenTab(window, SettingsWindow.Tab.Library);
        Assert.True(window.Library!.WatchEnabled);
        Toggle(settings, "Следить за папками (новые файлы появляются сразу)").IsChecked = false;
        Toggle(settings, "Проверять папки при запуске").IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.Library.WatchEnabled);
        Assert.False(UiSettings.Load().WatchFolders);
        Assert.False(UiSettings.Load().RescanOnLaunch);
        var backups = settings.GetVisualDescendants().OfType<BackupsSettingsPanel>().Single();
        backups.ScheduleBox.SelectedIndex = 2; // каждую неделю
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(UiSettings.BackupWeekly, UiSettings.Load().AutoBackup);
        Assert.Equal(TimeSpan.FromDays(7), UiSettings.Load().AutoBackupInterval);
        var path = await window.Library.Run(r => LibraryBackup.Create(r.Database, LibraryBackup.ManualKind));
        backups.Refresh();
        Assert.Contains(backups.Backups, b => b.Path == path);
        await backups.DeleteBackupAsync(path);
        Assert.False(File.Exists(path));
        Assert.DoesNotContain(backups.Backups, b => b.Path == path);
        settings.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task KeysTabHasReferenceTableAndControllerTabHasXP2Layout()
    {
        var window = await OpenDemoAsync(1);
        var settings = OpenTab(window, SettingsWindow.Tab.Keys);
        var texts = settings.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains(L.T("Сочетания в окне плеера"), texts);
        Assert.Contains("Ctrl+,", texts);
        settings.Select(SettingsWindow.Tab.Controller);
        Dispatcher.UIThread.RunJobs();
        texts = settings.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.All(SettingsWindow.XP2Layout, row => Assert.Contains(L.T(row.Action), texts));
        Toggle(settings, "Подключать MIDI-контроллеры").IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.ControllerEnabled);
        Assert.Equal(L.T("Выключено"), window.ControllerStatus);
        settings.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task EqualizerShowsValuesCurveAndGroupedPresets()
    {
        var window = await OpenDemoAsync(1);
        window.OpenEqualizer();
        Dispatcher.UIThread.RunJobs();
        var eq = Assert.IsType<EqualizerWindow>(window.EqualizerWindowInstance);
        // ReplayGain ушёл в настройки: в окне эквалайзера его нет.
        Assert.DoesNotContain(eq.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("ReplayGain") == true);
        Assert.Equal(L.T("Эквалайзер выключен"), eq.Curve.Caption);
        eq.Sliders[1].Value = 4.1; // 25 Гц
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("+4.1", eq.BandValues[0].Text);
        Assert.True(eq.EnabledSwitch.IsChecked);
        Assert.Equal(L.T("АЧХ"), eq.Curve.Caption);
        // Правый щелчок «Сбросить полосу» — 0 дБ.
        eq.ResetBand(0);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, window.Player!.Equalizer.Gains[0]);
        Assert.Equal("0", eq.BandValues[0].Text);
        // Группы пресетов: заголовки не выбираются.
        var items = eq.PresetBox.Items.OfType<ComboBoxItem>().ToList();
        Assert.Contains(items, i => !i.IsEnabled && (i.Content as TextBlock)?.Text == L.T("Встроенные"));
        Assert.DoesNotContain(items, i => !i.IsEnabled && (i.Content as TextBlock)?.Text == L.T("Мои пресеты")); // своих ещё нет
        window.Player.SaveUserPreset("Мой");
        eq.Reset();
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(eq.PresetBox.Items.OfType<ComboBoxItem>(), i => !i.IsEnabled && (i.Content as TextBlock)?.Text == L.T("Мои пресеты"));
        Assert.Equal("flat", window.Player.Equalizer.PresetId);
        eq.Close();
        window.Close();
    }

    [Fact]
    public void ListTextSizeIsClampedToSteps()
    {
        Assert.Equal(17, new UiSettings { ListTextSize = 100 }.ListTextSizeClamped);
        Assert.Equal(11, new UiSettings { ListTextSize = 1 }.ListTextSizeClamped);
        Assert.Equal(13, new UiSettings().ListTextSizeClamped);
        Assert.Null(new UiSettings { AutoBackup = UiSettings.BackupOff }.AutoBackupInterval);
        Assert.Equal(TimeSpan.FromHours(24), new UiSettings().AutoBackupInterval);
    }
}

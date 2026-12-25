using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.Library;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>Отчёты тестера на 0.19.3 (16.12.2026: 10b08d, f51bd5, 24bba8).</summary>
public sealed class TesterFeedback0193Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-fb3-").FullName;

    public TesterFeedback0193Tests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "Feedback3");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static void Render()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenDemoAsync(int count)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, count));
        window.Show();
        await TesterFeedback0191Tests.WaitUntil(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == count, "строки");
        return window;
    }

    private static CompactPlayerWindow OpenMedium(MainWindow window)
    {
        window.ShowCompact(CompactMode.Medium);
        Render();
        return Assert.IsType<CompactPlayerWindow>(window.CompactWindow);
    }

    private static Button ByTip(Window window, string tip) =>
        window.GetVisualDescendants().OfType<Button>().First(b => b is not Avalonia.Controls.Primitives.ToggleButton && ToolTip.GetTip(b) as string == tip);

    /// <summary>f51bd5: «кнопка авто растягивается в конце сведения». Ширина одна и та же от ожидания до 100 %, и при повторах на 99 %.</summary>
    [AvaloniaFact]
    public async Task AutomixButtonKeepsItsWidthDuringTransition()
    {
        var window = await OpenDemoAsync(5);
        var player = window.Player!;
        player.Automix = player.Automix with { IsEnabled = true };
        var button = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AutomixButton")!;
        var bar = window.FindControl<Border>("AutomixProgress")!;
        Render();
        var idle = button.Bounds.Width;
        var widths = new List<double>();
        void Show(MixState state)
        {
            window.ShowMixState(state);
            Render();
            widths.Add(button.Bounds.Width);
        }
        Show(new MixState.Prepared("трек", AutomixMode.Crossfade, 6));
        for (var p = 0; p <= 100; p += 5) Show(new MixState.Mixing("трек", AutomixMode.Crossfade, p / 100.0));
        for (var i = 0; i < 30; i++) Show(new MixState.Mixing("трек", AutomixMode.Crossfade, 0.99));
        Assert.True(idle > 40, $"ширина {idle}");
        Assert.All(widths, w => Assert.Equal(idle, w, 1));
        Assert.True(bar.IsVisible);
        Assert.Equal(0.99, Assert.IsType<ScaleTransform>(bar.RenderTransform).ScaleX, 3);
        Show(new MixState.Idle());
        Assert.False(bar.IsVisible);
        window.Close();
    }

    private static void RightClick(Window window, Control target)
    {
        var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        window.MouseMove(center);
        window.MouseDown(center, Avalonia.Input.MouseButton.Right);
        window.MouseUp(center, Avalonia.Input.MouseButton.Right);
        Render();
    }

    /// <summary>24bba8: в среднем плеере у AUTO — то же меню, что в главном окне, и режим применяется.</summary>
    [AvaloniaFact]
    public async Task MediumAutomixHasTheSameMenu()
    {
        var window = await OpenDemoAsync(5);
        var player = window.Player!;
        player.Automix = player.Automix with { IsEnabled = false };
        var compact = OpenMedium(window);
        var menu = compact.AutoButton.ContextMenu!;
        RightClick(compact, compact.AutoButton);
        Assert.True(menu.IsOpen);
        var items = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(AutomixModes.All.Select(m => L.T(m.Title())).Append(L.T("Настройки автосведения…")), items.Select(i => i.Header as string));
        Assert.All(items, i => Assert.True(i.Bounds.Height > 5 && TopLevel.GetTopLevel(i) != null, $"{i.Header} не на экране"));
        var mode = AutomixModes.All.Last();
        items[^2].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.True(player.Automix.IsEnabled);
        Assert.Equal(mode, player.Automix.Mode);
        menu.Close();
        Render();
        RightClick(compact, compact.AutoButton);
        Assert.Equal(L.T(mode.Title()), menu.Items.OfType<MenuItem>().Single(i => i.IsChecked).Header as string);
        menu.Close();
        compact.Close();
        window.Close();
    }

    /// <summary>10b08d: «кнопка стоп не работает, только пауза» — настоящая кнопка в обоих окнах: тишина и начало трека.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopButtonStopsAndRewinds(bool medium)
    {
        var music = MakeMusic(2);
        var window = new MainWindow(new StartupOptions(music, false, null));
        window.Show();
        await TesterFeedback0191Tests.WaitUntil(() => window.Library != null && window.VisibleRows.Count == 2, "два трека");
        var player = window.Player!;
        player.Volume = 0;
        Window host = medium ? OpenMedium(window) : window;
        var button = ByTip(host, L.T("Остановить"));
        window.PlayFromList(window.VisibleRows[0].Track);
        await TesterFeedback0191Tests.WaitUntil(() => player.IsPlaying, "игра началась");
        MainWindowTests.SkipWithoutSound(window, player);
        player.Seek(0.4);
        await TesterFeedback0191Tests.WaitUntil(() => player.Position.TotalSeconds > 3, "перемотка");
        Assert.True(button.IsEffectivelyVisible && button.Bounds.Width > 10);
        TesterFeedback0191Tests.Click(host, button);
        await TesterFeedback0191Tests.WaitUntil(() => player.IsSilent && player.Position.TotalSeconds < 0.2, "тишина и начало: " + player.SoundState, 2000);
        Assert.False(player.IsPlaying);
        if (medium) window.CompactWindow!.Close();
        window.Close();
    }

    private string MakeMusic(int count)
    {
        var music = Directory.CreateDirectory(Path.Combine(_dir, "Музыка " + Guid.NewGuid().ToString("N")[..6])).FullName;
        for (var i = 1; i <= count; i++) TesterFeedback0191Tests.WriteTone(Path.Combine(music, $"{i}.wav"), 200 * i, 10);
        return music;
    }

    /// <summary>10b08d: папка и отдельные файлы в средний плеер — в очередь, в открытый плейлист, в медиатеку; повтор не теряется.</summary>
    [AvaloniaFact]
    public async Task MediumAcceptsFilesAndFolders()
    {
        var window = await OpenDemoAsync(5);
        var player = window.Player!;
        var playlist = await window.Library!.Run(r => r.CreatePlaylist("Набор", null));
        await window.ReloadAsync();
        var compact = OpenMedium(window);
        var panel = compact.Panel!;
        Assert.True(Avalonia.Input.DragDrop.GetAllowDrop(compact));

        panel.Select(PanelSource.Queue);
        var before = player.QueueTracks.Count;
        await compact.AcceptDropAsync([MakeMusic(3)]);
        Assert.Equal(before + 3, player.QueueTracks.Count);

        panel.Select(panel.Options.First(o => o.PlaylistId == playlist));
        await compact.AcceptDropAsync([MakeMusic(2), Path.Combine(MakeMusic(1), "1.wav")]);
        await TesterFeedback0191Tests.WaitUntil(() => !panel.IsLoading && panel.VisibleRows.Count == 3, "3 трека в плейлисте");
        Assert.Equal(before + 3, player.QueueTracks.Count);
        Assert.Contains("Набор", panel.SummaryText);

        panel.Select(panel.Options.First(o => o.Source is TrackSource.AllTracks));
        await compact.AcceptDropAsync([MakeMusic(2)]);
        Assert.Equal(5 + 3 + 3 + 2, window.AllTracksForPanel.Count);
        Assert.Equal(before + 3, player.QueueTracks.Count);

        await compact.AcceptDropAsync([]); // ссылка из браузера вместо файла — подсказка, а не молчание
        Assert.Contains("Проводника", panel.SummaryText);
        compact.Close();
        window.Close();
    }

    /// <summary>В журнал попадает настоящая причина, спрятанная внутри TypeInitializationException.</summary>
    [Fact]
    public void NeuralFailureNamesTheMissingLibrary()
    {
        var text = Donskikh.Audio.Analysis.BeatThisTracker.DescribeFailure(
            new TypeInitializationException("NativeMethods", new DllNotFoundException("onnxruntime: не найден модуль")));
        Assert.Contains("DllNotFoundException: onnxruntime", text);
    }
}

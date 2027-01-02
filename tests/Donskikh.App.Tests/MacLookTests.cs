using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>Вид главного окна и плеера как на Mac (0.19.18): выделение по фокусу, боковая панель, сортировка, панель плеера.</summary>
public sealed class MacLookTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-maclook-").FullName;

    public MacLookTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UiTest");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (watch.ElapsedMilliseconds > 20_000) throw new TimeoutException($"Не дождались: {what}");
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }
        Settle();
    }

    private static void Settle()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenAsync(int demo, double width = 1320)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, demo)) { Width = width, Height = 820 };
        window.Show();
        await Until(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == demo, "медиатека");
        return window;
    }

    private static Color Res(string key) => ((ISolidColorBrush)Application.Current!.FindResource(key)!).Color;
    private static Color Ink(TextBlock t) => ((ISolidColorBrush)t.Foreground!).Color;

    private static DataGridRow Row(MainWindow window, TrackRow row) =>
        window.TrackGrid.GetVisualDescendants().OfType<DataGridRow>().First(r => ReferenceEquals(r.DataContext, row));

    private static TextBlock Text(DataGridRow row, string text) =>
        row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == text);

    /// <summary>Снимок для глаз — только если задана папка DONSKIKH_TOUR_SHOTS.</summary>
    private static void Shot(Window window, string name)
    {
        if (TestAppBuilder.ShotsFolder is not { } dir) return;
        Settle();
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Width, (int)window.Height));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(dir, name + ".png"), new PngBitmapEncoderOptions());
    }

    private static async Task PlayToneAsync(MainWindow window, string dir)
    {
        var path = Path.Combine(dir, "Artik & Asti - Небо.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        var id = (await window.Library!.Run(r => new Core.Library.LibraryImporter(r.Database).ImportFiles([path]))).First();
        await window.ReloadAsync();
        window.PlayFromList(window.VisibleRows.First(r => r.Track.Id == id));
        await Until(() => window.Player!.CurrentTrack?.Id == id, "трек играет");
        window.TrackGrid.ScrollIntoView(window.VisibleRows.First(r => r.Track.Id == id), null);
        Settle();
    }

    /// <summary>Список с фокусом — подложка цвета схемы и тёмный текст; поиск, панель или другое окно — серая подложка, обычный текст.</summary>
    [AvaloniaFact]
    public async Task SelectionFollowsFocusAsOnMac()
    {
        var window = await OpenAsync(30);
        var row = window.VisibleRows[1];
        window.TrackGrid.SelectedItem = row;
        Assert.Contains("hot", window.SidebarPanel.Classes); // сразу после запуска работают с панелью, как на Mac
        window.TrackGrid.Focus();
        Settle();
        Assert.Contains("hot", window.TrackGrid.Classes);
        Assert.DoesNotContain("hot", window.SidebarPanel.Classes);
        var shown = Row(window, row);
        Assert.Equal(Res("SelectionInk"), Ink(Text(shown, row.Track.DisplayTitle)));
        Assert.Equal(Res("SelectionInk"), Ink(Text(shown, row.Track.DisplayArtist)));
        Assert.Equal(((ISolidColorBrush)Application.Current!.FindResource("SelectionInk2")!).Opacity,
            ((ISolidColorBrush)Text(shown, row.Track.DurationText).Foreground!).Opacity);
        Assert.Equal(Res("SelectionInk"), Ink(Text(shown, row.Track.Format)));
        Assert.Equal(Res("SelectionInk"), ((ISolidColorBrush)shown.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("rowListen")).GetVisualDescendants().OfType<PathIcon>().First().Foreground!).Color);
        Shot(window, "1-список-с-фокусом");

        window.PlayButton.Focus(); // кнопка выделение не гасит
        Settle();
        Assert.Contains("hot", window.TrackGrid.Classes);
        window.SearchBox.Focus();
        Settle();
        Assert.DoesNotContain("hot", window.TrackGrid.Classes);
        Assert.Equal(Res("TextPrimary"), Ink(Text(shown, row.Track.DisplayTitle)));
        window.LibraryList.Focus();
        window.LibraryList.ContainerFromIndex(1)!.Focus();
        Settle();
        Assert.Contains("hot", window.SidebarPanel.Classes);
        window.Close();
    }

    /// <summary>У играющего цветом только название, вместо номера — динамик; без трека — подсказка и серый круг.</summary>
    [AvaloniaFact]
    public async Task PlayingRowAndPlayerBar()
    {
        var window = await OpenAsync(30);
        Assert.Equal("Трек не выбран", window.NowTitle.Text);
        Assert.Contains("idle", window.PlayButton.Classes);
        await PlayToneAsync(window, _dir);
        Assert.DoesNotContain("idle", window.PlayButton.Classes);
        var track = window.Player!.CurrentTrack!;
        Assert.Equal(track.Title, window.NowTitle.Text);
        window.TrackGrid.SelectedItem = null;
        Settle();
        var row = Row(window, window.VisibleRows.First(r => r.Track.Id == track.Id));
        Assert.Equal(Res("Accent"), Ink(Text(row, track.DisplayTitle)));
        Assert.Equal(Res("TextSecondary"), Ink(Text(row, track.DurationText)));
        Assert.Contains(row.GetVisualDescendants().OfType<PathIcon>(), i => i.IsEffectivelyVisible && ReferenceEquals(i.Data, Application.Current!.FindResource("IconVolumeMax")));
        window.Player.Automix = window.Player.Automix with { IsEnabled = true };
        window.Player.StopAfterTrack = true;
        Shot(window, "2-играет");
        window.SetSelectionView(true);
        await Until(() => window.SelectionList!.GetVisualDescendants().OfType<MiniWaveView>().Any(), "«Отбор»");
        window.SelectionList!.SelectedIndex = 2;
        window.SelectionList.ContainerFromIndex(2)!.Focus();
        Shot(window, "3-отбор-с-фокусом");
        window.Close();
    }

    /// <summary>Кнопки плеера не наезжают друг на друга и на название при любой ширине; волна — во всю ширину под ними.</summary>
    [AvaloniaTheory]
    [InlineData(760, 70)]
    [InlineData(960, 120)]
    [InlineData(1093, 150)]
    [InlineData(1320, 250)]
    public async Task PlayerBarFits(double width, double title)
    {
        var window = await OpenAsync(5, width);
        window.ShowCuePads(true);
        await PlayToneAsync(window, _dir);
        Rect Box(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
        var (now, buttons, tools, wave) = (Box(window.NowPanel), Box(window.TransportButtons), Box(window.ToolButtons), Box(window.Waveform));
        Assert.True(now.Right <= buttons.X, $"название {now} под кнопками {buttons}");
        Assert.True(now.Width >= title, $"названию мало места: {now.Width:0}");
        Assert.True(buttons.Right <= tools.X, $"кнопки {buttons} наезжают на значки {tools}");
        Assert.True(tools.Right <= width, $"значки за краем: {tools}");
        Assert.True(wave.Y >= buttons.Bottom, $"волна {wave} под кнопками {buttons}");
        Assert.True(wave.Width > width * 0.68, $"волна узкая: {wave.Width:0}");
        if (width >= 960) Assert.True(window.CuePads!.Bounds.Width <= width - 32, $"панель меток не помещается: {window.CuePads.Bounds.Width:0}");
        Shot(window, $"4-ширина-{width:0}");
        window.Close();
    }

    /// <summary>Широкая волна не включает цикл кадров для обычной песни: 02.01.2027 окно из-за него брало 34 % ядра вместо 20.</summary>
    [AvaloniaFact]
    public async Task WideWaveDoesNotNeedFramesForSongs()
    {
        var window = await OpenAsync(5);
        Assert.True(window.Waveform.Bounds.Width > 1000);
        Assert.False(window.NeedsFrames(TimeSpan.FromSeconds(60)));
        Assert.False(window.NeedsFrames(TimeSpan.FromMinutes(4)));
        Assert.True(window.NeedsFrames(TimeSpan.FromSeconds(20))); // короткий звук — курсор быстрый, нужны кадры
        window.Close();
    }

    /// <summary>Боковая панель прячется кнопкой, меню и клавишами, тянется от 200 до 320 — и всё помнит после перезапуска.</summary>
    [AvaloniaFact]
    public async Task SidebarHidesAndRemembers()
    {
        var window = await OpenAsync(5);
        Assert.True(window.MenuCommands["sidebar"].IsChecked!());
        window.SetSidebarWidth(1000);
        Assert.Equal(320, window.SidebarPanel.Width);
        window.SetSidebarWidth(10);
        Assert.Equal(200, window.SidebarPanel.Width);
        window.RunMenuCommand("sidebar");
        Assert.False(window.SidebarPanel.IsVisible);
        await Until(() => window.LibrarySettingAsync(MainWindow.SidebarHiddenSettingKey).Result == "1", "запомнено");
        window.Close();
        var again = new MainWindow(new StartupOptions(null, false, null));
        again.Show();
        await Until(() => again.Library != null && again.ReloadCount > 0, "второй запуск");
        Assert.False(again.SidebarPanel.IsVisible);
        again.SidebarButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(again.SidebarPanel.IsVisible);
        again.Close();
    }

    /// <summary>Заголовок — открытый раздел; кнопка сортировки ставит тот же порядок, что меню «Медиатека», и загорается.</summary>
    [AvaloniaFact]
    public async Task TitleAndSortButton()
    {
        var window = await OpenAsync(30);
        Assert.Equal("Все треки", window.SectionTitleText.Text);
        window.RunMenuCommand("sortTempoUp");
        Assert.Contains("on", window.SortButton.Classes);
        Assert.Equal(3, window.SortBox.SelectedIndex);
        var tempos = window.VisibleRows.Select(r => r.Track.Bpm ?? 0).Where(b => b > 0).ToList();
        Assert.Equal(tempos.Order(), tempos);
        window.RunMenuCommand("sortNone");
        Assert.DoesNotContain("on", window.SortButton.Classes);
        window.ShowAlbumsView();
        await Until(() => window.ShownAlbums.Count > 0 && window.AltView.IsVisible, "сетка альбомов");
        Assert.Equal("Все треки", window.SectionTitleText.Text); // «Альбомы» — вид открытого списка, как на Mac
        window.Close();
    }

    /// <summary>Текст на подложке выделения читается в каждой схеме и оттенке (не меньше 4,5 : 1).</summary>
    [AvaloniaFact]
    public void SelectionInkIsReadableInEveryScheme()
    {
        foreach (var scheme in ThemeSettings.Schemes)
            foreach (var accent in scheme.Accents)
            {
                var resources = new ResourceDictionary();
                (ThemeSettings.Default(scheme.Id) with { AccentId = accent.Id }).Apply(resources);
                uint Rgb(string key) { var c = ((ISolidColorBrush)resources[key]!).Color; return (uint)(c.R << 16 | c.G << 8 | c.B); }
                var contrast = ThemeSettings.Contrast(Rgb("SelectionFill"), Rgb("SelectionInk"));
                Assert.True(contrast >= 4.5, $"{scheme.Id}/{accent.Id}: {contrast:0.0}");
            }
    }
}

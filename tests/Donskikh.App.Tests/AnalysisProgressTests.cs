using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.App.Tests;

/// <summary>0.19.14: шкала хода анализа в главном окне и среднем плеере (чат 27.12).</summary>
public sealed class AnalysisProgressTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-01914-").FullName;

    public AnalysisProgressTests()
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
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), what);
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void Render()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<MainWindow> OpenAsync(int count = 5)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, count));
        window.Show();
        await Until(() => window.Library != null && window.ReloadCount > 0 && window.VisibleRows.Count == count, "таблица");
        Render();
        return window;
    }

    [AvaloniaFact]
    public async Task MainWindowShowsBarWhileAnalysisRuns()
    {
        var window = await OpenAsync();
        await Until(() => window.Analysis is { IsRunning: false }, "свой анализ закончен");
        Assert.False(window.AnalysisBox.IsVisible);

        window.ShowAnalysisProgress(new(30, 120, "Песня", TimeSpan.FromMinutes(5)));
        Render();
        Assert.True(window.AnalysisBox.IsVisible && window.AnalysisStopButton.IsVisible);
        Assert.Equal((30d, 120d), (window.AnalysisBar.Value, window.AnalysisBar.Maximum));
        Assert.Contains("30", window.AnalysisText.Text);
        Assert.True(window.AnalysisBar.Bounds is { Height: <= 4, Width: > 50 }, $"шкала {window.AnalysisBar.Bounds}");

        window.ShowAnalysisProgress(null);
        Assert.False(window.AnalysisBox.IsVisible || window.AnalysisStopButton.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task MediumPlayerShowsBarAndStopsAnalysis()
    {
        var window = await OpenAsync();
        await Until(() => window.Analysis is { IsRunning: false }, "свой анализ закончен");
        window.ShowAnalysisProgress(new(10, 40, "Песня")); // анализ шёл ещё до открытия среднего плеера
        window.ShowCompact(CompactMode.Medium);
        var panel = window.CompactWindow!.Panel!;
        Render();
        Assert.True(panel.AnalysisIsShown);
        Assert.Equal((10d, 40d), (panel.AnalysisBar.Value, panel.AnalysisBar.Maximum));

        window.ShowAnalysisProgress(new(20, 40, "Другая", TimeSpan.FromMinutes(3)));
        Assert.Equal(20, panel.AnalysisBar.Value);
        Assert.Contains("20", panel.AnalysisText);

        panel.AnalysisStop.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.False(window.AutoAnalyze);
        Assert.Equal(MainWindow.AnalysisOffText, panel.SummaryText);

        window.ShowAnalysisProgress(null);
        Assert.False(panel.AnalysisIsShown);

        // Закрытый средний плеер на ход анализа больше не подписан.
        window.CompactWindow!.Close();
        Render();
        window.ShowAnalysisProgress(new(30, 40, "Ещё"));
        Assert.Equal(20, panel.AnalysisBar.Value);
        window.Close();
    }
}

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
        var strip = window.AnalysisStrip;
        Assert.False(strip.IsVisible);

        window.ShowAnalysisProgress(new(30, 120, "Песня", TimeSpan.FromMinutes(5)));
        foreach (var width in new[] { 1280d, 760d }) // в шапке обрезались время и кнопка — здесь всё видно и в самом узком окне
        {
            window.Width = width;
            Render();
            Assert.True(strip.IsVisible);
            foreach (Control c in new Control[] { strip.Bar, strip.Stop })
            {
                var at = c.TranslatePoint(default, window)!.Value;
                Assert.True(c.Bounds.Width > 0 && at.X >= 0 && at.X + c.Bounds.Width <= 250 && at.Y + c.Bounds.Height <= window.Bounds.Height, $"{c} {at} {c.Bounds}");
            }
            Assert.True(strip.Bar.Bounds is { Height: <= 4, Width: > 150 }, $"шкала {strip.Bar.Bounds}");
        }
        Assert.Equal((30d, 120d), (strip.Bar.Value, strip.Bar.Maximum));
        Assert.Contains("30", strip.Text);

        strip.Stop.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.False(window.AutoAnalyze);
        Assert.Equal(MainWindow.AnalysisOffText, window.StatusText.Text);
        window.ShowAnalysisProgress(null);
        Assert.False(strip.IsVisible);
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
        Assert.True(panel.AnalysisStrip.IsVisible);
        Assert.Equal((10d, 40d), (panel.AnalysisStrip.Bar.Value, panel.AnalysisStrip.Bar.Maximum));

        window.ShowAnalysisProgress(new(20, 40, "Другая", TimeSpan.FromMinutes(3)));
        Assert.Equal(20, panel.AnalysisStrip.Bar.Value);
        Assert.Contains("20", panel.AnalysisStrip.Text);

        panel.AnalysisStrip.Stop.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.False(window.AutoAnalyze);
        Assert.Equal(MainWindow.AnalysisOffText, panel.SummaryText);

        window.ShowAnalysisProgress(null);
        Assert.False(panel.AnalysisStrip.IsVisible);

        // Закрытый средний плеер на ход анализа больше не подписан.
        window.CompactWindow!.Close();
        Render();
        window.ShowAnalysisProgress(new(30, 40, "Ещё"));
        Assert.Equal(20, panel.AnalysisStrip.Bar.Value);
        window.Close();
    }
}

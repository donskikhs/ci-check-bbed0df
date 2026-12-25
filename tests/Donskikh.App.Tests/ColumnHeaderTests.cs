using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Donskikh.App.Tests;

/// <summary>
/// W6 (14.12), P3: заголовки колонок обрезались («Вр», «BP», «Фо») — шаблон DataGrid держал 32 пикселя под стрелку
/// сортировки даже без сортировки. Окна 1093×614 и 1024×600 — 1366×768 и 1280×750 при 125 %; 1280×720 — 1920×1080 при 150 %.
/// </summary>
public sealed class ColumnHeaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-hdr-").FullName;

    public ColumnHeaderTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "HeaderTest");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static double TextWidth(TextBlock shown)
    {
        var probe = new TextBlock { Text = shown.Text, FontSize = shown.FontSize, FontFamily = shown.FontFamily, FontWeight = shown.FontWeight };
        probe.Measure(Size.Infinity);
        return probe.DesiredSize.Width;
    }

    [AvaloniaTheory]
    [InlineData(1093, 614)]
    [InlineData(1024, 600)]
    [InlineData(1280, 720)]
    [InlineData(960, 600)]
    public async Task HeadersAreNotClipped(double width, double height)
    {
        var window = new MainWindow(new StartupOptions(null, false, null, 8)) { Width = width, Height = height };
        window.Show();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (window.VisibleRows.Count < 8 && watch.ElapsedMilliseconds < 20_000) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        Dispatcher.UIThread.RunJobs();
        // Со стрелкой сортировки — тоже без обрезки.
        var grid = window.GetVisualDescendants().OfType<DataGrid>().First(g => g.Columns.Count > 10);
        foreach (var c in grid.Columns.Where(c => c.Tag is "duration" or "bpm" or "format")) c.Sort(System.ComponentModel.ListSortDirection.Descending);
        Dispatcher.UIThread.RunJobs();
        var headers = window.GetVisualDescendants().OfType<DataGridColumnHeader>()
            .Where(h => h.Content is string { Length: > 1 } && h.IsVisible && h.Bounds.Width > 0).ToList();
        Assert.True(headers.Count >= 8, $"заголовков {headers.Count}");
        foreach (var header in headers)
        {
            var text = header.GetVisualDescendants().OfType<TextBlock>().First();
            Assert.True(text.Bounds.Width + 0.5 >= TextWidth(text),
                $"«{header.Content}» обрезан: место {text.Bounds.Width:0.0}, нужно {TextWidth(text):0.0} (окно {width}×{height})");
        }
        window.Close();
    }
}

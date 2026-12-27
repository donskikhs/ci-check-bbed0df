using Avalonia.Headless.XUnit;

namespace Donskikh.App.Tests;

/// <summary>
/// Обход окон со снимками без единого окна на экране (автор 27.12: «не мешать моему экрану»). Запускается один, стендом:
/// <c>DONSKIKH_TOUR_SHOTS=папка dotnet test --filter UiTourWithoutScreen</c>.
/// </summary>
public sealed class UiTourWithoutScreen
{
    [AvaloniaFact]
    public async Task AllWindowsAreShot()
    {
        Assert.SkipWhen(TestAppBuilder.ShotsFolder == null, "нужна папка снимков в DONSKIKH_TOUR_SHOTS");
        var shots = TestAppBuilder.ShotsFolder!;
        var data = Directory.CreateTempSubdirectory("donskikh-tour-").FullName;
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", data);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "Tour");
        var closed = new TaskCompletionSource();
        var window = new MainWindow(new StartupOptions(null, false, null, 300, UiTour: shots));
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        await closed.Task.WaitAsync(TimeSpan.FromMinutes(3), TestContext.Current.CancellationToken);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(data, recursive: true); } catch (IOException) { }
        Assert.True(Directory.GetFiles(shots, "*.png").Length >= 34, "снимков меньше, чем окон");
    }
}

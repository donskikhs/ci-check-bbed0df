using System.Diagnostics;
using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core.ExternalPlaylists;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>Окно «Найти треки…»: список и ссылка → найденное в демо-медиатеке → плейлист или выделение в списке. Сеть подменена.</summary>
public sealed class FindTracksWindowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-find-").FullName;
    private readonly Lazy<HttpClient> _http = MainWindow.YandexHttp;

    public FindTracksWindowTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UiFind");
        Answer((_, _) => throw new InvalidOperationException("тест не должен ходить в сеть"));
    }

    public void Dispose()
    {
        MainWindow.YandexHttp = _http;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => reply(request, ct);
    }

    private static void Answer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) =>
        MainWindow.YandexHttp = new(() => new HttpClient(new Fake(reply)));

    private static void Answer(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Answer((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") }));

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

    private static async Task<(MainWindow Main, FindTracksWindow Find, IReadOnlyList<Track> Unique)> OpenAsync()
    {
        var main = new MainWindow(new StartupOptions(null, false, null, 300));
        main.Show();
        await WaitUntil(() => main.Library != null && main.ReloadCount > 0 && main.VisibleRows.Count == 300, "демо-медиатека");
        var find = main.CreateFindTracksWindow();
        find.Show(main);
        // Треки, у которых исполнитель с названием в демо-медиатеке один: для них «найден» однозначен.
        var unique = main.AllTracks.Where(t => !t.IsMissing && t.Artist != null)
            .GroupBy(t => ExternalTrackMatcher.Split(t.Title).Core).Where(g => g.Count() == 1).Select(g => g.First()).ToList();
        return (main, find, unique);
    }

    private static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static string Line(Track t) => $"{t.Artist} — {t.Title}";

    [AvaloniaFact]
    public async Task ListBecomesPlaylistAndNotFoundIsCopied()
    {
        var (main, find, unique) = await OpenAsync();
        Assert.True(unique.Count >= 3, $"{unique.Count}");
        find.ListBoxText.Text = $"{Line(unique[1])}\n{Line(unique[0])}\nНикто — Нет такого\n{unique[2].Artist} — {unique[2].Title} (Club Mix)\n{Line(unique[1])}";
        Dispatcher.UIThread.RunJobs();
        Assert.False(find.FindButton.IsEnabled); // список свёрнут — не участвует
        find.ListSection.IsExpanded = true;
        Assert.True(find.FindButton.IsEnabled);
        Press(find.FindButton);
        await WaitUntil(() => find.ShowsResults, "итог");
        Assert.Equal("Найдено: 3 · похожих: 1 · не найдено: 1", find.Summary.Text);
        Assert.Equal([unique[1].Id, unique[0].Id], find.ChosenIds); // порядок списка, повтор — один раз
        Assert.Equal("Создать плейлист (2)", find.CreateButton.Content);
        Assert.Equal($"Никто — Нет такого{Environment.NewLine}{unique[2].Artist} — {unique[2].Title} (Club Mix)", find.LeftOutText);
        Press(find.CopyButton);
        await WaitUntil(() => true, "");
        Assert.Equal(find.LeftOutText, await find.Clipboard!.TryGetTextAsync());

        // Похожий выбирается в строке.
        var box = find.Results.GetVisualDescendants().OfType<ComboBox>().Single();
        Assert.Equal(0, box.SelectedIndex);
        box.SelectedIndex = 1;
        Assert.Equal([unique[1].Id, unique[0].Id, unique[2].Id], find.ChosenIds);
        Assert.Equal("Никто — Нет такого", find.LeftOutText);

        find.NameBox.Text = "Вечер";
        Press(find.CreateButton);
        await WaitUntil(() => !find.IsVisible && main.VisibleRows.Count == 3, "плейлист открыт");
        Assert.Equal([unique[1].Id, unique[0].Id, unique[2].Id], main.VisibleRows.Select(r => r.Track.Id));
        Assert.StartsWith("Плейлист «Вечер» создан", main.StatusText.Text);
        main.Close();
    }

    [AvaloniaFact]
    public async Task ShowSelectsFoundRowsInAllTracks()
    {
        var (main, find, unique) = await OpenAsync();
        main.SearchBox.Text = "такогонет";
        await WaitUntil(() => main.VisibleRows.Count == 0, "поиск отфильтровал");
        find.ListSection.IsExpanded = true;
        find.ListBoxText.Text = $"{Line(unique[0])}\n{Line(unique[2])}";
        await find.FindAsync();
        Press(find.ShowButton);
        await WaitUntil(() => main.VisibleRows.Count == 300 && main.TrackGrid.SelectedItems.Count == 2, "выделены два трека");
        await Task.Delay(250); // отложенный поиск (120 мс) не должен сбросить выделение
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { unique[0].Id, unique[2].Id }.Order(), main.TrackGrid.SelectedItems.OfType<TrackRow>().Select(r => r.Track.Id).Order());
        Assert.False(find.IsVisible);
        main.Close();
    }

    [AvaloniaFact]
    public async Task YandexLinkAndReadableErrors()
    {
        var (main, find, unique) = await OpenAsync();
        find.LinkBox.Text = "https://open.spotify.com/playlist/x";
        await find.FindAsync(); // не Яндекс — запроса нет (иначе подменённая сеть упала бы)
        Assert.Contains("Это не ссылка", find.ErrorText.Text);
        Assert.False(find.ShowsResults);

        find.LinkBox.Text = "https://music.yandex.ru/users/a/playlists/5";
        Answer("{}", HttpStatusCode.NotFound);
        await find.FindAsync();
        Assert.Contains("Плейлист не найден", find.ErrorText.Text);
        Assert.True(find.FindButton.IsEnabled);

        var t = unique[0];
        Answer(System.Text.Json.JsonSerializer.Serialize(new { result = new { title = "Сет", trackCount = 9, tracks = new[] { new { track = new { title = t.Title, artists = new[] { new { name = t.Artist } }, durationMs = t.Duration * 1000 } } } } }));
        await find.FindAsync();
        Assert.True(find.ShowsResults);
        Assert.False(find.ErrorText.IsVisible);
        Assert.Equal("Яндекс: Сет", find.NameBox.Text);
        Assert.Equal([t.Id], find.ChosenIds);
        Assert.Equal("Яндекс Музыка отдала 1 из 9 треков — остальные в список не попали.", find.Incomplete.Text);
        find.Close();
        main.Close();
    }

    [AvaloniaFact]
    public async Task ClosingWindowCancelsRequest()
    {
        var (main, find, _) = await OpenAsync();
        var canceled = false;
        var started = false;
        Answer(async (_, ct) =>
        {
            started = true;
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { canceled = true; throw; }
            return new HttpResponseMessage();
        });
        find.LinkBox.Text = "https://music.yandex.ru/users/a/playlists/5";
        var search = find.FindAsync();
        Assert.False(find.FindButton.IsEnabled);
        await WaitUntil(() => started, "запрос ушёл");
        find.Close();
        await search;
        Assert.True(canceled);
        Assert.False(find.ShowsResults);
        main.Close();
    }

    [AvaloniaFact]
    public async Task SingleTrackLinkReadsMissingIsrcFromTags()
    {
        var main = new MainWindow(new StartupOptions(null, false, null, 5));
        main.Show();
        await WaitUntil(() => main.Library != null && main.ReloadCount > 0 && main.VisibleRows.Count == 5, "демо");
        var path = Path.Combine(_dir, "kino.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "isrc", "tone-isrc.mp3"), path);
        await main.Library!.Run(r => r.UpsertTrack(MetadataReader.Read(path, null, 1) with { Title = "Gruppa krovi", Artist = "Kino", Isrc = null }));
        await main.ReloadAsync();
        var id = main.AllTracks.Single(t => t.FilePath == path).Id;

        // В медиатеке не записан гость: без кода — только похожий, с дочитанным кодом — тот же трек.
        Answer("""{"result":[{"id":"7","title":"Gruppa krovi","artists":[{"name":"Kino"},{"name":"Гость"}],"isrc":"GBAAA2400001"}]}""");
        var find = main.CreateFindTracksWindow();
        find.Show(main);
        find.LinkBox.Text = "https://music.yandex.ru/track/7";
        await find.FindAsync();
        Assert.Equal([id], find.ChosenIds);
        Assert.Equal("GBAAA2400001", main.AllTracks.Single(t => t.Id == id).Isrc);
        find.Close();
        main.Close();
    }

    [AvaloniaFact]
    public async Task ListFileIsReadAndTooBigIsRefused()
    {
        var (main, find, _) = await OpenAsync();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = Path.Combine(_dir, "сет.txt");
        File.WriteAllBytes(path, Encoding.GetEncoding(1251).GetBytes("Кино — Война"));
        await find.LoadListFileAsync(path);
        Assert.Equal("Кино — Война", find.ListBoxText.Text);
        using (var f = File.Create(path)) f.SetLength(FindTracksWindow.MaxListFile + 1);
        await find.LoadListFileAsync(path);
        Assert.Contains("слишком большой", find.ErrorText.Text);
        await find.LoadListFileAsync(Path.Combine(_dir, "нет.txt"));
        Assert.Contains("Не удалось открыть файл", find.ErrorText.Text);
        find.Close();
        main.Close();
    }

    [AvaloniaFact]
    public async Task MenuHasFindTracksAndWindowNamesNoOtherSources()
    {
        var (main, find, _) = await OpenAsync();
        Assert.Equal("Найти треки…", main.MenuCommands["findTracks"].Header());
        var texts = string.Join(" ", find.GetLogicalDescendants().Select(c => c switch { TextBlock t => t.Text, Button b => b.Content as string, TextBox b => b.PlaceholderText, _ => null }));
        foreach (var word in new[] { "Audius", "Bandcamp", "SoundCloud", "Jamendo", "Internet Archive", "MusicBrainz", "качать" })
            Assert.DoesNotContain(word, texts, StringComparison.OrdinalIgnoreCase);
        find.Close();
        main.Close();
    }
}

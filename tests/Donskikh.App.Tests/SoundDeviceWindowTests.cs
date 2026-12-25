using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Donskikh.Audio;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using static Donskikh.App.Tests.TesterFeedback0191Tests;

namespace Donskikh.App.Tests;

/// <summary>
/// Окно и медленная звуковая карта (W10 №10 и №11). Карта — подмена с барьером: пока он закрыт, карта «не отвечает», и
/// каждая проверка до его открытия прошла бы только у окна, которое карту не ждёт.
/// </summary>
public sealed class SoundDeviceWindowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-devices-").FullName;
    private readonly Func<string?, int, Action<Span<float>, int>, IDisposable>? _fallback = AudioOutput.Fallback;
    private readonly string? _refuse = AudioOutput.RefuseForTest;
    private readonly TimeSpan _exitWait = PlaybackService.ExitWait;
    private volatile List<AudioOutput.DeviceEntry> _cards = [new("Колонки", true, 2), new("Карта", false, 8), new("Наушники", false, 2)];
    private readonly List<string> _opened = [];
    private volatile string? _held, _broken;
    private readonly ManualResetEventSlim _answer = new();

    public SoundDeviceWindowTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "Devices");
        AudioOutput.RefuseForTest = "*";
        AudioOutput.DevicesForTest = () => _cards;
        AudioOutput.Fallback = (name, channels, _) =>
        {
            var card = name ?? "система";
            if (card == _held) _answer.Wait();
            if (card == _broken) throw new InvalidOperationException("карта занята");
            lock (_opened) _opened.Add($"{card}/{channels}");
            return new Card();
        };
    }

    private sealed class Card : IDisposable { public void Dispose() { } }

    public void Dispose()
    {
        _answer.Set();
        AudioOutput.Fallback = _fallback;
        AudioOutput.RefuseForTest = _refuse;
        AudioOutput.DevicesForTest = null;
        PlaybackService.ExitWait = _exitWait;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private bool Opened(string what) { lock (_opened) return _opened.Contains(what); }

    private async Task<(MainWindow Window, PlayerController Player)> OpenAsync()
    {
        var music = Directory.CreateDirectory(Path.Combine(_dir, "Музыка")).FullName;
        for (var i = 1; i <= 2; i++) WriteTone(Path.Combine(music, $"{i}.wav"), 200 * i, 10);
        var window = new MainWindow(new StartupOptions(music, false, null));
        window.Show();
        await WaitUntil(() => window.Library != null && window.VisibleRows.Count == 2, "треки");
        window.Player!.Service.ScanDevices = () => _cards;
        return (window, window.Player);
    }

    private static Track Track(MainWindow window, int index) => window.VisibleRows[index].Track;
    private static Task<string?> Saved(MainWindow window, string key) => window.Library!.Run(r => r.Setting(key));

    [AvaloniaFact]
    public async Task WindowPlaysAndChoosesWhileTheCardIsSilent()
    {
        var (window, player) = await OpenAsync();
        _held = "система";
        player.PlayList([Track(window, 0), Track(window, 1)], 0);
        Assert.True(player.IsPlaying);
        player.Next(); // другой трек, пока карта открывается
        Assert.Equal(1, player.QueueIndex);
        player.PreferredDevice = "Карта";
        player.ChannelPair = 1;
        Assert.Equal(("Карта", 1), (player.PreferredDevice, player.ChannelPair));
        window.BuildDeviceList();
        Assert.True(player.IsOutputBusy);
        Assert.True(string.IsNullOrEmpty(await Saved(window, "win.device")) && string.IsNullOrEmpty(await Saved(window, "win.channelPair")), "сохранено до ответа карты");
        _answer.Set();
        await WaitUntil(() => !player.IsOutputBusy && player.Service.OutputRoute == ("Карта", 1), "карта открыта");
        Assert.False(Opened("Карта/2"), "первый выбор сменён вторым — лишнего открытия нет");
        await WaitUntil(() => Saved(window, "win.channelPair").GetAwaiter().GetResult() == "1", "пара сохранена");
        Assert.True(player.IsPlaying);

        // Не открылась: настройка прежняя, выбор вернулся, музыка идёт.
        var messages = new List<string>();
        player.Message += messages.Add;
        _broken = "Наушники";
        player.PreferredDevice = "Наушники";
        await WaitUntil(() => messages.Count > 0, "сообщение");
        Assert.Contains("карта занята", messages[0]);
        Assert.Equal(("Карта", 1), (player.PreferredDevice, player.ChannelPair));
        Assert.Equal("1", await Saved(window, "win.channelPair"));
        Assert.True(player.IsPlaying);
        window.Close();
    }

    [AvaloniaFact]
    public async Task NoSoundAtAllPausesWithAMessage()
    {
        var (window, player) = await OpenAsync();
        var messages = new List<string>();
        player.Message += messages.Add;
        _broken = "система";
        player.PlayList([Track(window, 0)], 0);
        await WaitUntil(() => !player.IsPlaying, "пауза");
        Assert.Contains(L.T("Нет устройства вывода звука — подключите колонки или наушники."), messages);
        _broken = null;
        player.TogglePlayPause(); // подключили — «играть» пробует снова
        await WaitUntil(() => player.OutputDeviceName == "Колонки", "вывод открыт");
        Assert.True(player.IsPlaying);
        window.Close();
    }

    [AvaloniaFact]
    public async Task ClosingDoesNotWaitForASilentCard()
    {
        PlaybackService.ExitWait = TimeSpan.FromMilliseconds(50);
        var (window, player) = await OpenAsync();
        _held = "система";
        player.PlayList([Track(window, 0)], 0);
        player.StartPreview(Track(window, 1), 1);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close(); // барьер закрыт до конца теста
        await WaitUntil(() => closed, "окно закрылось");
        Assert.False(player.IsLoaded);
    }

    /// <summary>Список читается медленно: все три места показывают «…» и сами дополняются, когда он пришёл.</summary>
    [AvaloniaFact]
    public async Task MenusFillInWhenTheListArrives()
    {
        var (window, player) = await OpenAsync();
        if (player.DevicesKnown) Assert.Fail("список не должен читаться до первого вопроса");
        player.Service.ScanDevices = () => { _answer.Wait(); return _cards; };
        var flyout = window.FindControl<Button>("DeviceButton")!.Flyout!;
        flyout.ShowAt(window.FindControl<Button>("DeviceButton")!);
        var list = window.FindControl<StackPanel>("DeviceList")!;
        bool Listed() => list.Children.OfType<RadioButton>().Any(r => r.Content as string == "Наушники");
        bool Waiting() => list.Children.OfType<TextBlock>().Any(t => t.Text == "…");
        Assert.True(Waiting() && !Listed());

        window.OpenSettings(SettingsWindow.Tab.Playback);
        var settings = window.SettingsWindowInstance!;
        bool InSettings() => settings.GetVisualDescendants().OfType<ComboBox>().Any(c => c.Items.OfType<string>().Contains("Наушники"));
        await WaitUntil(() => settings.GetVisualDescendants().OfType<ComboBox>().Any(), "страница");
        Assert.False(InSettings());

        var compact = new CompactPlayerWindow(window, player, CompactMode.Medium);
        var menu = new MenuFlyout();
        compact.BuildDeviceMenu(menu);
        Assert.Contains(menu.Items.OfType<MenuItem>(), i => i.Header as string == "…");

        _answer.Set();
        await WaitUntil(() => InSettings() && (Listed() || !((Avalonia.Controls.Primitives.PopupFlyoutBase)flyout).IsOpen), "списки дополнились");
        window.BuildDeviceList();
        Assert.True(Listed() && !Waiting());
        compact.BuildDeviceMenu(menu);
        Assert.Contains(menu.Items.OfType<MenuItem>(), i => i.Header as string == "Наушники");
        settings.Close();
        window.Close();
    }

    // ── Прослушка ─────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task PreviewOnItsOwnPairStopsWhenTheCardChanges()
    {
        var (window, player) = await OpenAsync();
        var messages = new List<string>();
        player.Message += messages.Add;
        player.PlayList([Track(window, 0)], 0);
        player.PreviewDevice = "Карта";
        player.PreviewPair = 1;
        player.StartPreview(Track(window, 1), 2);
        Assert.Equal(Track(window, 1).Id, player.PreviewTrackId);
        await WaitUntil(() => Opened("Карта/4") && !player.IsOutputBusy, "прослушка открыта");
        await Task.Run(player.Service.CheckDevicesOnce);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.NotNull(player.PreviewTrackId);
        Assert.True(player.IsPlaying, "своя пара — основной трек играет дальше");

        _cards = [new("Колонки", true, 2), new("Карта", false, 2), new("Наушники", false, 2)]; // у карты осталось два канала
        await Task.Run(player.Service.CheckDevicesOnce);
        await WaitUntil(() => player.PreviewTrackId == null, "прослушка остановлена");
        Assert.Single(messages);
        Assert.True(player.IsPlaying);

        // Пары больше нет: ясный отказ, а не молчаливые каналы 1–2.
        player.StartPreview(Track(window, 1), 2);
        await WaitUntil(() => messages.Count == 2, "отказ");
        Assert.Contains("3–4", messages[1]);
        Assert.Null(player.PreviewTrackId);
        Assert.False(Opened("Карта/2"));
        Assert.True(player.IsPlaying);
        player.PreviewDevice = "Наушники"; // у другой карты пара — своя
        Assert.Equal(0, player.PreviewPair);
        window.Close();
    }

    [AvaloniaFact]
    public async Task PreviewOnTheMainCardPausesMainAndGivesItBack()
    {
        var (window, player) = await OpenAsync();
        player.PlayList([Track(window, 0)], 0);
        await WaitUntil(() => player.OutputDeviceName == "Колонки", "вывод открыт");
        // По настройкам выходы разные («по умолчанию» и «Колонки»), на деле — одна карта.
        player.PreviewDevice = "Колонки";
        player.StartPreview(Track(window, 1), 2);
        await WaitUntil(() => !player.IsPlaying, "основной на паузе");
        Assert.NotNull(player.PreviewTrackId);
        _cards = [new("Наушники", true, 2)];
        await Task.Run(player.Service.CheckDevicesOnce);
        await WaitUntil(() => player.PreviewTrackId == null && player.IsPlaying, "прослушка остановлена, основной вернулся");
        window.Close();
    }

    /// <summary>Прослушка ещё открывается, а её уже остановили или сменили: прежняя не включается и основной трек не трогает.</summary>
    [AvaloniaFact]
    public async Task PreviewStoppedWhileOpeningNeverStarts()
    {
        var (window, player) = await OpenAsync();
        player.PlayList([Track(window, 0)], 0);
        await WaitUntil(() => player.OutputDeviceName == "Колонки", "вывод открыт");
        _held = "Колонки";
        player.PreviewDevice = "Колонки";
        player.StartPreview(Track(window, 1), 2);
        Assert.Equal(2, player.PreviewPosition);
        player.StopPreview();
        Assert.Null(player.PreviewTrackId);
        _answer.Set();
        await WaitUntil(() => !player.IsOutputBusy, "карта ответила");
        Assert.Null(player.PreviewTrackId);
        Assert.True(player.IsPlaying);
        window.Close();
    }

    /// <summary>Остановленная прослушка держит файл открытым; следующая не началась — Корзина всё равно получает файл (ревью W13).</summary>
    [AvaloniaFact]
    public async Task TrashGetsTheFileOfThePreviousPreview()
    {
        var (window, player) = await OpenAsync();
        player.StartPreview(Track(window, 0), 1);
        await WaitUntil(() => player.PreviewIsRunning, "прослушка первого");
        player.PreviewDevice = "Наушники";
        _broken = "Наушники";
        var messages = new List<string>();
        player.Message += messages.Add;
        player.StartPreview(Track(window, 1), 1);
        await WaitUntil(() => messages.Count > 0, "отказ второй");
        Assert.True(player.PreviewHoldsFile);
        var track = Track(window, 0);
        await player.ReleaseFileAsync(TrackTrash.Plan([track], [TrashRow.Of(track)]).Items.Single());
        Assert.False(player.PreviewHoldsFile);
        window.Close();
    }

    /// <summary>Выбрали карту и закрыли плеер, пока она отвечает: выбор запомнен (ревью W13).</summary>
    [AvaloniaFact]
    public async Task ChoiceIsKeptWhenClosedBeforeTheCardAnswers()
    {
        PlaybackService.ExitWait = TimeSpan.FromMilliseconds(50);
        var (window, player) = await OpenAsync();
        player.PlayList([Track(window, 0)], 0);
        await WaitUntil(() => !player.IsOutputBusy && player.OutputDeviceName == "Колонки", "вывод");
        _held = "Карта";
        player.PreferredDevice = "Карта";
        window.Close();
        _answer.Set();
        using var db = new Donskikh.Core.Database.LibraryDatabase(Donskikh.Core.Database.LibraryDatabase.DefaultPath());
        Assert.Equal("Карта", new Donskikh.Core.Database.LibraryRepository(db).Setting("win.device"));
    }

    /// <summary>Выбранной карты нет, музыку ещё не включали: прослушка идёт туда, куда пошёл бы основной трек, — в системную (ревью W13).</summary>
    [AvaloniaFact]
    public async Task PreviewFollowsMainToTheSystemCardWhenTheChosenOneIsGone()
    {
        var (window, player) = await OpenAsync();
        player.Service.SelectDeviceAsync("Карта").GetAwaiter().GetResult();
        _cards = [new("Колонки", true, 2)];
        player.Devices();
        await WaitUntil(() => player.DevicesKnown && player.Devices().Count == 1, "список");
        var messages = new List<string>();
        player.Message += messages.Add;
        player.StartPreview(Track(window, 0), 1);
        await WaitUntil(() => messages.Count > 0 || player.PreviewIsRunning, "прослушка");
        Assert.Empty(messages);
        window.Close();
    }
}

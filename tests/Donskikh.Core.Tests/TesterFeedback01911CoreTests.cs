using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>0.19.11: одиночные клавиши, неизвестный исполнитель, нечитаемые теги.</summary>
public sealed class TesterFeedback01911CoreTests
{
    [Theory]
    [InlineData("N", HotkeyModifiers.None, false, true)]
    [InlineData("OemPeriod", HotkeyModifiers.Shift, false, true)]
    [InlineData("N", HotkeyModifiers.Control, true, false)]
    [InlineData("F5", HotkeyModifiers.None, true, false)]
    [InlineData("Enter", HotkeyModifiers.None, false, false)] // «Играть» в списке
    [InlineData("Up", HotkeyModifiers.None, false, false)] // ходьба по списку
    [InlineData("Delete", HotkeyModifiers.None, false, false)]
    public void KeysAreSplitBetweenSystemAndWindow(string key, HotkeyModifiers modifiers, bool global, bool window)
    {
        var combo = new KeyCombo(key, modifiers);
        Assert.Equal(global, combo.IsValidGlobal);
        Assert.Equal(window, combo.IsValidInWindow);
    }

    [Fact]
    public void NewActionsSurviveJson()
    {
        var settings = new HotkeySettings().Assign(new KeyCombo("N", HotkeyModifiers.None), HotkeyAction.PlaySelectedNext).Settings;
        Assert.Contains("playSelectedNext", settings.ToJson());
        Assert.Equal(settings.Bindings[HotkeyAction.PlaySelectedNext], HotkeySettings.FromJson(settings.ToJson()).Bindings[HotkeyAction.PlaySelectedNext]);
        Assert.Equal(HotkeyAction.QueueSelected.Group(), HotkeyAction.PlaySelectedNext.Group());
        Assert.NotEqual(HotkeyAction.Mute.Group(), HotkeyAction.PlaySelectedNext.Group());
    }

    private static Track T(string title, string? artist, string file) => new() { Id = 1, Title = title, Artist = artist, Format = "MP3", FilePath = Path.Combine("музыка", file) };

    [Fact]
    public void UnknownArtistIsEmpty()
    {
        var track = T("Свадебный вальс", null, "Свадебный вальс.mp3");
        Assert.Equal("", track.DisplayArtist);
        Assert.Equal("3:20", track.WithArtist("3:20"));
        Assert.Equal("Баста · 3:20", T("Сансара", "Баста", "x.mp3").WithArtist("3:20"));
    }

    [Theory]
    [InlineData("??????? ?????", "?????", "Баста - Сансара.mp3", "Сансара", "Баста")] // теги не прочитать
    [InlineData("???????", null, "Сансара.mp3", "Сансара", "")]
    [InlineData("Кто ты???", "Баста", "01.mp3", "Кто ты???", "Баста")] // вопрос в названии — не порча
    [InlineData("?", "Баста", "01.mp3", "?", "Баста")]
    public void UnreadableTagsGiveWayToTheFileName(string title, string? artist, string file, string shownTitle, string shownArtist)
    {
        var track = T(title, artist, file);
        Assert.Equal(shownTitle, track.DisplayTitle);
        Assert.Equal(shownArtist, track.DisplayArtist);
    }

    [Fact]
    public void FreshDownloadsAreFromYesterdayAndToday()
    {
        var dir = Directory.CreateTempSubdirectory("donskikh-dl-").FullName;
        try
        {
            void Make(string name, DateTime when)
            {
                var path = Path.Combine(dir, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "звук");
                File.SetCreationTime(path, when);
                File.SetLastWriteTime(path, when);
            }
            var now = new DateTime(2026, 12, 25, 9, 0, 0);
            Make("сегодня.mp3", now.AddHours(-1));
            Make("вчера утром.flac", now.AddDays(-1).AddHours(-8)); // 01:00 вчера — ещё «вчера»
            Make("позавчера.mp3", now.AddDays(-2));
            Make("документ.pdf", now);
            Make("качается.mp3.crdownload", now);
            Make(Path.Combine("архив", "альбом", "из архива.wav"), now.AddMinutes(-5));
            Assert.Equal(["из архива.wav", "сегодня.mp3", "вчера утром.flac"], Library.FreshDownloads.Find(dir, now).Select(f => f.Name));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

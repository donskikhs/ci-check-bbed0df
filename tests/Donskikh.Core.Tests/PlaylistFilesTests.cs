using System.Text;
using Donskikh.Core.Models;
using Donskikh.Core.Playlists;

namespace Donskikh.Core.Tests;

public class M3UTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "m3u-root");

    [Fact]
    public void ParsesExtendedM3UWithRelativeWindowsAndUrlLines()
    {
        var text = "#EXTM3U\r\n#EXTINF:215,Кино - Группа крови\r\nСет\\01 Группа крови.mp3\r\n#EXTINF:-1 tvg-id=\"x\",Радио\r\nhttp://radio.example/stream\r\n" +
                   "D:\\Music\\track.flac\r\n/Users/dj/Music/mac.mp3\r\nfile:///C:/Music/%D0%A1%D0%B5%D1%82/a.mp3\r\n";
        var entries = M3UPlaylist.Parse(text, Path.Combine(Root, "list.m3u8"));
        Assert.Equal(4, entries.Count); // радио пропущено
        Assert.Equal(Path.Combine(Root, "Сет", "01 Группа крови.mp3"), entries[0].Path);
        Assert.Equal(215, entries[0].Duration);
        Assert.Equal("Кино - Группа крови", entries[0].Title);
        Assert.EndsWith("track.flac", entries[1].Path);
        Assert.Null(entries[1].Duration);
        Assert.EndsWith("a.mp3", entries[3].Path);
        Assert.Contains("Сет", entries[3].Path);
    }

    [Fact]
    public void DecodesUtf8Utf16AndWindows1251()
    {
        const string text = "#EXTM3U\n#EXTINF:1,Ёлка\nёлка.mp3\n";
        Assert.Equal(text, M3UPlaylist.Decode([.. new byte[] { 0xEF, 0xBB, 0xBF }, .. Encoding.UTF8.GetBytes(text)]));
        Assert.Equal(text, M3UPlaylist.Decode([.. new byte[] { 0xFF, 0xFE }, .. Encoding.Unicode.GetBytes(text)]));
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Assert.Equal(text, M3UPlaylist.Decode(Encoding.GetEncoding(1251).GetBytes(text)));
    }

    [Fact]
    public void EncodesAndRoundTrips()
    {
        var file = Path.Combine(Root, "a.mp3");
        var text = M3UPlaylist.Encode([new M3UPlaylist.ExportItem(file, 201.6, "Кино", "Звезда"), new M3UPlaylist.ExportItem(file, double.NaN, null, "Без исполнителя")]);
        Assert.StartsWith("#EXTM3U\n#EXTINF:202,Кино - Звезда\n", text);
        Assert.Contains("#EXTINF:-1,Без исполнителя\n", text);
        var back = M3UPlaylist.Parse(text, null);
        Assert.Equal(2, back.Count);
        Assert.Equal(file, back[0].Path);
    }

    [Fact]
    public void MatcherFindsTracksFromAnotherComputer()
    {
        var lib = new[]
        {
            (1L, @"D:\Music\Сет 1\Кино - Звезда.mp3"),
            (2L, @"D:\Music\Сет 2\Кино - Звезда.mp3"),
            (3L, @"D:\Music\Сет 2\Уникальный.flac"),
        };
        var m = new PlaylistPathMatcher(lib);
        Assert.Equal(1, m.Match(@"d:/music/сет 1/КИНО - ЗВЕЗДА.mp3"));            // точный путь, регистр и слэши не важны
        Assert.Equal(2, m.Match("/Users/dj/Music/Сет 2/Кино - Звезда.mp3"));         // с Mac: имя + папка
        Assert.Equal(3, m.Match("/Volumes/USB/Другое/Уникальный.flac"));            // только имя, если оно одно
        Assert.Null(m.Match("/Volumes/USB/Другое/Кино - Звезда.mp3"));               // имя не единственное — не угадываем
        Assert.Equal(3, m.Match("/x/Сет 2/Уникальный.flac".Normalize(NormalizationForm.FormD)));
    }
}

public class PortablePlaylistTests
{
    private static Track T(long id, string path, string title, string? artist, double duration) =>
        new() { Id = id, FilePath = path, Title = title, Artist = artist, Duration = duration, Format = "MP3", Bpm = 124, CamelotKey = "8A" };

    [Fact]
    public void ReadsMacFileAndWritesCompatibleJson()
    {
        const string mac = """
        {
          "application" : "DONSKIKH Media Player 1.1.4",
          "createdAt" : "2026-11-24T10:00:00Z",
          "format" : "donskikh-playlist",
          "name" : "Свадьба",
          "tracks" : [
            {"artist":"Кино","bpm":128,"camelot":"9A","duration":245.5,"fileName":"Группа крови.mp3","path":"/Users/dj/Music/Группа крови.mp3","relativePath":"Музыка/Группа крови.mp3","title":"Группа крови"}
          ],
          "version" : 1
        }
        """;
        var p = PortablePlaylist.FromJson(mac);
        Assert.Equal("Свадьба", p.Name);
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero), p.CreatedAt);
        Assert.Equal("Музыка/Группа крови.mp3", p.Tracks[0].RelativePath);
        var json = p.ToJson();
        Assert.Contains("\"createdAt\": \"2026-11-24T10:00:00Z\"", json); // без долей секунды — Mac прочтёт
        Assert.Contains("Свадьба", json);                                  // кириллица как есть
        Assert.Contains("Музыка/Группа крови.mp3", json);                  // «/» не экранируется
        Assert.Equal(p.Tracks[0], PortablePlaylist.FromJson(json).Tracks[0]);
    }

    [Fact]
    public void NewerVersionAndForeignJsonAreExplained()
    {
        var newer = Assert.Throws<PortablePlaylist.FormatException>(() => PortablePlaylist.FromJson("""{"format":"donskikh-playlist","version":7,"name":"x","tracks":[{"title":5}]}"""));
        Assert.Contains("новой версией", newer.Message);
        Assert.Contains("не является", Assert.Throws<PortablePlaylist.FormatException>(() => PortablePlaylist.FromJson("""{"a":1}""")).Message);
        Assert.Contains("не является", Assert.Throws<PortablePlaylist.FormatException>(() => PortablePlaylist.FromJson("мусор")).Message);
    }

    [Fact]
    public void MatcherUsesPathNearbyFileThenTagsThenFileName()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pp");
        var library = new[]
        {
            T(1, Path.Combine(dir, "Музыка", "a.mp3"), "Первая", "А", 200),
            T(2, Path.Combine("x", "b.mp3"), "Вторая", "Б", 180),
            T(3, Path.Combine("y", "c.flac"), "Третья", "В", 300),
            T(4, Path.Combine("z", "c.flac"), "Третья (копия)", "Г", 300.5),
        };
        var created = PortablePlaylist.Create("Сет", library.Take(2), filePath: Path.Combine(dir, "сет.donskikhplaylist"));
        Assert.Equal("Музыка/a.mp3", created.Tracks[0].RelativePath);
        var shared = created.WithoutAbsolutePaths();
        Assert.All(shared.Tracks, t => Assert.Null(t.Path));

        var m = new PortablePlaylistMatcher(library);
        Assert.Equal(1, m.Match(shared.Tracks[0], Path.Combine(dir, "сет.donskikhplaylist")));                  // рядом с плейлистом
        Assert.Equal(2, m.Match(new PortablePlaylist.Item { Title = "ВТОРАЯ", Artist = "б", Duration = 181.5 }, null)); // теги ±2 с
        Assert.Null(m.Match(new PortablePlaylist.Item { Title = "Вторая", Artist = "Б", Duration = 190 }, null));      // длительность далеко
        Assert.Null(m.Match(new PortablePlaylist.Item { Title = "?", FileName = "c.flac", Duration = 300.25 }, null)); // два одинаково близких
        Assert.Equal(3, m.Match(new PortablePlaylist.Item { Title = "?", FileName = "C.FLAC", Duration = 299.9 }, null));
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using Donskikh.Core.ExternalPlaylists;
using Donskikh.Core.Models;
using Reason = Donskikh.Core.ExternalPlaylists.YandexMusicException.Reason;

namespace Donskikh.Core.Tests;

/// <summary>«Найти треки…»: ссылка и ответ Яндекс Музыки, список текстом и CSV, поиск в медиатеке (Mac: ExternalPlaylist116Tests, Match126Tests). Без сети.</summary>
public sealed class ExternalPlaylistTests
{
    private static ExternalTrack T(string artist, string title, double duration = 0, string? version = null, string? isrc = null) =>
        new(artist.Length == 0 ? [] : artist.Split('|'), title, version, duration, isrc);

    private static Track Lib(long id, string title, string? artist, double duration, string? isrc = null, string? albumArtist = null, bool missing = false) => new()
    {
        Id = id, FilePath = $"/m/{id}.mp3", Title = title, Artist = artist, AlbumArtist = albumArtist, Duration = duration, Format = "MP3", Isrc = isrc, IsMissing = missing,
    };

    private static void Is(ExternalMatch match, ExternalMatch.Kind kind, params long[] ids)
    {
        Assert.Equal(kind, match.Result);
        Assert.Equal(ids, match.Ids);
    }
    private const ExternalMatch.Kind Found = ExternalMatch.Kind.Found, Similar = ExternalMatch.Kind.Similar, NotFound = ExternalMatch.Kind.NotFound;

    // ── Ссылки ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://music.yandex.ru/users/music-blog/playlists/2385", "/users/music-blog/playlists/2385")]
    [InlineData("music.yandex.ru/users/ivan.petrov/playlists/1001?utm_source=share", "/users/ivan.petrov/playlists/1001")]
    [InlineData("https://music.yandex.com/users/someone/playlists/3", "/users/someone/playlists/3")]
    [InlineData("https://music.yandex.ru/playlists/lk.4c8f9a2e-1b2c-4d5e-8f90-123456789abc?utm_medium=copy_link", "/playlist/lk.4c8f9a2e-1b2c-4d5e-8f90-123456789abc")]
    [InlineData("https://music.yandex.ru/iframe/playlist/owner1/77", "/users/owner1/playlists/77")]
    [InlineData("  https://music.yandex.ru/users/a/playlists/5  \n", "/users/a/playlists/5")]
    [InlineData("Послушай: https://music.yandex.ru/users/a/playlists/5, классный", "/users/a/playlists/5")]
    [InlineData("http://music.yandex.ru/album/1/track/22", "/tracks/22")]
    [InlineData("Трек music.yandex.ru/track/22 — послушай", "/tracks/22")]
    public void LinkBecomesFixedApiAddress(string text, string path) =>
        Assert.Equal("https://api.music.yandex.net" + path, YandexMusic.ParseLink(text)!.ApiAddress.AbsoluteUri);

    [Theory]
    [InlineData("https://music.yandex.ru/album/123")]
    [InlineData("https://open.spotify.com/playlist/xyz")]
    [InlineData("https://evil.example/music.yandex.ru/users/a/playlists/5")]
    [InlineData("https://music.yandex.ru@evil.example/users/a/playlists/5")]
    [InlineData("https://user@music.yandex.ru/users/a/playlists/5")]
    [InlineData("https://music.yandex.ru.evil.example/users/a/playlists/5")]
    [InlineData("https://evilmusic.yandex.ru/users/a/playlists/5")]
    [InlineData("https://music.yandex.ru:8443/users/a/playlists/5")]
    [InlineData("https://music.yandex.ru/users/a%2F..%2Fb/playlists/5")]
    [InlineData("https://music.yandex.ru/playlists/a%40evil.example")]
    [InlineData("https://music.yandex.ru/playlists/a%3Fx=1")]
    [InlineData("https://music.yandex.ru/users/a/playlists/5x")]
    [InlineData("file:///music.yandex.ru/users/a/playlists/5")]
    [InlineData("ftp://music.yandex.ru/users/a/playlists/5")]
    [InlineData(@"\\music.yandex.ru\users\a\playlists\5")]
    [InlineData("https://music.yandex.ru/track/22/../../..")]
    [InlineData("просто текст")]
    [InlineData("")]
    public void ForeignOrUnsafeLinkIsRejected(string text) => Assert.Null(YandexMusic.ParseLink(text));

    // ── Ответ и запрос ───────────────────────────────────────────────────────

    private static object YTrack(string title, string[] artists, string? version = null, int ms = 200_000) =>
        new { title, artists = artists.Select(name => new { name }), version, durationMs = ms };

    private static string Json(object[] tracks, int? count = null, bool available = true, string visibility = "public", string title = "Летний сет") =>
        JsonSerializer.Serialize(new { result = new { title, trackCount = count ?? tracks.Length, available, visibility, tracks = tracks.Select((t, i) => new { id = i, track = t }) } });

    private sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return reply(request, ct);
        }
    }

    private static Fake Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

    private const string Link = "https://music.yandex.ru/users/a/playlists/5", TrackLink = "https://music.yandex.ru/album/1/track/7";

    private static async Task<Reason> Why(Fake fake, string link = Link, int limit = YandexMusic.MaxResponseBytes, int timeoutMs = 5000)
    {
        var ex = await Assert.ThrowsAsync<YandexMusicException>(() => new YandexMusic(new HttpClient(fake))
            { ResponseLimit = limit, Timeout = TimeSpan.FromMilliseconds(timeoutMs) }.LoadAsync(link));
        Assert.NotEqual("", ex.Message);
        return ex.Why;
    }

    [Fact]
    public async Task LoadsPlaylistWithOneRequestToYandexOnly()
    {
        var fake = Reply(Json([YTrack("Losing It", ["FISHER"], "Extended Mix", 381_000), YTrack("Земляк", ["Koss", "ПЛУТТО"], ms: 162_930), YTrack("", ["X"])], count: 500));
        var playlist = await new YandexMusic(new HttpClient(fake)).LoadAsync(Link);
        Assert.Equal("https://api.music.yandex.net/users/a/playlists/5", Assert.Single(fake.Requests).RequestUri!.AbsoluteUri);
        Assert.Equal("Летний сет", playlist.Name);
        Assert.Equal([T("FISHER", "Losing It", 381, "Extended Mix"), T("Koss|ПЛУТТО", "Земляк", 162.93)], playlist.Tracks);
        Assert.Equal("FISHER — Losing It (Extended Mix)", playlist.Tracks[0].DisplayName);
        Assert.True(playlist.IsIncomplete);
        Assert.False(playlist.IsSingleTrack);
    }

    [Fact]
    public async Task LoadsSingleTrackWithIsrc()
    {
        var fake = Reply("""{"result":[{"id":"7","title":"Группа крови","artists":[{"name":"КИНО"}],"durationMs":235100,"isrc":"RU-ABC-23-45678"}]}""");
        var playlist = await new YandexMusic(new HttpClient(fake)).LoadAsync(TrackLink);
        Assert.True(playlist.IsSingleTrack);
        Assert.Equal(T("КИНО", "Группа крови", 235.1, isrc: "RUABC2345678"), Assert.Single(playlist.Tracks));
        Assert.Equal(Reason.BadResponse, await Why(Reply("""{"result":[{"id":"8","title":"Другой","artists":[{"name":"X"}]}]}"""), TrackLink));
        Assert.Equal(Reason.NotFound, await Why(Reply("""{"error":{"name":"validate"}}"""), TrackLink));
        Assert.Equal(Reason.NotFound, await Why(Reply("{}", HttpStatusCode.BadRequest), TrackLink));
        Assert.Equal(Reason.Region, await Why(Reply("{}", HttpStatusCode.Forbidden), TrackLink));
    }

    [Theory]
    [InlineData(404, Reason.NotFound)]
    [InlineData(410, Reason.NotFound)]
    [InlineData(401, Reason.Closed)]
    [InlineData(403, Reason.Closed)]
    [InlineData(451, Reason.Region)]
    [InlineData(429, Reason.RateLimited)]
    [InlineData(500, Reason.Server)]
    public async Task HttpErrorsHaveReasons(int status, Reason expected) => Assert.Equal(expected, await Why(Reply("{}", (HttpStatusCode)status)));

    [Fact]
    public async Task BrokenClosedAndForeignAnswers()
    {
        Assert.Equal(Reason.Closed, await Why(Reply(Json([], available: false))));
        Assert.Equal(Reason.Closed, await Why(Reply(Json([], visibility: "private"))));
        Assert.Equal(Reason.BadResponse, await Why(Reply("<html>oops</html>")));
        Assert.Equal(Reason.Captcha, await Why(Reply("<html>SmartCaptcha</html>")));
        Assert.Equal(Reason.BadResponse, await Why(Reply(Json([], count: 10))));
        Assert.Equal(Reason.BadResponse, await Why(Reply("""{"result":{"title":"A"}}""")));
        Assert.Equal(Reason.BadResponse, await Why(Reply("""{"result":[1]}""")));
        Assert.Equal(Reason.BadResponse, await Why(Reply("""{"result":{"tracks":[{"track":{"title":"\ud800"}}]}}""")));
        Assert.Empty((await new YandexMusic(new HttpClient(Reply(Json([])))).LoadAsync(Link)).Tracks); // явно пустой — не ошибка
        var fake = Reply("{}");
        Assert.Equal(Reason.NotALink, await Why(fake, "https://evil.example/users/a/playlists/5"));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task RedirectIsNotFollowed()
    {
        var fake = new Fake((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://evil.example/") } }));
        Assert.Equal(Reason.Server, await Why(fake));
        Assert.Single(fake.Requests);
        using var handler = YandexMusic.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
    }

    [Fact]
    public async Task SizeLimitWorksWithAndWithoutDeclaredLength()
    {
        var body = Json([YTrack("A", ["B"])]);
        Assert.Equal(Reason.TooLarge, await Why(Reply(body), limit: 50));
        // Длина не объявлена: предел считается по прочитанному, остаток не докачивается.
        var endless = new EndlessStream();
        Assert.Equal(Reason.TooLarge, await Why(new Fake((_, _) => Task.FromResult(new HttpResponseMessage { Content = new StreamContent(endless) })), limit: 200_000));
        Assert.InRange(endless.Sent, 200_000, 400_000);
    }

    private sealed class EndlessStream : Stream
    {
        public long Sent;
        public override int Read(byte[] buffer, int offset, int count) { Array.Fill(buffer, (byte)' ', offset, count); Sent += count; return count; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task TimeoutNetworkAndCancelAreDifferent()
    {
        static async Task<HttpResponseMessage> Never(HttpRequestMessage _, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
        Assert.Equal(Reason.Timeout, await Why(new Fake(Never), timeoutMs: 50));
        Assert.Equal(Reason.Offline, await Why(new Fake((_, _) => throw new HttpRequestException("нет сети"))));
        using var cancel = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new YandexMusic(new HttpClient(new Fake(Never))).LoadAsync(Link, cancel.Token));
    }

    // ── Текст и CSV ──────────────────────────────────────────────────────────

    [Fact]
    public void ParsesPastedLines()
    {
        var text = "1. FISHER — Losing It (6:21)\r\n2) Koss - Земляк\n#3 Weeka – Международная 2:00\n50 Cent — In Da Club\n12 - A - B\nDaft Punk\tOne More Time\n\nПросто название\n- \n1:02:03";
        Assert.Equal(
        [
            T("FISHER", "Losing It", 381), T("Koss", "Земляк"), T("Weeka", "Международная", 120), T("50 Cent", "In Da Club"), T("A", "B"),
            T("Daft Punk", "One More Time"), T("", "Просто название"), T("", "-"),
        ], TrackListText.Parse(text));
        Assert.Empty(TrackListText.Parse(" \n\n"));
    }

    [Fact]
    public void ParsesCsvOfDifferentPrograms()
    {
        var csv = "\uFEFF" + """"
            "Track URI","Track Name","Artist Name(s)","Album Name","Duration (ms)"
            "spotify:track:1","Losing It","FISHER","Losing It","381000"
            "spotify:track:2","Titanium (feat. Sia)","David Guetta,Sia","Nothing but the Beat","245040"
            "spotify:track:3","Say ""Hi""","A","B","1000"
            """";
        Assert.Equal([T("FISHER", "Losing It", 381), T("David Guetta|Sia", "Titanium (feat. Sia)", 245.04), T("A", "Say \"Hi\"", 1)], TrackListText.Parse(csv));
        Assert.Equal([T("Koss", "Земляк", 163)], TrackListText.Parse("Исполнитель;Название;Длительность\nKoss;Земляк;2:43\n"));
        // Файл из Excel — Windows-1251, из Блокнота — UTF-16.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Assert.Equal("Кино — Война", TrackListText.Decode(Encoding.GetEncoding(1251).GetBytes("Кино — Война")));
        Assert.Equal("Кино — Война", TrackListText.Decode([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("Кино — Война")]));
    }

    [Fact]
    public void HugeLineIsClippedAndParsedFast()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var track = TrackListText.ParseLine("A — " + new string(' ', 200_000) + new string('(', 200_000) + " feat. " + new string(' ', 200_000));
        Assert.True(track == null || track.Title.Length <= 1000);
        ExternalTrackMatcher.Split(new ExternalTrack(["A"], string.Concat(Enumerable.Repeat("(a) ", 100_000))).Title);
        Assert.True(watch.ElapsedMilliseconds < 2000, $"{watch.ElapsedMilliseconds} мс");
    }

    // ── Поиск в медиатеке ────────────────────────────────────────────────────

    private static readonly Track[] Library =
    [
        Lib(1, "Losing It (Extended Mix)", "FISHER", 381), Lib(2, "Losing It (Radio Edit)", "FISHER", 172), Lib(3, "Земляк", "Koss & ПЛУТТО", 163),
        Lib(4, "Titanium", "David Guetta feat. Sia", 245), Lib(5, "One More Time - Original Mix", "Daft Punk", 320), Lib(6, "Ёлка", "Артист", 200),
        Lib(7, "Intro", "Someone", 60), Lib(8, "Intro", "Other", 90), Lib(9, "Gone", "X", 100, missing: true),
    ];

    [Fact]
    public void MatchesAcrossSpellings()
    {
        var m = new ExternalTrackMatcher(Library);
        Is(m.Match(T("FISHER", "Losing It", 381, "Extended Mix")), Found, 1);
        Is(m.Match(T("Fisher", "Losing It", 380, "Extended")), Found, 1);
        Is(m.Match(T("Koss|ПЛУТТО", "Земляк", 162.9)), Found, 3);
        Is(m.Match(T("David Guetta|Sia", "Titanium (feat. Sia)", 245)), Found, 4);
        Is(m.Match(T("Daft Punk", "One More Time", 320)), Found, 5);
        Is(m.Match(T("артист", "Елка", 200)), Found, 6);
        Is(m.Match(T("артист", "Ёлка".Normalize(NormalizationForm.FormD), 200)), Found, 6);
        Is(m.Match(T("Someone", "Intro", 60)), Found, 7);
    }

    [Fact]
    public void OtherVersionIsOnlySimilarAndWrongArtistIsNotFound()
    {
        var m = new ExternalTrackMatcher(Library);
        Is(m.Match(T("FISHER", "Losing It", 175, "Club Mix")), Similar, 2, 1);
        Is(m.Match(T("Koss", "Земляк", 300)), Similar, 3);
        Is(m.Match(T("", "Земляк", 163)), Similar, 3); // без исполнителя — только похожие
        Is(m.Match(T("Другой", "Земляк", 163)), NotFound);
        Is(m.Match(T("FISHER", "Atmosphere", 300)), NotFound);
        Is(m.Match(T("X", "Gone", 100)), NotFound); // файла нет на диске — не предлагается
        Is(m.Match(T("X", "!!!")), NotFound);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(3.01, false)]
    [InlineData(-3, true)]
    [InlineData(-3.5, false)]
    public void DurationToleranceIsThreeSeconds(double delta, bool same) =>
        Is(new ExternalTrackMatcher([Lib(1, "Song", "A", 200)]).Match(T("A", "Song", 200 + delta)), same ? Found : Similar, 1);

    [Fact]
    public void GuestsMustAgreeAndPrimaryIsFirst()
    {
        var m = new ExternalTrackMatcher([Lib(1, "Night (feat. Guest)", "Main", 200), Lib(2, "Night", "Main", 200)]);
        Is(m.Match(T("Main|Guest", "Night", 201)), Found, 1);
        Is(m.Match(T("Main", "Night", 200, "feat. Guest")), Found, 1);
        Is(m.Match(T("Main", "Night", 199)), Found, 2);
        Assert.Equal(Similar, m.Match(T("Guest|Main", "Night", 200)).Result);
        // Ремиксёр, названный в версии, — не гость.
        Is(new ExternalTrackMatcher([Lib(1, "Song (C Remix)", "A", 200)]).Match(T("A|C", "Song - C Remix", 200)), Found, 1);
        Is(new ExternalTrackMatcher([Lib(1, "Song (D Remix)", "A", 200)]).Match(T("A|C", "Song - C Remix", 200)), Similar, 1);
        // Яндекс: version «feat.Danelle Sandoval» без пробела.
        Is(new ExternalTrackMatcher([Lib(1, "Tuesday (feat. Danelle Sandoval)", "Burak Yeter", 241)])
            .Match(T("Burak Yeter|Danelle Sandoval", "Tuesday", 242, "feat.Danelle Sandoval")), Found, 1);
    }

    [Fact]
    public void WithoutDurationUniqueCandidateIsFoundForListButNotForSingleTrack()
    {
        var one = Lib(1, "Song", "A", 200);
        var wanted = T("A", "Song");
        Is(new ExternalTrackMatcher([one]).Match(wanted), Found, 1);
        Is(new ExternalTrackMatcher([one]).Match(wanted, strict: true), Similar, 1);
        Is(new ExternalTrackMatcher([one, Lib(2, "Song", "A", 260)]).Match(wanted), Similar, 1, 2);
        var withRemix = new ExternalTrackMatcher([one, Lib(3, "Song (Club Remix)", "A", 400)]);
        Is(withRemix.Match(wanted), Found, 1);
        Is(withRemix.Match(T("A", "Song (Club Remix)")), Found, 3);
        Is(new ExternalTrackMatcher([one]).Match(T("A|B", "Song")), Similar, 1);
        Is(new ExternalTrackMatcher([Lib(5, "Song", "A", 0)]).Match(T("A", "Song", 200)), Found, 5);
        // Исполнитель альбома и сборник точного совпадения не дают.
        var compilation = new ExternalTrackMatcher([Lib(4, "Song", "Various Artists", 200, albumArtist: "A")]);
        Is(compilation.Match(T("A", "Song", 200)), Similar, 4);
        Is(compilation.Match(T("Various Artists", "Song", 200)), Similar, 4);
    }

    [Fact]
    public void TwoEquallyCloseCopiesAreLeftToThePerson()
    {
        Is(new ExternalTrackMatcher([Lib(1, "Song", "A", 200), Lib(2, "Song", "A", 200.3)]).Match(T("A", "Song", 200)), Similar, 1, 2);
        Is(new ExternalTrackMatcher([Lib(1, "Song", "A", 202), Lib(2, "Song", "A", 200.3)]).Match(T("A", "Song", 200)), Found, 2);
    }

    [Fact]
    public void IsrcConfirmsOtherSpellingAndForbidsOtherCode()
    {
        const string code = "USABC2345678";
        var m = new ExternalTrackMatcher([Lib(5, "Song", "Kino", 200, "US-ABC-23-45678")]);
        Is(m.Match(T("КИНО", "Song", 200, isrc: code), strict: true), Found, 5);
        Is(m.Match(T("КИНО", "Song", isrc: code), strict: true), Found, 5);
        Is(m.Match(T("Kino", "Song", 200, isrc: "USABC2345679"), strict: true), Similar, 5);
        Is(m.Match(T("КИНО", "Other", 200, isrc: code), strict: true), NotFound);
        Is(m.Match(T("Kino", "Song", 200)), Found, 5); // код только у медиатеки — не противоречит
    }

    [Fact]
    public void SimilarLimitAndOrder()
    {
        var rows = Enumerable.Range(1, 12).Select(i => Lib(i, $"Intro (Mix {i})", "A", 100 + i)).Append(Lib(50, "Intro", "A", 200)).Append(Lib(51, "Intro (Live)", "A", 300)).ToArray();
        var m = new ExternalTrackMatcher(rows);
        Is(m.Match(T("A", "Intro (Live)", 120), strict: true), Similar, 51, 12, 11, 10, 9); // та же версия — первой, дальше по длительности
        Assert.Equal(3, m.Match(T("A", "Intro (Live)", 120)).Ids.Count);
        Assert.Equal(3, m.Match(T("A", "Intro (Mix 3)"), strict: true).Ids[0]);
    }

    [Fact]
    public void SplitsTitlesAndVersions()
    {
        var p = ExternalTrackMatcher.Split("Track [feat. B & C] (Extended Mix)");
        Assert.Equal(("track", "extended"), (p.Core, p.Version));
        Assert.Equal(["b", "c"], p.Featured.Order());
        Assert.Equal("radio edit", ExternalTrackMatcher.Split("Track - Radio Edit").Version);
        Assert.Equal("rock paper", ExternalTrackMatcher.Split("Rock - Paper").Core);
        Assert.Equal(["guest"], ExternalTrackMatcher.Split("Song ft. Guest").Featured);
        Assert.Equal("song feature film", ExternalTrackMatcher.Split("Song Feature Film").Core);
        Assert.Equal("", ExternalTrackMatcher.Split("Song - Original Mix").Version);
        Assert.Equal("with love", ExternalTrackMatcher.Split("Song (With Love Mix)").Version);
        Assert.Equal(["remix"], ExternalTrackMatcher.Split("Song", "Remix feat. X").VersionSet);
        foreach (var tail in new[] { "Sped Up", "Slowed + Reverb", "Reprise", "Demo", "Cover", "Bootleg", "VIP", "Acoustic Version", "Live at Wembley", "Club Mix", "Ремикс", "Акустическая версия" })
            Assert.NotEqual("", ExternalTrackMatcher.Split("Song - " + tail).Version);
        Assert.True(ExternalTrackMatcher.VersionSet("Sped Up").SetEquals(ExternalTrackMatcher.VersionSet("Speed Up")));
        Assert.True(ExternalTrackMatcher.VersionSet("Ремикс").SetEquals(ExternalTrackMatcher.VersionSet("Remix")));
        Assert.True(ExternalTrackMatcher.VersionSet("(Live) [Remastered]").SetEquals(ExternalTrackMatcher.VersionSet("Remaster Live")));
        Assert.False(ExternalTrackMatcher.VersionSet("Remastered 2011").SetEquals(ExternalTrackMatcher.VersionSet("Remastered 2009")));
        Assert.Equal("beyonce 東京 2", ExternalTrackMatcher.Normalize("  Beyoncé—東京!!２ "));
        Assert.Equal("a b", ExternalTrackMatcher.Normalize("a\ud800b")); // половинка знака — не падает
    }

    [Fact]
    public void IndexAndSearchAreFastFor50k()
    {
        var library = Enumerable.Range(0, 50_000).Select(i => Lib(i + 1, i % 3 == 0 ? $"Трек {i} (feat. Guest {i % 50}) [Extended Mix]" : i % 3 == 1 ? $"Track {i} - Radio Edit" : $"Track {i}",
            $"Artist {i % 500}", 120 + i % 300)).ToArray();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var matcher = new ExternalTrackMatcher(library);
        for (var i = 2; i < 50_000; i += 99) Is(matcher.Match(T($"Artist {i % 500}", $"Track {i}", 120 + i % 300)), i % 3 == 2 ? Found : NotFound, i % 3 == 2 ? [i + 1] : []);
        Assert.True(watch.ElapsedMilliseconds < 5000, $"{watch.ElapsedMilliseconds} мс");
    }
}

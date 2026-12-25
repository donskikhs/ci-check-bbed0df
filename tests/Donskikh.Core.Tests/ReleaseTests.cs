using System.Net;

namespace Donskikh.Core.Tests;

/// <summary>Обновления и отчёты — правила как на Mac (UpdateServiceTests, ReportSenderTests, DiagnosticReportTests).</summary>
public sealed class ReleaseTests
{
    [Theory]
    [InlineData("1.0.100", "1.0.99", true)]
    [InlineData("v0.11.0", "0.10.0", true)]
    [InlineData("0.10.0", "0.10.0", false)]
    [InlineData("0.10", "0.10.0", false)]
    [InlineData("0.9.9", "0.10.0", false)]
    [InlineData("1.0.0-beta2", "0.12.0", true)]
    [InlineData("", "0.1.0", false)]
    public void VersionsCompareByNumbers(string candidate, string current, bool newer) =>
        Assert.Equal(newer, AppVersion.IsNewer(candidate, current));

    private static readonly Uri LatestEndpoint = new("https://server.example/windows/updates/latest");
    private static readonly string Latest = $$"""
        {"platform":"windows-x64","version":"0.11.0","notes":"Тест","size":52000000,
         "signature":"{{Convert.ToBase64String(new byte[64])}}","url":"https://elsewhere.invalid/file"}
        """;

    [Fact]
    public void WindowsManifestIsBoundToItsServerAndPlatform()
    {
        var release = UpdateRules.Parse(Latest, LatestEndpoint);
        Assert.Equal("0.11.0", release.Version);
        Assert.Equal(52000000, release.SetupSize);
        Assert.Equal("https://server.example/windows/updates/download/0.11.0", release.SetupUrl);
        Assert.Throws<FormatException>(() => UpdateRules.Parse(Latest.Replace("windows-x64", "mac"), LatestEndpoint));
        Assert.Throws<FormatException>(() => UpdateRules.Parse(Latest.Replace("0.11.0", "0.011.0"), LatestEndpoint));
        Assert.Throws<FormatException>(() => UpdateRules.Parse(Latest.Replace(release.Signature!, "invalid"), LatestEndpoint));
    }

    [Fact]
    public void SignatureMustMatchVersionAndInstaller()
    {
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var pub = UpdateSignature.PublicKeyOf(key);
        var setup = System.Text.Encoding.UTF8.GetBytes("MZ установщик 0.16.0");
        var sig = System.Text.Encoding.UTF8.GetBytes(Convert.ToBase64String(UpdateSignature.Sign(key, new MemoryStream(setup), "0.16.0")) + "\n");
        Assert.True(UpdateSignature.IsValid(new MemoryStream(setup), "0.16.0", sig, pub));
        Assert.False(UpdateSignature.IsValid(new MemoryStream(setup), "0.17.0", sig, pub));                 // старый — за новую версию
        Assert.False(UpdateSignature.IsValid(new MemoryStream([.. setup, 0]), "0.16.0", sig, pub));        // подменённый файл
        Assert.False(UpdateSignature.IsValid(new MemoryStream(setup), "0.16.0", sig));                       // чужой ключ (ключ автора)
        Assert.False(UpdateSignature.IsValid(new MemoryStream(setup), "0.16.0", "не base64"u8.ToArray(), pub));
        Assert.False(UpdateSignature.IsValid(new MemoryStream(setup), "0.16.0", new byte[600], pub));
        // Строка подписи Windows отличается от Mac: подпись образа Mac не подходит к установщику Windows.
        Assert.StartsWith("DONSKIKH-Media-Player-windows-update\n", System.Text.Encoding.UTF8.GetString(UpdateSignature.Message("1", new MemoryStream(setup))));
    }

    [Fact]
    public void SkippedVersionIsOfferedOnlyOnRequest()
    {
        var release = UpdateRules.Parse(Latest, LatestEndpoint);
        Assert.True(UpdateRules.ShouldOffer(release, "0.10.0", null, userInitiated: false));
        Assert.False(UpdateRules.ShouldOffer(release, "0.10.0", "0.11.0", userInitiated: false));
        Assert.True(UpdateRules.ShouldOffer(release, "0.10.0", "0.11.0", userInitiated: true));
        Assert.False(UpdateRules.ShouldOffer(release, "0.11.0", null, userInitiated: true));
    }

    private sealed class FakeRelay(HttpStatusCode status, string reply, bool fail = false) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (fail) throw new HttpRequestException("нет сети");
            Requests.Add(request);
            using var gz = new System.IO.Compression.GZipStream(await request.Content!.ReadAsStreamAsync(ct), System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(gz);
            Bodies.Add(await reader.ReadToEndAsync(ct));
            return new HttpResponseMessage(status) { Content = new StringContent(reply) };
        }
    }

    private static string Header(HttpRequestMessage r, string name) => string.Join(",", r.Headers.GetValues(name));

    [Fact]
    public async Task ReportGoesToBotServerWithoutTelegramToken()
    {
        var fake = new FakeRelay(HttpStatusCode.OK, """{"ok":true}""");
        var sender = new ReportSender(new HttpClient(fake));
        var caption = ReportSender.Caption("0.11.0", "Windows 10.0.26100 · X64", "@tester", "Не играет FLAC", afterCrash: true);
        await sender.SendDocumentAsync("журнал", "DONSKIKH-report.txt", caption);
        var request = Assert.Single(fake.Requests);
        Assert.Equal("https://donat-bot.containerapps.ru/report", request.RequestUri!.ToString());
        Assert.Equal("donskikh-player", Header(request, "X-Report-App"));
        Assert.Equal("file", Header(request, "X-Report-Kind"));
        Assert.Equal("gzip", Header(request, "X-Report-Encoding"));
        Assert.Equal("DONSKIKH-report.txt", Header(request, "X-Report-Name"));
        var sentCaption = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(Header(request, "X-Report-Caption")));
        Assert.Contains("После неожиданного завершения", sentCaption);
        Assert.Contains("Контакт: @tester", sentCaption);
        Assert.Equal("журнал", fake.Bodies[0]);

        await sender.SendMessageAsync(ReportSender.IdeaText("0.11.0", "Windows", "", "Добавьте тексты"));
        Assert.Equal("message", Header(fake.Requests[1], "X-Report-Kind"));
        Assert.Contains("Контакт: —", fake.Bodies[1]);
        // Токена Telegram в программе нет.
        var core = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Donskikh.Core", "Diagnostics.cs"));
        Assert.DoesNotContain("api.telegram.org", core);
    }

    [Fact]
    public async Task RejectedLimitedOrUnreachableAreReadableErrors()
    {
        var rejected = new ReportSender(new HttpClient(new FakeRelay(HttpStatusCode.BadRequest, """{"ok":false,"error":"bad app"}""")));
        Assert.Contains("bad app", (await Assert.ThrowsAsync<ReportSender.SendException>(() => rejected.SendMessageAsync("x"))).Message);
        var limited = new ReportSender(new HttpClient(new FakeRelay((HttpStatusCode)429, """{"ok":false}""")));
        Assert.Contains("за час", (await Assert.ThrowsAsync<ReportSender.SendException>(() => limited.SendMessageAsync("x"))).Message);
        var offline = new ReportSender(new HttpClient(new FakeRelay(HttpStatusCode.OK, "", fail: true)));
        Assert.Contains("VPN", (await Assert.ThrowsAsync<ReportSender.SendException>(() => offline.SendMessageAsync("x"))).Message);
        var now = DateTimeOffset.Now;
        Assert.Throws<ReportSender.SendException>(() => ReportSender.CheckInterval(now.AddSeconds(-10), now));
        ReportSender.CheckInterval(now.AddSeconds(-61), now);
        ReportSender.CheckInterval(null, now);
        Assert.True(ReportBot.IsConfigured);
    }

    [Fact]
    public void ReportHidesPathsAndNamesUnlessAllowed()
    {
        var log = "Играет: C:\\Users\\anna\\Music\\Кино - Группа крови.flac — вывод: Динамики\n" +
                  "Файл для анализа недоступен: Moya Michelle - Heart.mp3: File unavailable\n" +
                  "Повторный анализ «Группа крови»\nвход /Users/anna/Music/a.wav\n";
        var context = new DiagnosticReport.Context("0.11.0", "Windows 11", "ru", "Динамики", "Треков: 2", "—", log);
        var hidden = DiagnosticReport.Render(context, new DiagnosticReport.Options("не играет", "@t"));
        Assert.DoesNotContain("anna", hidden);
        Assert.DoesNotContain("Кино", hidden);
        Assert.DoesNotContain("Heart", hidden);
        Assert.DoesNotContain("Группа крови", hidden);
        Assert.Contains("‹скрыто:", hidden);
        Assert.Contains("вывод: Динамики", hidden);
        Assert.Contains("не играет", hidden);
        var shown = DiagnosticReport.Render(context, new DiagnosticReport.Options(IncludeNames: true));
        Assert.Contains("Кино - Группа крови.flac", shown);
        Assert.Equal(DiagnosticReport.ShortHash("abc"), DiagnosticReport.ShortHash("abc"));
        Assert.Equal(4, DiagnosticReport.ShortHash("abc").Length);
    }

    /// <summary>W6 (14.12): второй экземпляр рядом с работающим — не «прошлый запуск завершился неожиданно».</summary>
    [Fact]
    public void RunMarkerTellsLiveNeighbourFromCrash()
    {
        var dir = Directory.CreateTempSubdirectory("donskikh-run2-").FullName;
        var saved = RunMarker.StartTimeOf;
        var alive = new Dictionary<int, DateTime> { [100] = new DateTime(2026, 12, 14, 21, 21, 16, DateTimeKind.Utc) };
        RunMarker.StartTimeOf = pid => alive.TryGetValue(pid, out var t) ? t : null;
        try
        {
            var first = (100, alive[100].Ticks);
            var second = (200, new DateTime(2026, 12, 14, 21, 21, 38, DateTimeKind.Utc).Ticks);
            Assert.False(RunMarker.Begin(dir, first));
            Assert.False(RunMarker.Begin(dir, second)); // первый жив — это не сбой
            Assert.Equal(100, RunMarker.Owner(File.ReadAllText(RunMarker.PathIn(dir)))!.Value.Pid); // его отметка цела
            RunMarker.End(dir, second); // второй закрылся — чужую отметку не убирает
            Assert.True(File.Exists(RunMarker.PathIn(dir)));
            RunMarker.End(dir, first);
            Assert.False(File.Exists(RunMarker.PathIn(dir)));

            // Первый упал (процесса нет) — следующий запуск это замечает.
            Assert.False(RunMarker.Begin(dir, first));
            alive.Clear();
            Assert.True(RunMarker.Begin(dir, second));
            // Номер процесса заняли другим (время старта другое) — тоже сбой.
            alive[200] = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
            Assert.True(RunMarker.Begin(dir, (300, 1L)));
            // Отметка прежнего вида (одна строка с датой) — как раньше: сбой.
            File.WriteAllText(RunMarker.PathIn(dir), "2026-12-14T21:00:00+01:00");
            Assert.True(RunMarker.Begin(dir, first));
        }
        finally
        {
            RunMarker.StartTimeOf = saved;
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RunMarkerDetectsUnexpectedExit()
    {
        var dir = Directory.CreateTempSubdirectory("donskikh-run-").FullName;
        try
        {
            Assert.False(RunMarker.Begin(dir));
            RunMarker.End(dir);
            Assert.False(RunMarker.Begin(dir));
            // Без End (вылет) — следующий запуск это замечает.
            Assert.True(RunMarker.Begin(dir));
        }
        finally { Directory.Delete(dir, true); }
    }
}

using System.Net;
using System.Net.Http.Headers;

namespace Donskikh.App.Tests;

/// <summary>
/// W6 (14.12), P1: 0.18.0 не получила манифест — бот после сна отвечает 20–60 с, а плеер ждал 15 с. Здесь время
/// уменьшено в сотни раз: попытка 300 мс (как 75 с), общий предел 900 мс (как 150 с), пауза перед повтором 30 мс.
/// </summary>
public sealed class UpdateCheckTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-upd-").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly Uri Endpoint = new("http://127.0.0.1:9/windows/updates/latest");
    private static readonly string Sig = Convert.ToBase64String(new byte[64]);

    public UpdateCheckTests()
    {
        Environment.SetEnvironmentVariable("DONSKIKH_DATA_DIR", _dir);
        Environment.SetEnvironmentVariable("DONSKIKH_LIBRARY_NAME", "UpdateTest");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Manifest(string version) =>
        $$"""{"platform":"windows-x64","version":"{{version}}","signature":"{{Sig}}","size":1000,"notes":"- новое"}""";

    /// <summary>Ответы по очереди: задержка (мс) и что вернуть; null — обрыв соединения.</summary>
    private sealed class Script(params (int DelayMs, Func<HttpResponseMessage>? Reply)[] steps) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (delay, reply) = steps[Math.Min(Calls, steps.Length - 1)];
            Interlocked.Increment(ref Calls);
            await Task.Delay(delay, ct);
            return reply?.Invoke() ?? throw new HttpRequestException(HttpRequestError.ConnectionError, "обрыв");
        }
    }

    private static Func<HttpResponseMessage> Ok(string version) =>
        () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Manifest(version)) };
    private static Func<HttpResponseMessage> Code(int code, TimeSpan? retryAfter = null) => () =>
    {
        var r = new HttpResponseMessage((HttpStatusCode)code);
        if (retryAfter is { } d) r.Headers.RetryAfter = new RetryConditionHeaderValue(d);
        return r;
    };

    private static UpdateService Service(Script script, string current = "0.18.0") =>
        new(new HttpClient(script), current)
        {
            TestEndpoint = Endpoint,
            AttemptTimeout = TimeSpan.FromMilliseconds(300),
            TotalBudget = TimeSpan.FromMilliseconds(900),
            RetryDelay = TimeSpan.FromMilliseconds(30),
        };

    [Fact]
    public async Task FastAnswerOffersNewVersion()
    {
        var script = new Script((0, Ok("0.19.1")));
        var result = await Service(script).CheckAsync(userInitiated: true, cancel: Ct);
        Assert.Equal("0.19.1", Assert.IsType<UpdateService.CheckResult.Available>(result).Release.Version);
        Assert.Equal(1, script.Calls);
    }

    [Fact]
    public async Task SlowWakeUpWithinAttemptIsWaitedFor()
    {
        // Прежние 15 с ≈ 60 мс здесь: ответ через 220 мс (≈ 55 с, как замер с Mac 14.12) раньше обрывался.
        var script = new Script((220, Ok("0.19.1")));
        var result = await Service(script).CheckAsync(userInitiated: true, cancel: Ct);
        Assert.IsType<UpdateService.CheckResult.Available>(result);
        Assert.Equal(1, script.Calls);
    }

    [Fact]
    public async Task TimeoutIsRetriedOnceThenSucceeds()
    {
        var script = new Script((5000, Ok("0.19.1")), (10, Ok("0.19.1")));
        var result = await Service(script).CheckAsync(userInitiated: true, cancel: Ct);
        Assert.IsType<UpdateService.CheckResult.Available>(result);
        Assert.Equal(2, script.Calls);
    }

    [Fact]
    public async Task TwoTimeoutsGiveTimeoutNotNetworkError()
    {
        var script = new Script((5000, Ok("0.19.1")));
        var result = await Service(script).CheckAsync(userInitiated: true, cancel: Ct);
        Assert.Equal(UpdateService.FailureKind.Timeout, Assert.IsType<UpdateService.CheckResult.Failed>(result).Kind);
        Assert.Equal(2, script.Calls); // не больше одного повтора
        Assert.Null(AppState.Load().LastCheck); // неудача не записана как проверка
    }

    [Fact]
    public async Task BrokenConnectionIsRetriedAndReportedAsNetwork()
    {
        var script = new Script((0, null));
        var result = await Service(script).CheckAsync(userInitiated: true, cancel: Ct);
        Assert.Equal(UpdateService.FailureKind.Network, Assert.IsType<UpdateService.CheckResult.Failed>(result).Kind);
        Assert.Equal(2, script.Calls);

        var recovered = new Script((0, null), (0, Ok("0.19.1")));
        Assert.IsType<UpdateService.CheckResult.Available>(await Service(recovered).CheckAsync(userInitiated: true, cancel: Ct));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(429)]
    public async Task ServerBusyIsRetriedOnce(int code)
    {
        var script = new Script((0, Code(code)), (0, Ok("0.19.1")));
        Assert.IsType<UpdateService.CheckResult.Available>(await Service(script).CheckAsync(userInitiated: true, cancel: Ct));
        Assert.Equal(2, script.Calls);
    }

    [Fact]
    public async Task RetryAfterBeyondBudgetIsNotWaited()
    {
        var script = new Script((0, Code(429, TimeSpan.FromSeconds(30))));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await Service(script).CheckAsync(userInitiated: true, cancel: Ct);
        Assert.Equal(UpdateService.FailureKind.Server, Assert.IsType<UpdateService.CheckResult.Failed>(result).Kind);
        Assert.Equal(1, script.Calls);
        Assert.True(watch.ElapsedMilliseconds < 500, $"{watch.ElapsedMilliseconds} мс");
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task AccessRefusedIsNotRetried(int code)
    {
        var script = new Script((0, Code(code)));
        Assert.IsType<UpdateService.CheckResult.AccessRequired>(await Service(script).CheckAsync(userInitiated: true, cancel: Ct));
        Assert.Equal(1, script.Calls);
    }

    [Fact]
    public async Task GoneNotFoundAndBadRequestAreAnsweredWithoutRetry()
    {
        var gone = new Script((0, Code(410)));
        Assert.IsType<UpdateService.CheckResult.ChannelUnavailable>(await Service(gone).CheckAsync(userInitiated: true, cancel: Ct));
        var none = new Script((0, Code(404)));
        Assert.IsType<UpdateService.CheckResult.UpToDate>(await Service(none).CheckAsync(userInitiated: true, cancel: Ct));
        var bad = new Script((0, Code(400)));
        Assert.Equal(UpdateService.FailureKind.BadResponse,
            Assert.IsType<UpdateService.CheckResult.Failed>(await Service(bad).CheckAsync(userInitiated: true, cancel: Ct)).Kind);
        Assert.Equal(3, gone.Calls + none.Calls + bad.Calls); // по одному запросу
    }

    [Fact]
    public async Task BrokenManifestIsNotRetried()
    {
        var script = new Script((0, () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"version\":") }));
        var result = await Service(script).CheckAsync(userInitiated: true, cancel: Ct);
        Assert.Equal(UpdateService.FailureKind.BadResponse, Assert.IsType<UpdateService.CheckResult.Failed>(result).Kind);
        Assert.Equal(1, script.Calls);
    }

    [Theory]
    [InlineData("0.18.0")]
    [InlineData("0.17.0")]
    public async Task SameOrOlderVersionIsUpToDate(string latest)
    {
        var script = new Script((0, Ok(latest)));
        Assert.IsType<UpdateService.CheckResult.UpToDate>(await Service(script).CheckAsync(userInitiated: true, cancel: Ct));
        Assert.NotNull(AppState.Load().LastCheck);
    }

    [Fact]
    public async Task CancelStopsAtOnceAndIsNotAnError()
    {
        var script = new Script((5000, Ok("0.19.1")));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(50);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await Service(script).CheckAsync(userInitiated: true, cancel: cancel.Token);
        Assert.Equal(UpdateService.FailureKind.Canceled, Assert.IsType<UpdateService.CheckResult.Failed>(result).Kind);
        Assert.Equal(1, script.Calls);
        Assert.True(watch.ElapsedMilliseconds < 250, $"{watch.ElapsedMilliseconds} мс");
    }

    [Fact]
    public async Task AutomaticCheckDuringManualOneIsSkippedAndGateIsReleasedAfterError()
    {
        var script = new Script((150, null), (150, null), (0, Ok("0.19.1")));
        var service = Service(script);
        var manual = service.CheckAsync(userInitiated: true, cancel: Ct);
        await Task.Delay(20, Ct);
        Assert.IsType<UpdateService.CheckResult.Skipped>(await service.CheckAsync(userInitiated: false, cancel: Ct));
        Assert.IsType<UpdateService.CheckResult.Failed>(await manual);
        // После ошибки замок отпущен — следующая проверка идёт.
        Assert.IsType<UpdateService.CheckResult.Available>(await service.CheckAsync(userInitiated: true, cancel: Ct));
        Assert.Equal(3, script.Calls);
    }

    [Fact]
    public void FailureTextsDifferByKind()
    {
        var texts = Enum.GetValues<UpdateService.FailureKind>().Where(k => k != UpdateService.FailureKind.Canceled)
            .Select(UpdateService.FailureText).ToList();
        Assert.Equal(texts.Count, texts.Distinct().Count());
        Assert.Contains("не ответил вовремя", UpdateService.FailureText(UpdateService.FailureKind.Timeout));
    }
}

using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Состояние программы вне медиатеки (файл <c>app-state.json</c> рядом с ui.json): обновления, счётчик установок,
/// время последнего отчёта — то, что на Mac лежит в UserDefaults.
/// </summary>
public sealed record AppState
{
    [JsonPropertyName("automaticChecks")] public bool AutomaticChecks { get; init; } = true;
    [JsonPropertyName("lastWindowsServerCheck")] public DateTimeOffset? LastCheck { get; init; }
    [JsonPropertyName("skippedVersion")] public string? SkippedVersion { get; init; }
    [JsonPropertyName("reportLastSentAt")] public DateTimeOffset? ReportLastSentAt { get; init; }
    [JsonPropertyName("launchCount")] public int LaunchCount { get; init; }
    [JsonPropertyName("authorPromptShown")] public bool AuthorPromptShown { get; init; }
    /// <summary>Установщики, скачанные плеером: путь → версия (удаляются, когда эта версия уже стоит; Mac 1.1.15).</summary>
    [JsonPropertyName("downloadedInstallers")] public Dictionary<string, string>? DownloadedInstallers { get; init; }

    public static string Directory => Path.GetDirectoryName(UiSettings.FilePath)!;
    public static string FilePath => Path.Combine(Directory, "app-state.json");
    private static readonly object Gate = new();

    public static AppState Load()
    {
        lock (Gate)
        {
            try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<AppState>(File.ReadAllText(FilePath)) ?? new() : new(); }
            catch (Exception ex) when (ex is JsonException or IOException) { return new(); }
        }
    }

    /// <summary>Изменить и сохранить (читается заново — чтобы не затереть другое поле).</summary>
    public static AppState Update(Func<AppState, AppState> change)
    {
        lock (Gate)
        {
            var next = change(Load());
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(next));
            }
            catch (IOException ex) { AppLog.Warn($"Состояние программы не сохранено: {ex.Message}"); }
            return next;
        }
    }
}

/// <summary>Закрытый канал Windows на сервере сообщества. Установщик проверяется до записи и перед запуском.</summary>
public sealed class UpdateService(HttpClient http, string currentVersion, Func<DonorLicense>? loadDonor = null)
{
    private const string Server = "https://donat-bot.containerapps.ru/windows/updates/latest";
    private const string StoragePath = "/donskikh-player/windows-releases/";
    private static Uri LatestApi => new(IsTestServer ? Environment.GetEnvironmentVariable("DONSKIKH_UPDATE_API")! : Server);

    /// <summary>Только локальный стенд может подменить адрес и ключ подписи.</summary>
    public static bool IsTestServer => Environment.GetEnvironmentVariable("DONSKIKH_UPDATE_API") is { Length: > 0 } api && IsLocal(api);

    public static bool IsLocal(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp && u.IsLoopback;
    public static string SigningKey => IsTestServer && Environment.GetEnvironmentVariable("DONSKIKH_UPDATE_PUBKEY") is { Length: > 0 } k
        ? k : UpdateSignature.PublicKey;

    private readonly SemaphoreSlim _checkGate = new(1);

    public string CurrentVersion { get; } = currentVersion;

    public static string Version => typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "0";

    public static HttpClient CreateClient(bool allowRedirects = true)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = allowRedirects })
        {
            Timeout = TimeSpan.FromMinutes(5),
            MaxResponseContentBufferSize = 128 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"DONSKIKH-Player-Windows/{Version}");
        return client;
    }

    /// <summary>Почему проверка не удалась: от этого зависит, что сказать человеку и стоит ли повторять.</summary>
    public enum FailureKind
    {
        /// <summary>Сервер не ответил за отведённое время (W6: спящий контейнер просыпается до минуты).</summary>
        Timeout,
        /// <summary>Нет соединения: DNS, обрыв, сеть недоступна.</summary>
        Network,
        /// <summary>Сервер ответил ошибкой 5xx или 429 — временно.</summary>
        Server,
        /// <summary>Ответ не разобрать или неожиданный код — повтор не поможет.</summary>
        BadResponse,
        /// <summary>Отменено самим плеером (закрытие окна, выход).</summary>
        Canceled,
    }

    public abstract record CheckResult
    {
        public sealed record Available(AppRelease Release) : CheckResult;
        public sealed record AccessRequired : CheckResult;
        public sealed record ChannelUnavailable : CheckResult;
        public sealed record UpToDate : CheckResult;
        public sealed record Skipped : CheckResult;
        public sealed record Failed(string Message, FailureKind Kind = FailureKind.BadResponse) : CheckResult;
    }

    /// <summary>
    /// Сколько ждать одну попытку. W6 (14.12): контейнер бота засыпает (minInstanceCount 0), первое соединение
    /// после сна — TLS 18–49 с, первый байт 24–54 с; прежние 15 с обрывали каждую проверку.
    /// </summary>
    internal TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(75);
    /// <summary>Общий предел на проверку со всеми попытками — дольше человек ждать не должен.</summary>
    internal TimeSpan TotalBudget { get; init; } = TimeSpan.FromSeconds(150);
    /// <summary>Пауза перед единственным повтором (если сервер не просит Retry-After).</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Для тестов: свой адрес канала без ключа дона.</summary>
    internal Uri? TestEndpoint { get; init; }
    private const int MaxAttempts = 2;

    public async Task<CheckResult> CheckAsync(bool userInitiated, DateTimeOffset? now = null, CancellationToken cancel = default)
    {
        if (userInitiated)
        {
            try { await _checkGate.WaitAsync(cancel); }
            catch (OperationCanceledException) { return new CheckResult.Failed("canceled", FailureKind.Canceled); }
        }
        else if (!_checkGate.Wait(0))
            return new CheckResult.Skipped();

        var clock = Stopwatch.StartNew();
        try
        {
            if (!userInitiated)
            {
                var state = AppState.Load();
                var currentTime = now ?? DateTimeOffset.Now;
                if (!state.AutomaticChecks || state.LastCheck is { } last &&
                    last <= currentTime && currentTime - last < UpdateRules.CheckInterval)
                    return new CheckResult.Skipped();
            }
            var testing = TestEndpoint != null || IsTestServer;
            var endpoint = TestEndpoint ?? LatestApi;
            var donor = testing ? null : loadDonor?.Invoke();
            if (!testing && donor?.Token == null) return new CheckResult.AccessRequired();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            budget.CancelAfter(TotalBudget);

            for (var attempt = 1; ; attempt++)
            {
                var started = clock.Elapsed;
                var outcome = await AttemptAsync(endpoint, donor, userInitiated, now, budget.Token, cancel);
                var took = clock.Elapsed - started;
                var left = TotalBudget - clock.Elapsed;
                AppLog.Info($"Проверка обновлений: попытка {attempt}/{MaxAttempts}, {took.TotalSeconds:0.0} с — {outcome.Log}");
                if (outcome.Result is not CheckResult.Failed { Kind: FailureKind.Timeout or FailureKind.Network or FailureKind.Server } failed
                    || attempt >= MaxAttempts || cancel.IsCancellationRequested)
                    return outcome.Result;
                var delay = outcome.RetryAfter ?? RetryDelay;
                // Retry-After дальше бюджета (на саму попытку нужна хотя бы треть оставшегося) — не ждать впустую.
                if (delay >= left * 2 / 3) return failed;
                try { await Task.Delay(delay, budget.Token); }
                catch (OperationCanceledException)
                {
                    return cancel.IsCancellationRequested ? new CheckResult.Failed("canceled", FailureKind.Canceled) : failed;
                }
            }
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private sealed record Attempt(CheckResult Result, string Log, TimeSpan? RetryAfter = null);

    private async Task<Attempt> AttemptAsync(Uri endpoint, DonorLicense? donor, bool userInitiated, DateTimeOffset? now,
        CancellationToken budget, CancellationToken userCancel)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget);
        attempt.CancelAfter(AttemptTimeout);
        try
        {
            using var request = Request(endpoint, donor);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(request, attempt.Token);
            var code = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                return new(new CheckResult.AccessRequired(), $"HTTP {code}, доступ не принят");
            if (response.StatusCode == HttpStatusCode.Gone)
            {
                AppLog.Warn("Сервер обновлений Windows: HTTP 410, канал не обслуживается.");
                return new(new CheckResult.ChannelUnavailable(), "HTTP 410");
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                AppState.Update(s => s with { LastCheck = now ?? DateTimeOffset.Now });
                return new(new CheckResult.UpToDate(), "HTTP 404, выпусков ещё нет");
            }
            if (code == 429 || code >= 500)
                return new(new CheckResult.Failed($"HTTP {code}", FailureKind.Server), $"HTTP {code}, сервер занят",
                    RetryAfterOf(response));
            if (!response.IsSuccessStatusCode)
                return new(new CheckResult.Failed($"HTTP {code}", FailureKind.BadResponse), $"HTTP {code}");
            var release = UpdateRules.Parse(await response.Content.ReadAsStringAsync(attempt.Token), endpoint);
            var updated = AppState.Update(s => s with { LastCheck = now ?? DateTimeOffset.Now });
            var offer = UpdateRules.ShouldOffer(release, CurrentVersion, updated.SkippedVersion, userInitiated);
            return new(offer ? new CheckResult.Available(release) : new CheckResult.UpToDate(),
                $"HTTP {code}, последняя {release.Version}, у нас {CurrentVersion}");
        }
        catch (OperationCanceledException) when (userCancel.IsCancellationRequested)
        {
            return new(new CheckResult.Failed("canceled", FailureKind.Canceled), "отменено");
        }
        catch (OperationCanceledException)
        {
            return new(new CheckResult.Failed("timeout", FailureKind.Timeout),
                budget.IsCancellationRequested ? "общий предел времени" : $"нет ответа за {AttemptTimeout.TotalSeconds:0} с");
        }
        catch (HttpRequestException ex)
        {
            return new(new CheckResult.Failed(ex.HttpRequestError.ToString(), FailureKind.Network), $"нет соединения ({ex.HttpRequestError})");
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new(new CheckResult.Failed(ex.GetType().Name, FailureKind.BadResponse), $"ответ не разобран ({ex.GetType().Name})");
        }
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } d } => d,
        { Date: { } at } => at - DateTimeOffset.UtcNow is { Ticks: > 0 } wait ? wait : TimeSpan.Zero,
        _ => null,
    };

    /// <summary>Что сказать человеку о неудачной проверке.</summary>
    public static string FailureText(FailureKind kind) => kind switch
    {
        FailureKind.Timeout => L.T("Сервер обновлений не ответил вовремя. Попробуйте ещё раз через пару минут."),
        FailureKind.Server => L.T("Сервер обновлений временно занят. Попробуйте ещё раз позже."),
        FailureKind.BadResponse => L.T("Сервер обновлений ответил непонятно. Попробуйте ещё раз позже."),
        _ => L.T("Не удалось проверить обновления. Проверьте подключение к интернету."),
    };

    public static void Skip(AppRelease release) => AppState.Update(s => s with { SkippedVersion = release.Version });

    public static string DownloadsFolder() => Core.Library.FreshDownloads.Folder() ?? Path.GetTempPath();

    /// <summary>Скачивает установщик в «Загрузки» (во временный файл, затем переименование).</summary>
    public async Task<string> DownloadAsync(AppRelease release, IProgress<double>? progress = null, string? folder = null, CancellationToken ct = default)
    {
        if (release.SetupUrl == null) throw new InvalidOperationException(L.T("В выпуске нет установщика для Windows."));
        if (release.Signature == null) throw new InvalidOperationException(L.T("У обновления нет подписи автора — скачивание отменено."));
        var signature = Encoding.UTF8.GetBytes(release.Signature);
        using var response = await FetchInstallerAsync(release.Version, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? release.SetupSize ?? 0;
        var target = UniquePath(Path.Combine(folder ?? DownloadsFolder(), $"DONSKIKH-Media-Player-{release.Version}-setup.exe"));
        var temp = target + ".download";
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = File.Create(temp))
            {
                var buffer = new byte[81920];
                long done = 0;
                int n;
                while ((n = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    done += n;
                    if (total > 0) progress?.Report(Math.Min(1, done / (double)total));
                }
                if (done == 0) throw new IOException(L.T("Пустой файл"));
            }
            CheckInstaller(temp, release.SetupSize);
            await using (var check = File.OpenRead(temp))
                if (!UpdateSignature.IsValid(check, release.Version, signature, SigningKey))
                {
                    AppLog.Warn($"Обновление {release.Version}: подпись не сходится — установщик удалён");
                    throw new IOException(L.T("Подпись обновления не сходится с ключом автора — установщик не запущен."));
                }
            File.Move(temp, target);
            lock (Verified) Verified[target] = (release.Version, signature);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } }
        AppLog.Info($"Обновление {release.Version} скачано: {Path.GetFileName(target)}");
        AppState.Update(s => s with
        {
            DownloadedInstallers = new Dictionary<string, string>(s.DownloadedInstallers ?? [], StringComparer.OrdinalIgnoreCase) { [target] = release.Version },
        });
        return target;
    }

    /// <summary>
    /// Убрать из «Загрузок» установщики, которые скачал сам плеер и чья версия уже установлена (или старше) — каждый
    /// весит десятки мегабайт (Mac 1.1.15). Чужие файлы не трогаются: только записанные при скачивании.
    /// </summary>
    public static int RemoveInstalledInstallers(string currentVersion)
    {
        var removed = 0;
        AppState.Update(s =>
        {
            if (s.DownloadedInstallers is not { Count: > 0 } list) return s;
            var left = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, version) in list)
            {
                if (AppVersion.IsNewer(version, currentVersion)) { left[path] = version; continue; }
                try
                {
                    if (File.Exists(path)) { File.Delete(path); removed++; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left[path] = version; }
            }
            return s with { DownloadedInstallers = left.Count > 0 ? left : null };
        });
        if (removed > 0) AppLog.Info($"Удалены скачанные установщики уже установленных версий: {removed}");
        return removed;
    }

    private async Task<HttpResponseMessage> FetchInstallerAsync(string version, CancellationToken ct)
    {
        if (!UpdateRules.IsReleaseVersion(version)) throw new FormatException("Некорректная версия Windows.");
        var endpoint = new Uri(LatestApi, "download/" + version);
        if (IsTestServer) return await http.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, ct);

        var donor = loadDonor?.Invoke();
        if (donor?.Token == null) throw new IOException(L.T("Подтвердите доступ дона, чтобы скачать обновление."));
        using var request = Request(endpoint, donor);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new IOException(L.T("Сервер отклонил ключ дона для этого компьютера."));
        if (response.StatusCode != HttpStatusCode.Found || !IsWindowsStorage(response.Headers.Location, version))
            throw new IOException(L.T("Сервер не выдал ссылку на установщик Windows."));
        // Ключ дона остаётся на сервере бота. На Cloud.ru уходит только подписанная ссылка.
        return await http.GetAsync(response.Headers.Location!, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static HttpRequestMessage Request(Uri endpoint, DonorLicense? donor)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (donor?.Token is { } token)
        {
            request.Headers.Add("X-DMP-Key", token);
            request.Headers.Add("X-DMP-Machine", donor.Machine);
        }
        return request;
    }

    internal static bool IsWindowsStorage(Uri? uri, string version)
    {
        if (uri is not { IsAbsoluteUri: true, Scheme: "https", Host: "s3.cloud.ru", IsDefaultPort: true, UserInfo.Length: 0 })
            return false;
        var name = $"DONSKIKH-Media-Player-{version}-win-x64-setup.exe";
        return System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath,
            @"\A" + StoragePath + "[0-9a-f]{64}/" + System.Text.RegularExpressions.Regex.Escape(name) + @"\z");
    }

    /// <summary>
    /// Скачано то, что нужно: программа Windows (начинается с «MZ») и размер — как в выпуске. Иначе (страница ошибки,
    /// обрыв) файл не запускается (как на Mac 1.1.8: «Обновление скачивает только настоящий образ»).
    /// </summary>
    public static void CheckInstaller(string path, long? expectedSize)
    {
        var info = new FileInfo(path);
        if (expectedSize is > 0 && info.Length != expectedSize)
            throw new IOException(L.F("Файл скачан не полностью ({0} из {1} байт).", info.Length, expectedSize.Value));
        Span<byte> head = stackalloc byte[2];
        using (var s = File.OpenRead(path))
            if (s.Read(head) < 2 || head[0] != (byte)'M' || head[1] != (byte)'Z')
                throw new IOException(L.T("Скачанный файл — не установщик программы."));
    }

    /// <summary>Скачанные и проверенные установщики: путь → версия и подпись (для повторной проверки перед запуском).</summary>
    private static readonly Dictionary<string, (string Version, byte[] Signature)> Verified = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Запускает установщик; он закрывает плеер, ставит новую версию поверх и может запустить её. Скачанный этой
    /// программой файл перед запуском проверяется ещё раз и держится открытым только для чтения до запуска —
    /// подменить его между проверкой и запуском нельзя (аудит 01.12).
    /// </summary>
    public static void RunInstaller(string path, bool silent = false)
    {
        var info = new ProcessStartInfo(path) { UseShellExecute = true };
        if (silent) foreach (var a in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART" }) info.ArgumentList.Add(a);
        (string Version, byte[] Signature) known;
        lock (Verified)
            if (!Verified.TryGetValue(path, out known))
                throw new IOException(L.T("Подпись обновления не сходится с ключом автора — установщик не запущен.")); // только проверенное при скачивании
        using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!UpdateSignature.IsValid(hold, known.Version, known.Signature, SigningKey))
            throw new IOException(L.T("Подпись обновления не сходится с ключом автора — установщик не запущен."));
        Process.Start(info);
    }

    public static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Donskikh.Core;

/// <summary>
/// Подтверждение «я дон сообщества» — перенос <c>DonorLicense</c> (Mac 1.1.10–1.1.12). Плеер работает всегда;
/// подтверждённым донам приходят обновления, остальным — мягкое предложение поддержать.
///
/// Ключ выдаёт бот сообщества: <c>DMP1.&lt;payload&gt;.&lt;signature&gt;</c> (base64url без «=»), payload — JSON
/// <c>{"iat":…,"kind":"don","sub":"&lt;16 hex&gt;"}</c>, подпись Ed25519 по строке <c>DMP1.&lt;payload&gt;</c>. В ключе нет ни
/// имени, ни страницы ВК. Проверяется здесь, без сети, открытым ключом бота. Ключ бессрочный.
///
/// Как ключ попадает в плеер (без входа в ВК из плеера): код из 6 знаков от бота — плеер спрашивает у бота ключ по коду
/// и обезличенному номеру этого компьютера (<c>GET /verify/&lt;КОД&gt;?m=&lt;номер&gt;</c>, <see cref="MachineId"/>). Бот
/// вшивает номер в ключ (<c>"mid"</c>), и ключ работает только на этом компьютере (Mac 1.1.15; Windows 0.17.0).
/// Ключ без номера (прежние версии, ссылка, файл «Ключ дона») не принимается: скопированный ключ иначе работал бы
/// где угодно. Донам 0.16.x нужно один раз ввести новый код.
/// </summary>
public sealed class DonorLicense
{
    /// <summary>Открытый ключ бота (32 байта, base64) — тот же, что в Mac-версии. Секрет — только у бота.</summary>
    public const string BotPublicKey = "zplPsrtZMylBk28RBJ9d6Dowo77wQjI3TVH46Z+Nhmw=";
    public const string VerifyBase = "https://donat-bot.containerapps.ru/verify/";
    /// <summary>«Написать боту» — сообщество во ВКонтакте; открывается в браузере только по нажатию человека.</summary>
    public const string BotChatUrl = "https://vk.me/kvn.online";

    /// <param name="Machine">Номер компьютера, к которому привязан ключ; null — ключ без привязки.</param>
    public sealed record Payload(string Subject, DateTimeOffset IssuedAt, string? Machine = null);

    public enum ConfirmResult { Confirmed, BadCode, NotFound, Network, BadKey }

    private sealed class Stored
    {
        [JsonPropertyName("token")] public string? Token { get; set; }
        [JsonPropertyName("welcomeShown")] public bool WelcomeShown { get; set; }
    }

    private readonly string _path;
    private readonly string _publicKey;
    private readonly object _gate = new();

    /// <summary>Номер этого компьютера (<see cref="MachineId"/>; в тестах — подмена).</summary>
    public string Machine { get; }

    public string? Token { get; private set; }
    public Payload? Info { get; private set; }
    public bool IsConfirmed => Info != null;

    /// <param name="path">Файл, где хранится подтверждение (рядом с настройками программы).</param>
    /// <param name="machine">Номер компьютера; null — номер этого компьютера.</param>
    public DonorLicense(string path, string publicKey = BotPublicKey, string? machine = null)
    {
        _path = path;
        _publicKey = publicKey;
        Machine = machine ?? MachineId.ForThisComputer(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (Load().Token is not { } token) return;
        if (Verify(token, publicKey, Machine) is { } payload)
        {
            Token = token;
            Info = payload;
        }
        else if (Verify(token, publicKey) is { } other)
            AppLog.Info(other.Machine == null
                ? "Ключ дона без привязки к компьютеру (прежняя версия) — нужно подтвердить кодом"
                : "Ключ дона выдан для другого компьютера — нужно подтвердить кодом");
    }

    private Stored Load()
    {
        try { return File.Exists(_path) ? JsonSerializer.Deserialize<Stored>(File.ReadAllText(_path)) ?? new() : new(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return new(); }
    }

    private void Save(Action<Stored> change)
    {
        lock (_gate)
        {
            var stored = Load();
            change(stored);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                File.WriteAllText(_path, JsonSerializer.Serialize(stored));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn($"Подтверждение дона не сохранено: {ex.Message}"); }
        }
    }

    // ── Проверка ключа ────────────────────────────────────────────────────────

    /// <summary>Разбор и проверка подписи; null — не ключ дона или подпись не сходится.</summary>
    /// <param name="machine">Задан — ключ должен быть привязан именно к этому номеру компьютера (без номера — null).</param>
    public static Payload? Verify(string raw, string publicKey = BotPublicKey, string? machine = null)
    {
        var text = raw.Trim();
        var parts = text.Split('.');
        if (parts.Length != 3 || parts[0] != "DMP1" || Base64Url(parts[1]) is not { } body || Base64Url(parts[2]) is not { } signature)
            return null;
        byte[] key;
        try { key = Convert.FromBase64String(publicKey); }
        catch (FormatException) { return null; }
        if (key.Length != Ed25519.PublicKeySize || signature.Length != Ed25519.SignatureSize) return null;
        var message = Encoding.UTF8.GetBytes($"DMP1.{parts[1]}");
        bool valid;
        try { valid = Ed25519.Verify(signature, 0, key, 0, message, 0, message.Length); }
        catch (ArgumentException) { return null; }
        if (!valid) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("kind", out var kind) || kind.GetString() != "don"
                || !root.TryGetProperty("sub", out var sub) || sub.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(sub.GetString()))
                return null;
            var issued = root.TryGetProperty("iat", out var iat) && iat.TryGetDouble(out var seconds) ? seconds : 0;
            string? bound = null;
            if (root.TryGetProperty("mid", out var mid))
            {
                if (mid.ValueKind != JsonValueKind.String || !MachineId.IsValid(mid.GetString())) return null;
                bound = mid.GetString();
            }
            if (machine != null && bound != machine) return null;
            return new Payload(sub.GetString()!, DateTimeOffset.FromUnixTimeMilliseconds((long)(issued * 1000)), bound);
        }
        catch (JsonException) { return null; }
    }

    public static byte[]? Base64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        while (s.Length % 4 != 0) s += "=";
        try { return Convert.FromBase64String(s); }
        catch (FormatException) { return null; }
    }

    // ── Приём ─────────────────────────────────────────────────────────────────

    /// <summary>Ключ из ответа бота (ссылка, файл — тоже сюда). Принимается только ключ, привязанный к этому
    /// компьютеру. false — ключ не подошёл, прежнее подтверждение не меняется.</summary>
    public bool Accept(string raw)
    {
        if (Verify(raw, _publicKey, Machine) is not { } payload)
        {
            AppLog.Info("Ключ дона не подошёл");
            return false;
        }
        var text = raw.Trim();
        Token = text;
        Info = payload;
        Save(s => s.Token = text);
        AppLog.Info("Подтверждение дона принято");
        return true;
    }

    /// <summary>Ссылка <c>donskikh://confirm?t=&lt;ключ&gt;</c>; null — это не ссылка подтверждения.</summary>
    public bool? AcceptUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || !uri.Scheme.Equals("donskikh", StringComparison.OrdinalIgnoreCase)
            || !uri.Host.Equals("confirm", StringComparison.OrdinalIgnoreCase)) return null;
        var token = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .FirstOrDefault(p => p[0] == "t") is [_, var value] ? Uri.UnescapeDataString(value) : "";
        return Accept(token);
    }

    /// <summary>Файл «Ключ дона.donskikhkey»; читаются не больше 4 КБ.</summary>
    public bool AcceptKeyFile(string path)
    {
        // Файл ключа на сетевом пути не читаем: обращение отдало бы чужому серверу вход Windows (аудит 08.12).
        if (OperatingSystem.IsWindows() && NetworkPath.IsNetwork(path)) return false;
        try
        {
            using var stream = File.OpenRead(path);
            var buffer = new byte[4096];
            var n = stream.Read(buffer, 0, buffer.Length);
            return Accept(Encoding.UTF8.GetString(buffer, 0, n));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static string? NormalizedCode(string raw)
    {
        var code = new string(raw.ToUpperInvariant().Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        return Regex.IsMatch(code, "^[A-Z2-9]{6}$") ? code : null;
    }

    /// <summary>Код из 6 знаков от бота: плеер спрашивает у бота ключ по коду и номеру компьютера (больше ничего).</summary>
    public async Task<ConfirmResult> ConfirmCodeAsync(string raw, HttpClient http, CancellationToken ct = default)
    {
        if (NormalizedCode(raw) is not { } code) return ConfirmResult.BadCode;
        HttpResponseMessage response;
        string body;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, VerifyBase + code + "?m=" + Machine);
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ReportBot.BotWait); // бот после сна отвечает до минуты (W6)
            response = await http.SendAsync(request, cts.Token);
            body = await response.Content.ReadAsStringAsync(cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            AppLog.Info($"Код дона: нет связи с ботом ({ex.GetType().Name})");
            return ConfirmResult.Network;
        }
        using (response)
        {
            if ((int)response.StatusCode != 200) return (int)response.StatusCode == 404 ? ConfirmResult.NotFound : ConfirmResult.Network;
        }
        return Accept(body.Length > 4096 ? body[..4096] : body) ? ConfirmResult.Confirmed : ConfirmResult.BadKey;
    }

    // ── Окно при первом запуске ───────────────────────────────────────────────

    /// <summary>Показать мягкое окно один раз (первый запуск без подтверждения). Сразу помечается показанным.</summary>
    public bool RegisterWelcome()
    {
        if (IsConfirmed || Load().WelcomeShown) return false;
        Save(s => s.WelcomeShown = true);
        return true;
    }

    /// <summary>Контакт в заявке на ключ обязателен: хотя бы 3 знака, не только пробелы.</summary>
    public static bool IsUsableContact(string raw) => raw.Trim().Length >= 3;

    public override string ToString() => IsConfirmed
        ? string.Create(CultureInfo.InvariantCulture, $"дон с {Info!.IssuedAt:yyyy-MM-dd}") : "не подтверждён";
}

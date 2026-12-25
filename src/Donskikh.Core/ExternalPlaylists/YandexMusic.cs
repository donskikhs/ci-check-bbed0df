using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Donskikh.Core.ExternalPlaylists;

/// <summary>Ссылка Яндекс Музыки, разобранная на проверенные части: в запрос попадают только они, а не сама ссылка.</summary>
public abstract record YandexLink
{
    /// <summary><c>/users/&lt;владелец&gt;/playlists/&lt;номер&gt;</c></summary>
    public sealed record User(string Owner, string Number) : YandexLink;
    /// <summary><c>/playlists/&lt;lk.…|ar.…|uuid&gt;</c> — новые ссылки «Поделиться».</summary>
    public sealed record Shared(string Id) : YandexLink;
    /// <summary><c>/album/&lt;id&gt;/track/&lt;id&gt;</c> или <c>/track/&lt;id&gt;</c></summary>
    public sealed record Track(string Id) : YandexLink;

    public Uri ApiAddress => new("https://" + YandexMusic.ApiHost + this switch
    {
        User u => $"/users/{u.Owner}/playlists/{u.Number}",
        Shared s => $"/playlist/{s.Id}",
        Track t => $"/tracks/{t.Id}",
        _ => throw new InvalidOperationException(),
    });
}

/// <summary>Почему ссылку не удалось прочитать; <see cref="Exception.Message"/> — готовый текст для окна.</summary>
public sealed class YandexMusicException(YandexMusicException.Reason why, string message) : Exception(message)
{
    public enum Reason { NotALink, NotFound, Closed, Region, RateLimited, Captcha, Server, BadResponse, TooLarge, Offline, Timeout }
    public Reason Why { get; } = why;
}

/// <summary>
/// Открытый плейлист или трек Яндекс Музыки по ссылке — перенос <c>YandexMusicPlaylist.swift</c> и разбора трека из
/// <c>SingleTrackSearch.swift</c> (Mac 1.1.17). Читается без входа через <c>api.music.yandex.net</c> — тот же адрес, что у
/// приложений Яндекса; это не официальный API: поменяется — остаётся вставка списка текстом. Звук не скачивается.
/// Запрос — только на этот адрес по https; переадресации не выполняются; cookies не хранятся.
/// </summary>
public sealed partial class YandexMusic(HttpClient http)
{
    public const string ApiHost = "api.music.yandex.net";
    /// <summary>Трек в ответе — около 3 КБ, плейлист Яндекса — до 10 000 треков.</summary>
    public const int MaxResponseBytes = 64 * 1024 * 1024;

    /// <summary>Сколько ждать ответа и каждой следующей порции данных (общего срока у длинного плейлиста нет).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    public int ResponseLimit { get; init; } = MaxResponseBytes;

    public static HttpClientHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
    };

    public static HttpClient CreateClient(string version)
    {
        var client = new HttpClient(CreateHandler()) { Timeout = System.Threading.Timeout.InfiniteTimeSpan }; // срок — свой, см. Timeout
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"DONSKIKH-Player-Windows/{version}");
        return client;
    }

    // ── Ссылка ───────────────────────────────────────────────────────────────

    private static readonly string[] Hosts =
        ["music.yandex.ru", "music.yandex.com", "music.yandex.by", "music.yandex.kz", "music.yandex.uz", "music.yandex.net"];

    [GeneratedRegex(@"https?://[^\s<>""'«»]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Address();
    [GeneratedRegex(@"^(?!\.+$)[A-Za-z0-9._\-]{1,200}$", RegexOptions.CultureInvariant)] private static partial Regex SafePart();

    /// <summary>Ссылка из вставленного текста («Послушай: https://…, отличный плейлист»); не Яндекс Музыка — null.</summary>
    public static YandexLink? ParseLink(string text)
    {
        var raw = text.Trim();
        if (Address().Match(raw) is { Success: true } found) raw = found.Value;
        else if (raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(w => w.Contains("music.yandex.", StringComparison.OrdinalIgnoreCase)) is { } word)
            raw = word;
        raw = raw.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '»', '"', '\'', '…');
        if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http") || !url.IsDefaultPort
            || url.UserInfo.Length > 0 || !Hosts.Any(h => url.IdnHost.Equals(h, StringComparison.OrdinalIgnoreCase)
                                                          || url.IdnHost.EndsWith("." + h, StringComparison.OrdinalIgnoreCase))) return null;
        var p = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool Safe(string s) => SafePart().IsMatch(s);
        bool Number(string s) => s.Length is > 0 and <= 20 && s.All(char.IsAsciiDigit);
        var users = Array.IndexOf(p, "users");
        if (users >= 0 && p.Length > users + 3 && p[users + 2] == "playlists" && Safe(p[users + 1]) && Number(p[users + 3]))
            return new YandexLink.User(p[users + 1], p[users + 3]);
        var iframe = Array.IndexOf(p, "iframe");
        if (iframe >= 0 && p.Length > iframe + 3 && p[iframe + 1] == "playlist" && Safe(p[iframe + 2]) && Number(p[iframe + 3]))
            return new YandexLink.User(p[iframe + 2], p[iframe + 3]);
        // Ссылка на плейлист пользователя, не прошедшая проверку выше, — не подменять её новой формой.
        if (users >= 0 || iframe >= 0) return null;
        if (p is ["album", var album, "track", var id] && Number(album) && Number(id) || p is ["track", var only] && Number(id = only))
            return new YandexLink.Track(id);
        var shared = Array.IndexOf(p, "playlists");
        return shared >= 0 && p.Length > shared + 1 && Safe(p[shared + 1]) ? new YandexLink.Shared(p[shared + 1]) : null;
    }

    // ── Запрос ───────────────────────────────────────────────────────────────

    /// <summary>Один запрос к Яндексу. Ошибки — <see cref="YandexMusicException"/>; отмена — OperationCanceledException.</summary>
    public async Task<ExternalPlaylist> LoadAsync(string text, CancellationToken ct = default)
    {
        var link = ParseLink(text) ?? throw Fail(YandexMusicException.Reason.NotALink);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, link.ApiAddress);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.AcceptLanguage.ParseAdd("ru"); // имена — как в русском интерфейсе Яндекса («Кино», а не «Kino»)
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > ResponseLimit) throw Fail(YandexMusicException.Reason.TooLarge);
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using var body = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
            {
                if (body.Length + read > ResponseLimit) throw Fail(YandexMusicException.Reason.TooLarge);
                body.Write(buffer, 0, read);
                limit.CancelAfter(Timeout);
            }
            var data = body.GetBuffer().AsMemory(0, (int)body.Length);
            if (Failure(link, (int)response.StatusCode, data.Span) is { } failure) throw failure;
            return Parse(link, data);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Fail(YandexMusicException.Reason.Timeout); }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            AppLog.Warn($"Яндекс Музыка: {ex.Message}");
            throw Fail(YandexMusicException.Reason.Offline);
        }
        catch (InvalidDataException) { throw Fail(YandexMusicException.Reason.BadResponse); } // испорченное сжатие ответа
    }

    private static YandexMusicException? Failure(YandexLink link, int status, ReadOnlySpan<byte> data)
    {
        if (LooksLikeCaptcha(data)) return Fail(YandexMusicException.Reason.Captcha);
        return status switch
        {
            >= 200 and < 300 => null,
            404 or 410 => NotFound(link),
            400 when link is YandexLink.Track => NotFound(link),
            401 => Fail(YandexMusicException.Reason.Closed),
            403 when link is not YandexLink.Track => Fail(YandexMusicException.Reason.Closed),
            403 or 451 => Fail(YandexMusicException.Reason.Region, status),
            429 => Fail(YandexMusicException.Reason.RateLimited),
            // Переадресация (3xx) не выполняется: сюда же.
            _ => Fail(YandexMusicException.Reason.Server, status),
        };
    }

    private static bool LooksLikeCaptcha(ReadOnlySpan<byte> data)
    {
        var head = Encoding.UTF8.GetString(data[..Math.Min(data.Length, 200_000)]);
        return head.Contains("<html", StringComparison.OrdinalIgnoreCase) && head.Contains("captcha", StringComparison.OrdinalIgnoreCase);
    }

    // ── Ответ ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Плейлист: <c>result.title</c>, <c>trackCount</c>, <c>tracks[].track</c> (<c>title</c>, <c>version</c>,
    /// <c>artists[].name</c>, <c>durationMs</c>, <c>isrc</c>); трек: <c>result[0]</c> с теми же полями.
    /// На Mac 1.1.17 код записи берётся только у одного трека; здесь — и у плейлиста, когда он есть в ответе (W10 №14).
    /// </summary>
    public static ExternalPlaylist Parse(YandexLink link, ReadOnlyMemory<byte> data)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            var root = json.RootElement;
            if (link is YandexLink.Track(var id)) return ParseSingle(root, id);
            if (Get(root, "result") is not { ValueKind: JsonValueKind.Object } result) throw Fail(YandexMusicException.Reason.BadResponse);
            if (Get(result, "available") is { ValueKind: JsonValueKind.False } || Text(result, "visibility") == "private")
                throw Fail(YandexMusicException.Reason.Closed);
            // Нет массива tracks — ответ не тот (другая схема), а не пустой плейлист; явно пустой — «В списке нет треков».
            if (Get(result, "tracks") is not { ValueKind: JsonValueKind.Array } items) throw Fail(YandexMusicException.Reason.BadResponse);
            var tracks = items.EnumerateArray()
                .Select(i => Get(i, "track") is { ValueKind: JsonValueKind.Object } t ? ParseTrack(t, outer: i) : ParseTrack(i)).OfType<ExternalTrack>().ToList();
            int? declared = Get(result, "trackCount") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var count) ? count : null;
            // Число не пришло или меньше присланного, а часть строк не разобрана — тоже «отдала N из M».
            if (items.GetArrayLength() is var sent && sent > tracks.Count) declared = Math.Max(declared ?? 0, sent);
            if (tracks.Count == 0 && declared > 0) throw Fail(YandexMusicException.Reason.BadResponse);
            return new ExternalPlaylist(Text(result, "title")?.Trim() ?? "", tracks, declared);
        }
        // InvalidOperationException — строка с испорченными знаками внутри верного JSON.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw Fail(YandexMusicException.Reason.BadResponse); }
    }

    private static ExternalPlaylist ParseSingle(JsonElement root, string id)
    {
        if (Get(root, "error") != null) throw NotFound(new YandexLink.Track(id));
        if (Get(root, "result") is not { ValueKind: JsonValueKind.Array } rows || rows.GetArrayLength() == 0
            || (Get(rows[0], "id") is { } found ? found.ToString() : "") != id || ParseTrack(rows[0]) is not { Artists.Count: > 0 } track)
            throw Fail(YandexMusicException.Reason.BadResponse);
        return new ExternalPlaylist(track.DisplayName, [track], IsSingleTrack: true);
    }

    /// <param name="outer">Элемент плейлиста, в который вложен трек: код записи бывает и на нём.</param>
    private static ExternalTrack? ParseTrack(JsonElement track, JsonElement outer = default)
    {
        if (Text(track, "title") is not { } title || string.IsNullOrWhiteSpace(title)) return null;
        var artists = Get(track, "artists") is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Select(a => Text(a, "name")).OfType<string>().ToList() : [];
        var ms = Get(track, "durationMs") is { ValueKind: JsonValueKind.Number } d ? d.GetDouble() : 0;
        return new ExternalTrack(artists, title, Text(track, "version"), ms / 1000, Models.Isrc.Normalize(Text(track, "isrc")) ?? Text(outer, "isrc"));
    }

    private static JsonElement? Get(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    private static string? Text(JsonElement e, string name) => Get(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    // ── Сообщения ────────────────────────────────────────────────────────────

    private static YandexMusicException NotFound(YandexLink link) => new(YandexMusicException.Reason.NotFound, link is YandexLink.Track
        ? Localizer.F("{0}: трек не найден. Проверьте ссылку.", Localizer.T("Яндекс Музыка"))
        : Localizer.T("Плейлист не найден. Проверьте ссылку: возможно, она устарела или плейлист удалили."));

    private static YandexMusicException Fail(YandexMusicException.Reason why, int status = 0) => new(why, why switch
    {
        YandexMusicException.Reason.NotALink => Localizer.T("Это не ссылка на плейлист или трек Яндекс Музыки. Откройте плейлист, нажмите «Поделиться» → «Скопировать ссылку» и вставьте её сюда."),
        YandexMusicException.Reason.Closed => Localizer.T("Плейлист закрыт. Сделайте его открытым в Яндекс Музыке или вставьте список треков текстом."),
        YandexMusicException.Reason.Region => Localizer.F("{0}: нет доступа из вашего региона или запрос отклонён (код {1}).", Localizer.T("Яндекс Музыка"), status),
        YandexMusicException.Reason.RateLimited => Localizer.F("{0}: слишком много запросов. Подождите минуту и повторите.", Localizer.T("Яндекс Музыка")),
        YandexMusicException.Reason.Captcha => Localizer.F("{0} просит подтвердить, что запрос сделал человек. Откройте ссылку в браузере и повторите позже.", Localizer.T("Яндекс Музыка")),
        YandexMusicException.Reason.Server => Localizer.F("Яндекс Музыка не ответила (код {0}). Попробуйте позже или вставьте список треков текстом.", status),
        YandexMusicException.Reason.TooLarge => Localizer.T("Превышен допустимый размер ответа."),
        YandexMusicException.Reason.Offline => Localizer.T("Не удалось связаться с Яндекс Музыкой. Проверьте интернет и попробуйте ещё раз."),
        YandexMusicException.Reason.Timeout => Localizer.T("Сервис не ответил вовремя. Повторите позже."),
        _ => Localizer.T("Яндекс Музыка ответила непонятно — возможно, изменился её адрес. Вставьте список треков текстом."),
    });
}

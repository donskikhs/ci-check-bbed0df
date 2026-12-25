using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Donskikh.Core;

/// <summary>
/// Куда уходят «Отчёты о проблеме», пожелания и заявки на ключ дона — как на Mac с 1.1.13: только на сервер бота
/// сообщества (Cloud.ru). Он хранит отчёт, присылает автору письмом и ограничивает частоту по адресу. Раньше токен
/// Telegram лежал в программе под маской — по нему можно было читать и перехватывать отчёты (аудит Mac 01.12, P1);
/// автор сменил токен, старый отключён. Токена в программе больше нет.
/// </summary>
public static class ReportBot
{
    /// <summary>Сколько ждать ответа бота: контейнер засыпает, первое соединение после сна — 20–60 с (W6, 14.12).</summary>
    public static readonly TimeSpan BotWait = TimeSpan.FromSeconds(75);
    public static readonly Uri RelayUrl = new("https://donat-bot.containerapps.ru/report");
    public static bool IsConfigured => true;
}

/// <summary>Отправка на сервер бота: текст (сжат gzip) и подпись к нему (перенос <c>ReportSender</c> Mac 1.1.13).</summary>
public sealed class ReportSender(HttpClient http, Uri? relayUrl = null)
{
    public sealed class SendException(string message) : Exception(message);

    /// <summary>Не чаще одного отчёта в минуту — на случай повторных нажатий.</summary>
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(60);
    public const int CaptionLimit = 1024, MessageLimit = 4096;

    private readonly Uri _relay = relayUrl ?? ReportBot.RelayUrl;

    /// <summary>Время прошлой отправки (хранит программа); проверка частоты.</summary>
    public static void CheckInterval(DateTimeOffset? lastSent, DateTimeOffset now)
    {
        if (lastSent is not { } last) return;
        var left = MinimumInterval - (now - last);
        if (left > TimeSpan.Zero)
            throw new SendException(Localizer.F("Отчёт только что отправлен. Следующий можно отправить через {0} с.", (int)Math.Ceiling(left.TotalSeconds)));
    }

    public Task SendDocumentAsync(string text, string fileName, string caption, CancellationToken ct = default) =>
        PostAsync(MakeRequest(_relay, "file", fileName, caption, text), "Отчёт о проблеме", ct);

    public Task SendMessageAsync(string text, CancellationToken ct = default) =>
        PostAsync(MakeRequest(_relay, "message", "", "", Cut(text, MessageLimit)), "Пожелание", ct);

    /// <summary>Запрос к серверу бота: тело — текст в gzip, подпись — base64 в заголовке (как у Mac).</summary>
    public static HttpRequestMessage MakeRequest(Uri url, string kind, string fileName, string caption, string text)
    {
        using var packed = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(Encoding.UTF8.GetBytes(text));
        var content = new ByteArrayContent(packed.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Add("X-Report-Encoding", "gzip");
        request.Headers.Add("X-Report-App", "donskikh-player");
        request.Headers.Add("X-Report-Kind", kind);
        request.Headers.Add("X-Report-Name", Uri.EscapeDataString(fileName.Replace("\"", "")));
        request.Headers.Add("X-Report-Caption", Convert.ToBase64String(Encoding.UTF8.GetBytes(Cut(caption, CaptionLimit))));
        return request;
    }

    private async Task PostAsync(HttpRequestMessage request, string what, CancellationToken ct)
    {
        using (request)
        {
            HttpResponseMessage response;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ReportBot.BotWait); // бот после сна отвечает до минуты (W6)
                response = await http.SendAsync(request, timeout.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                AppLog.Warn($"{what}: сервер недоступен ({ex.GetType().Name})");
                throw new SendException(Localizer.T("Нет связи с сервером отчётов. Если включён VPN — выключите его на минуту и отправьте ещё раз. Можно и сохранить отчёт в файл и прислать автору."));
            }
            using (response)
            {
                var status = (int)response.StatusCode;
                string? error = null;
                var ok = false;
                try
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    ok = doc.RootElement.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
                    if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) error = e.GetString();
                }
                catch (JsonException) { }
                if (status == 200 && ok) { AppLog.Info($"{what} отправлено на сервер"); return; }
                // Текст ответа в журнал не пишется — только код (как на Mac).
                AppLog.Warn($"{what}: сервер не принял (HTTP {status})");
                if (status == 429) throw new SendException(Localizer.T("С этого адреса уже отправлено много отчётов за час. Попробуйте позже."));
                throw new SendException(Localizer.F("Сервер не принял отчёт: {0}", error is { Length: > 0 } ? (error.Length > 200 ? error[..200] : error) : $"HTTP {status}"));
            }
        }
    }

    private static string Cut(string text, int limit) => text.Length <= limit ? text : text[..(limit - 1)] + "…";

    /// <summary>Подпись к файлу: кто, на чём, как связаться и начало описания.</summary>
    public static string Caption(string appVersion, string system, string contact, string description, bool afterCrash)
    {
        var lines = new List<string> { $"🐞 DONSKIKH Media Player {appVersion} (Windows)", system };
        if (afterCrash) lines.Add("После неожиданного завершения");
        lines.Add($"Контакт: {(string.IsNullOrWhiteSpace(contact) ? "—" : contact.Trim())}");
        var text = string.Join("\n", lines);
        if (!string.IsNullOrWhiteSpace(description)) text += "\n\n" + description.Trim();
        return Cut(text, CaptionLimit);
    }

    /// <summary>
    /// Заявка на ключ дона от человека без ВКонтакте (Mac 1.1.10). Последняя строка — готовая команда боту сообщества.
    /// </summary>
    public static string KeyRequestText(string appVersion, string system, string contact, string note)
    {
        contact = contact.Trim().Replace("\n", " ");
        note = note.Trim();
        var result = $"🔑 Заявка на ключ дона · DONSKIKH Media Player {appVersion} (Windows)\n{system}\nКонтакт: {contact}";
        if (note.Length > 0) result += "\n\n" + (note.Length > 1000 ? note[..1000] : note);
        result += $"\n\nВыдать (написать боту в ВК): выдай ключ {(contact.Length > 200 ? contact[..200] : contact)}";
        return result.Length > MessageLimit ? result[..MessageLimit] : result;
    }

    public static string IdeaText(string appVersion, string system, string contact, string text) =>
        Cut($"💡 Пожелание · DONSKIKH Media Player {appVersion} (Windows)\n{system}\nКонтакт: {(string.IsNullOrWhiteSpace(contact) ? "—" : contact.Trim())}\n\n{text.Trim()}", MessageLimit);
}

/// <summary>
/// «Отчёт о проблеме» — один текстовый файл для автора (перенос <c>DiagnosticReport</c> с Mac): система, звук,
/// медиатека, настройки, журнал. Без «названий» пути и имена файлов заменяются метками ‹скрыто:1a2b›
/// (одинаковое значение — одинаковая метка), домашняя папка — «~».
/// </summary>
public static class DiagnosticReport
{
    public sealed record Options(string Description = "", string Contact = "", bool IncludeNames = false, bool AfterCrash = false);
    public sealed record Context(string AppVersion, string System, string Language, string Output, string Library, string Settings, string Log);

    public static string Render(Context c, Options o, DateTimeOffset? date = null)
    {
        var text = new StringBuilder()
            .AppendLine("DONSKIKH Media Player для Windows — отчёт о проблеме")
            .AppendLine($"Создан: {(date ?? DateTimeOffset.Now).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)}")
            .AppendLine($"Названия файлов: {(o.IncludeNames ? "включены" : "скрыты")}")
            .AppendLine($"Контакт: {(string.IsNullOrWhiteSpace(o.Contact) ? "—" : o.Contact.Trim())}")
            .Append(o.AfterCrash ? "Прошлый запуск завершился неожиданно\n" : "")
            .AppendLine()
            .AppendLine("== Что случилось ==")
            .AppendLine(string.IsNullOrWhiteSpace(o.Description) ? "(не описано)" : o.Description.Trim())
            .AppendLine()
            .AppendLine("== Система ==")
            .AppendLine($"Плеер: {c.AppVersion}")
            .AppendLine(c.System)
            .AppendLine($"Язык: {c.Language}")
            .AppendLine()
            .AppendLine("== Звук ==").AppendLine(c.Output).AppendLine()
            .AppendLine("== Медиатека ==").AppendLine(c.Library).AppendLine()
            .AppendLine("== Настройки ==").AppendLine(c.Settings).AppendLine()
            .AppendLine("== Журнал ==")
            .Append(c.Log)
            .ToString();
        return o.IncludeNames ? text : Redact(text);
    }

    private static readonly string[] AudioExtensions =
        // Все форматы плеера (из AudioFormats) и свои файлы — новые форматы не «забудутся» в скрытии имён (аудит 01.12).
        [.. Library.AudioFormats.Extensions.Select(e => e.TrimStart('.')).Concat(["aif", "aifc", "alac", "oga", "avi", "cue", "m3u", "m3u8", "donskikhplaylist", "donskikhlibrary", "donskikhkey", "xml", "csv"])
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(e => e.Length)];

    // Путь Windows (C:\…, \\сервер\…) или Unix (/Users/…): до расширения файла, « — », «:», кавычек или конца строки.
    private static readonly Regex PathPattern = new(
        @"(?:[A-Za-z]:\\|\\\\|(?<![\w.])/(?:Users|home|Volumes|mnt|media)/)[^\r\n:*?""<>|«»]*?(?:\.(?:" + string.Join('|', AudioExtensions) +
        @")\b|(?=\s[—–-]\s|\s\||[:\r\n""«»]|$))", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);
    private static readonly Regex FilePattern = new(@"[^\s\\/:*?""<>|«»—][^\\/:*?""<>|«»\r\n]*?\.(?:" + string.Join('|', AudioExtensions) + @")\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex QuotedPattern =
        new(@"«((?:[^«»\r\n]|(?<o>«)|(?<-o>»))+)(?(o)(?!))»|«([^»\r\n]+)»", RegexOptions.Compiled); // название само бывает с «ёлочками», и не всегда парными
    // Строки без кавычек из журналов версий до 0.19.10: старая часть журнала тоже уходит в отчёт (отчёт 6ec836).
    private static readonly Regex OldLinePattern = new(@"(?<=Прослушка: )(?!«)(.+)(?=, с -?\d+ с →)|(?<=Папка убрана из медиатеки: )(?!«)(.+)(?=, треков \d)", RegexOptions.Compiled);

    /// <summary>Пути, имена файлов и названия в «ёлочках» → метки; домашняя папка и имя пользователя → «~».</summary>
    public static string Redact(string text, string? home = null, string? user = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        user ??= Environment.UserName;
        var result = OldLinePattern.Replace(text, m => Label(m.Value));
        result = PathPattern.Replace(result, m => Label(m.Value.TrimEnd()));
        result = FilePattern.Replace(result, m => Label(m.Value));
        result = QuotedPattern.Replace(result, m => m.Value[1..^1] is var name && name.StartsWith("‹скрыто:", StringComparison.Ordinal) ? m.Value : "«" + Label(name) + "»");
        if (home.Length > 1) result = result.Replace(home, "~");
        if (user.Length > 1) result = Regex.Replace(result, $@"\b{Regex.Escape(user)}\b", "~");
        return result;
    }

    private static string Label(string value) => $"‹скрыто:{ShortHash(value)}›";

    /// <summary>Стабильная короткая метка значения (FNV-1a, 4 шестнадцатеричные цифры) — как на Mac.</summary>
    public static string ShortHash(string value)
    {
        var hash = 2_166_136_261u;
        foreach (var b in Encoding.UTF8.GetBytes(value)) { hash ^= b; hash *= 16_777_619; }
        return (hash & 0xFFFF).ToString("x4", CultureInfo.InvariantCulture);
    }

    public static string FileName(DateTime? date = null) =>
        $"DONSKIKH-report-{(date ?? DateTime.Now).ToString("yyyy-MM-dd-HHmm", CultureInfo.InvariantCulture)}.txt";

    /// <summary>Сохраняет отчёт в папку; имя занято — добавляется номер.</summary>
    public static string Save(string text, string directory, DateTime? date = null)
    {
        Directory.CreateDirectory(directory);
        var name = FileName(date);
        var path = Path.Combine(directory, name);
        for (var i = 2; File.Exists(path); i++) path = Path.Combine(directory, name.Replace(".txt", $"-{i}.txt"));
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    /// <summary>Последние <paramref name="maxBytes"/> журнала (и прошлого файла, если текущий короткий).</summary>
    public static string ReadLog(string? path, int maxBytes = 400_000)
    {
        if (path == null) return "(журнал не найден)";
        var parts = new List<string>();
        foreach (var file in new[] { Path.ChangeExtension(path, ".old.log"), path })
        {
            try { if (File.Exists(file)) parts.Add(File.ReadAllText(file)); }
            catch (IOException) { }
        }
        var all = string.Join("", parts);
        return all.Length <= maxBytes ? all : "…\n" + all[^maxBytes..];
    }
}

/// <summary>
/// Отметка «плеер запущен»: файл создаётся при запуске и удаляется при обычном выходе. Остался с прошлого раза —
/// прошлый запуск завершился неожиданно (предлагается отчёт, как на Mac). В отметке — номер процесса и время его
/// старта: если тот процесс ещё жив, это второй экземпляр рядом, а не сбой (W6, 14.12: три обхода окон подряд
/// приняли друг друга за аварию). Закрывающийся экземпляр убирает только свою отметку.
/// </summary>
public static class RunMarker
{
    public static string PathIn(string directory) => System.IO.Path.Combine(directory, "running.flag");

    /// <summary>Время старта живого процесса с этим номером; null — такого процесса нет.</summary>
    public static Func<int, DateTime?> StartTimeOf { get; set; } = pid =>
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.HasExited ? null : p.StartTime.ToUniversalTime();
        }
        catch (Exception) { return null; }
    };

    private static (int Pid, long StartTicks) Self()
    {
        using var p = System.Diagnostics.Process.GetCurrentProcess();
        long start;
        try { start = p.StartTime.ToUniversalTime().Ticks; } catch (Exception) { start = 0; }
        return (p.Id, start);
    }

    /// <summary>Номер процесса и время старта из отметки; null — отметка старого вида (одна строка) или битая.</summary>
    public static (int Pid, long StartTicks)? Owner(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return lines.Length >= 3 && int.TryParse(lines[1], CultureInfo.InvariantCulture, out var pid)
               && long.TryParse(lines[2], CultureInfo.InvariantCulture, out var ticks) ? (pid, ticks) : null;
    }

    /// <summary>Отметка принадлежит процессу, который ещё работает (тот же номер и то же время старта).</summary>
    private static bool OwnerAlive((int Pid, long StartTicks)? owner) =>
        owner is { } o && StartTimeOf(o.Pid) is { } started && Math.Abs(started.Ticks - o.StartTicks) < TimeSpan.TicksPerSecond;

    /// <summary>Отметить запуск; true — прошлый запуск не закрылся как обычно.</summary>
    public static bool Begin(string directory) => Begin(directory, Self());

    public static bool Begin(string directory, (int Pid, long StartTicks) self)
    {
        var path = PathIn(directory);
        var crashed = false;
        try
        {
            if (File.Exists(path))
            {
                var owner = Owner(File.ReadAllText(path));
                if (OwnerAlive(owner) && owner!.Value.Pid != self.Pid) return false; // работает другой экземпляр — его отметку не трогаем
                crashed = true;
            }
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, string.Join("\n", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
                self.Pid.ToString(CultureInfo.InvariantCulture), self.StartTicks.ToString(CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return crashed;
    }

    public static void End(string directory) => End(directory, Self());

    public static void End(string directory, (int Pid, long StartTicks) self)
    {
        var path = PathIn(directory);
        try
        {
            if (!File.Exists(path)) return;
            var owner = Owner(File.ReadAllText(path));
            if (owner is { } o && o.Pid != self.Pid && OwnerAlive(owner)) return; // отметка живого соседа
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

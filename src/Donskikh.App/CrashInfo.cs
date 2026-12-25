using System.Diagnostics;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Что Windows знает о прошлом неожиданном завершении (отчёт тестера 02.12: плеер пропадал, а в журнале — ни слова,
/// значит, сбой мимо .NET). После такого запуска плеер читает журнал событий Windows («Application Error»,
/// «.NET Runtime», «Windows Error Reporting») за последние сутки и пишет найденное о себе в журнал — оно попадёт в
/// отчёт о проблеме (пути там скрываются). Ещё — нет ли в фоне другого, зависшего процесса плеера.
/// Только Windows; ничего никуда не отправляет.
/// </summary>
public static class CrashInfo
{
    private static readonly string[] Providers = ["Application Error", ".NET Runtime", "Windows Error Reporting"];
    private const int MaxChars = 1800;

    /// <summary>Сведения о сбоях плеера из журнала событий (фоново; до 10 с).</summary>
    public static void LogWindowsCrashRecords()
    {
        if (!OperatingSystem.IsWindows()) return;
        _ = Task.Run(() =>
        {
            try
            {
                var exe = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "DONSKIKH Media Player");
                var found = 0;
                foreach (var provider in Providers)
                {
                    var query = $"*[System[Provider[@Name='{provider}'] and TimeCreated[timediff(@SystemTime) <= 86400000]]]";
                    // Полный путь: по голому имени Windows ищет программу сначала в текущей папке (аудит 08.12).
                    var text = Run(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"), ["qe", "Application", "/q:" + query, "/f:text", "/c:20", "/rd:true"]);
                    foreach (var (record, kind) in SplitEvents(text).Select(r => (r, Kind(r, exe))).Where(x => x.Item2 != null).Take(2))
                    {
                        found++;
                        var compact = Compact(record);
                        AppLog.Warn($"Windows записала {kind} плеера ({provider}): {(compact.Length > MaxChars ? compact[..MaxChars] + "…" : compact)}");
                    }
                }
                if (found == 0) AppLog.Info("Журнал событий Windows: записей о сбое плеера нет (процесс закрыли извне или сбой не записан)");
            }
            catch (Exception ex) { AppLog.Warn($"Журнал событий Windows не прочитан: {ex.Message}"); }
        });
    }

    /// <summary>Другие процессы плеера (кроме этого): например, прежний, который не закрылся и держит горячие клавиши.</summary>
    public static void LogOtherInstances()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName(self.ProcessName).Where(p => p.Id != self.Id))
            {
                using (p)
                {
                    if (p.HasExitedSafe()) continue; // уже закрылся, запись о нём Windows ещё держит
                    string started;
                    try { started = p.StartTime.ToString("HH:mm:ss"); } catch (Exception ex) { started = $"? ({ex.Message})"; }
                    bool? responding;
                    try { responding = p.Responding; } catch (Exception) { responding = null; }
                    AppLog.Warn($"Ещё один процесс плеера: PID {p.Id}, запущен {started}, отвечает: {(responding switch { true => "да", false => "нет", _ => "?" })}");
                }
            }
        }
        catch (Exception ex) { AppLog.Warn($"Список процессов не получен: {ex.Message}"); }
    }

    private static bool HasExitedSafe(this Process p)
    {
        try { return p.HasExited; } catch (Exception) { return false; }
    }

    /// <summary>События отчёта об ошибках Windows, которые означают сбой или зависание (остальное — предупреждения).</summary>
    private static readonly HashSet<string> CrashEvents = new(StringComparer.OrdinalIgnoreCase)
        { "APPCRASH", "BEX", "BEX64", "CLR20r3", "MoAppCrash", "AppHangB1", "AppHangXProcB1", "MoAppHang" };

    private static readonly System.Text.RegularExpressions.Regex AppField = new(
        @"^\s*(?:Faulting application name|Application|P1)\s*:\s*([^,\r\n]+)",
        System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex EventField = new(
        @"^\s*Event Name\s*:\s*(\S+)",
        System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// «сбой» или «зависание», если запись — о процессе именно этого плеера; иначе null. W6 (14.12): раньше хватало слова
    /// «DONSKIKH» в записи — предупреждение об утечке памяти (RADAR_PRE_LEAK_64) у Donskikh.App.Tests.exe называлось сбоем плеера.
    /// </summary>
    internal static string? Kind(string record, string exe)
    {
        var app = AppField.Match(record);
        if (!app.Success) return null;
        var name = Path.GetFileNameWithoutExtension(app.Groups[1].Value.Trim());
        if (!string.Equals(name, exe, StringComparison.OrdinalIgnoreCase)) return null;
        var ev = EventField.Match(record);
        if (ev.Success && !CrashEvents.Contains(ev.Groups[1].Value)) return null; // RADAR_PRE_LEAK и прочие — не сбой
        return ev.Success && ev.Groups[1].Value.Contains("Hang", StringComparison.OrdinalIgnoreCase) ? "зависание" : "сбой";
    }

    /// <summary>
    /// Запись — в одну строку для журнала: без имени компьютера и пользователя (часто это имя человека), строки через
    /// « — », чтобы пути в них скрывались при отправке отчёта (аудит 08.12: через « | » путь не распознавался).
    /// </summary>
    internal static string Compact(string record) => string.Join(" — ", record.Split('\n').Select(l => l.Trim())
        .Where(l => l.Length > 0 && !l.StartsWith("Computer:", StringComparison.OrdinalIgnoreCase)
                    && !l.StartsWith("User:", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Записи вывода wevtutil /f:text: каждая начинается с «Event[N]».</summary>
    internal static IEnumerable<string> SplitEvents(string text)
    {
        var current = new System.Text.StringBuilder();
        foreach (var line in text.Replace("\r", "").Split('\n'))
        {
            if (line.StartsWith("Event[", StringComparison.Ordinal) && current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }
            current.AppendLine(line);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static string Run(string file, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(10_000)) { try { p.Kill(); } catch (Exception) { } return ""; }
        return output.Result;
    }
}

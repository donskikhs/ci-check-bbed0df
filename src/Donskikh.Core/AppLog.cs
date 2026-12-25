using System.Diagnostics;
using System.Globalization;

namespace Donskikh.Core;

/// <summary>
/// Журнал программы — как <c>sonora.log</c> на Mac: <c>…\DONSKIKH\Media Player\Logs\player.log</c>
/// (у тестовой медиатеки — рядом с её базой). Строки с временем до миллисекунд; файл больше 2 МБ
/// переименовывается в <c>player.old.log</c>. Пишет из любого потока.
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static string? _path;

    /// <summary>Файл журнала (задаётся при открытии медиатеки).</summary>
    public static string? FilePath
    {
        get { lock (Gate) return _path; }
        set { lock (Gate) _path = value; }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}");

    /// <summary>Замер времени: <c>using (AppLog.Time("Импорт")) { … }</c> пишет «Импорт: 123 мс».</summary>
    public static IDisposable Time(string what) => new Timer(what);

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} [{level}] {message}";
        Debug.WriteLine(line);
        lock (Gate)
        {
            if (_path == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var info = new FileInfo(_path);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                    File.Move(_path, Path.ChangeExtension(_path, ".old.log"), overwrite: true);
                File.AppendAllText(_path, line + Environment.NewLine);
            }
            catch (IOException) { /* журнал не должен ронять программу */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class Timer(string what) : IDisposable
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        public void Dispose() => Info($"{what}: {_watch.ElapsedMilliseconds} мс");
    }
}

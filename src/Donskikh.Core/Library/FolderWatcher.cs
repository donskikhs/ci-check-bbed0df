using System.ComponentModel;

namespace Donskikh.Core.Library;

/// <summary>
/// Слежение за папками медиатеки (как <c>FolderWatcher</c> на Mac, вместо FSEvents — FileSystemWatcher).
/// Изменения музыкальных файлов собираются и через <see cref="Delay"/> затишья (10 с, Mac 1.1.13) приходят одним
/// событием со списком папок, но не позже <see cref="MaxWait"/> (60 с) после первого изменения: пока другая
/// программа меняет файлы, проверка не идёт каждые 2 с и не откладывается навсегда.
///
/// Слежение держится само (W10 №7): пока папка нужна, после любого сбоя (диск отключили, папка не открылась) оно
/// включается снова — с растущей задержкой и независимо от того, нашла ли что-нибудь проверка; после включения папка
/// проверяется, чтобы не потерять изменения за это время. Если папка на месте, а Windows следить за ней не даёт,
/// между попытками сравнивается список её файлов.
/// </summary>
public sealed class FolderWatcher : IDisposable
{
    /// <summary>Наибольший буфер, который Windows принимает и для сетевых папок.</summary>
    private const int FullBuffer = 64 * 1024, SmallBuffer = 8 * 1024;
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    /// <summary>Предел задержки: папки нет (флешку вот-вот вернут; проверка ничего не стоит) и папка есть, но не даётся.</summary>
    private static readonly TimeSpan AbsentRetry = TimeSpan.FromMinutes(1), RefusedRetry = TimeSpan.FromMinutes(5);
    /// <summary>Проработало столько без сбоя — следующий сбой считается первым.</summary>
    private static readonly TimeSpan Stable = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ReportAgain = TimeSpan.FromHours(6);

    private sealed class Folder(long id, string path) : IDisposable
    {
        public long Id => id;
        public string Path => path;
        public IDisposable? Watch;
        public ITimer? Retry;
        /// <summary>Номер попытки: сбой, пришедший от прежнего наблюдателя, новый не трогает.</summary>
        public int Attempt;
        public int Failures, Refusals;
        public DateTimeOffset StartedAt;
        /// <summary>Список файлов при прошлой неудачной попытке; null — ещё не снимался.</summary>
        public long? Listing;
        /// <summary>Когда о каком сбое написано в журнал: один и тот же повторяется не чаще <see cref="ReportAgain"/>.</summary>
        public readonly Dictionary<string, DateTimeOffset> Reported = [];
        /// <summary>О текущем сбое написано — напишем и о восстановлении.</summary>
        public bool Announced;

        public void Dispose()
        {
            Watch?.Dispose();
            Watch = null;
            Retry?.Dispose();
            Retry = null;
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<long, Folder> _folders = [];
    private readonly HashSet<long> _pending = [];
    private readonly TimeProvider _time;
    private readonly IFolderSystem _system;
    private readonly ITimer _timer;
    private DateTimeOffset? _firstPending;
    private bool _disposed;

    public FolderWatcher(TimeSpan? delay = null, TimeSpan? maxWait = null) : this(delay, maxWait, TimeProvider.System, new FolderSystem()) { }

    internal FolderWatcher(TimeSpan? delay, TimeSpan? maxWait, TimeProvider time, IFolderSystem system)
    {
        Delay = delay ?? TimeSpan.FromSeconds(10);
        MaxWait = maxWait ?? TimeSpan.FromSeconds(60);
        (_time, _system) = (time, system);
        _timer = time.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public TimeSpan Delay { get; }
    public TimeSpan MaxWait { get; }

    /// <summary>Папки, в которых что-то поменялось. Приходит из фонового потока.</summary>
    public event Action<IReadOnlyCollection<long>>? FoldersChanged;

    /// <summary>
    /// Следить ровно за этими папками (лишние перестают, новые начинают). Папки, которой сейчас нет на диске, слежение ждёт.
    /// </summary>
    public void Watch(IEnumerable<(long Id, string Path)> folders)
    {
        var wanted = folders.ToDictionary(f => f.Id, f => f.Path);
        lock (_gate)
        {
            if (_disposed) return;
            // Лишние и сменившие путь (папку перенесли) — снимаются.
            foreach (var old in _folders.Values.Where(f => !wanted.TryGetValue(f.Id, out var p) || !string.Equals(p, f.Path, FolderPath.Comparison)).ToList())
            {
                old.Dispose();
                _folders.Remove(old.Id);
                _pending.Remove(old.Id);
            }
            foreach (var (id, path) in wanted)
            {
                if (_folders.ContainsKey(id)) continue;
                var folder = _folders[id] = new Folder(id, path);
                // Не в потоке окна: отключённый сервер отвечает минутами, а папка, за которой Windows следить не даёт,
                // тут же обходится целиком (ревью W13).
                Schedule(folder, TimeSpan.Zero);
            }
        }
    }

    /// <summary>Слежение за папкой уже включено (оно включается в фоне — тесты ждут его, а не угадывают время).</summary>
    internal bool IsWatching(long id) { lock (_gate) return _folders.TryGetValue(id, out var f) && f.Watch != null; }

    private bool IsCurrent(Folder folder) => !_disposed && _folders.TryGetValue(folder.Id, out var now) && ReferenceEquals(now, folder);

    /// <summary>Включить слежение. К диску обращается без блокировки: окно в это время может сменить список папок.</summary>
    private void Start(Folder folder)
    {
        int attempt, refusals;
        lock (_gate)
        {
            if (!IsCurrent(folder) || folder.Watch != null) return;
            (attempt, refusals) = (++folder.Attempt, folder.Refusals);
        }
        if (!_system.Exists(folder.Path)) { Fail(folder, attempt, null, null, AbsentRetry); return; }
        IDisposable watch;
        try
        {
            // Второй сбой подряд — возможно, системе или серверу не по силам большой буфер.
            watch = _system.Watch(folder.Path, refusals < 2 ? FullBuffer : SmallBuffer, p => OnChange(folder, p), ex => OnError(folder, attempt, ex));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // Следить нельзя — раз в несколько минут сравнивается список файлов: даты папок для этого не годятся,
            // на exFAT новый файл дату папки не меняет.
            var began = _time.GetTimestamp();
            var listing = _system.Listing(folder.Path);
            Fail(folder, attempt, ex, listing, RefusedRetry, _time.GetElapsedTime(began) * 20);
            return;
        }
        bool restored, announced;
        lock (_gate)
        {
            // Сбой мог прийти, пока наблюдатель создавался: он уже не работает, а повтор назначен.
            if (!IsCurrent(folder) || folder.Attempt != attempt) { watch.Dispose(); return; }
            (folder.Watch, folder.StartedAt, folder.Listing) = (watch, _time.GetUtcNow(), null);
            (restored, announced, folder.Announced) = (folder.Failures > 0, folder.Announced, false);
        }
        if (!restored) return;
        if (announced) AppLog.Info($"Слежение за папкой восстановлено: {folder.Path}");
        Mark(folder); // изменения, пока слежения не было
    }

    /// <summary>Слежение сообщило о сбое. Может прийти и раньше, чем <see cref="Start"/> запомнил наблюдателя.</summary>
    private void OnError(Folder folder, int attempt, Exception error)
    {
        if (error is InternalBufferOverflowException)
        {
            // Изменений было больше, чем вместил буфер: часть потеряна, но слежение продолжается — нужна проверка.
            Report(folder, attempt, error);
            Mark(folder);
            return;
        }
        Mark(folder);
        Fail(folder, attempt, error, null, RefusedRetry);
    }

    private void Fail(Folder folder, int attempt, Exception? error, long? listing, TimeSpan longest, TimeSpan atLeast = default)
    {
        Report(folder, attempt, error);
        bool changed;
        lock (_gate)
        {
            if (!IsCurrent(folder) || folder.Attempt != attempt) return;
            folder.Attempt++;
            if (folder.Watch != null && _time.GetUtcNow() - folder.StartedAt >= Stable) folder.Failures = folder.Refusals = 0;
            folder.Watch?.Dispose();
            folder.Watch = null;
            // Первый снимок — тоже повод проверить: что было между проверкой и снимком, неизвестно.
            changed = listing != null && listing != folder.Listing;
            if (listing != null) folder.Listing = listing;
            var delay = TimeSpan.FromSeconds(Math.Min(FirstRetry.TotalSeconds * Math.Pow(2, Math.Min(folder.Failures, 10)), longest.TotalSeconds));
            folder.Failures++;
            if (error != null) folder.Refusals++;
            Schedule(folder, delay > atLeast ? delay : atLeast);
        }
        if (changed) Mark(folder);
    }

    /// <summary>Под <see cref="_gate"/>.</summary>
    private void Schedule(Folder folder, TimeSpan delay)
    {
        folder.Retry?.Dispose();
        folder.Retry = _time.CreateTimer(_ => Start(folder), null, delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Одна строка на вид сбоя: что за ошибка и что за диск — без этого причину по журналу тестера не найти.</summary>
    private void Report(Folder folder, int attempt, Exception? error)
    {
        var kind = error == null ? "нет на диске" : $"{error.GetType().Name} {(error as Win32Exception)?.NativeErrorCode ?? error.HResult}";
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!IsCurrent(folder) || folder.Attempt != attempt || folder.Reported.TryGetValue(kind, out var last) && now - last < ReportAgain) return;
            folder.Reported[kind] = now;
            folder.Announced |= error is not InternalBufferOverflowException;
        }
        AppLog.Warn(error == null
            ? $"Папки сейчас нет на диске, слежение ждёт её: {folder.Path}"
            // Путь — последним: отчёт для разработчика скрывает всё, что идёт за ним.
            : $"Не удалось следить за папкой ({Describe(error)}; {_system.Describe(folder.Path)}): {folder.Path}: {error.Message}");
    }

    internal static string Describe(Exception error) =>
        $"{error.GetType().Name}, HResult 0x{error.HResult:X8}" + (error is Win32Exception win ? $", Win32 {win.NativeErrorCode}" : "");

    private void OnChange(Folder folder, string? path)
    {
        if (path != null)
        {
            if (LibraryImporter.IsOwnTemporary(path)) return;
            // Папки тоже важны (в том числе с точкой в имени: «Vol.2»); чужие файлы (обложки, тексты) — нет.
            if (!Directory.Exists(path) && Path.HasExtension(path) && !FolderSystem.IsMusic(path)) return;
        }
        Mark(folder);
    }

    private void Mark(Folder folder)
    {
        lock (_gate)
        {
            if (!IsCurrent(folder)) return;
            _pending.Add(folder.Id);
            var now = _time.GetUtcNow();
            _firstPending ??= now;
            var due = Math.Min(Delay.TotalMilliseconds, Math.Max(0, (_firstPending.Value + MaxWait - now).TotalMilliseconds));
            _timer.Change(TimeSpan.FromMilliseconds(due), Timeout.InfiniteTimeSpan);
        }
    }

    private void Flush()
    {
        long[] ids;
        lock (_gate)
        {
            ids = [.. _pending];
            _pending.Clear();
            _firstPending = null;
        }
        if (ids.Length > 0) FoldersChanged?.Invoke(ids);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var f in _folders.Values) f.Dispose();
            _folders.Clear();
        }
        _timer.Dispose();
    }
}

/// <summary>Диск для <see cref="FolderWatcher"/>; в тестах подменяется.</summary>
internal interface IFolderSystem
{
    bool IsRemote(string path);
    bool Exists(string path);
    /// <summary>Начать слежение; <paramref name="changed"/> — путь или null, если проверить нужно в любом случае.</summary>
    IDisposable Watch(string path, int buffer, Action<string?> changed, Action<Exception> failed);
    /// <summary>Отпечаток списка музыкальных файлов (имена, размеры, даты); null — папка не читается.</summary>
    long? Listing(string path);
    /// <summary>Тип диска, файловая система, сеть — для журнала.</summary>
    string Describe(string path);
}

internal sealed class FolderSystem : IFolderSystem
{
    public bool IsRemote(string path) => PathCanon.IsRemote(path);
    public bool Exists(string path) => Directory.Exists(path);

    public IDisposable Watch(string path, int buffer, Action<string?> changed, Action<Exception> failed)
    {
        var w = new FileSystemWatcher(path)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = buffer,
        };
        try
        {
            w.Created += (_, e) => changed(e.FullPath);
            w.Changed += (_, e) => changed(e.FullPath);
            // Удаление и переименование — всегда: папку «Vol.2» по имени не отличить от файла (аудит 01.12).
            w.Deleted += (_, _) => changed(null);
            w.Renamed += (_, _) => changed(null);
            w.Error += (_, e) => failed(e.GetException());
            w.EnableRaisingEvents = true;
            return w;
        }
        catch
        {
            w.Dispose();
            throw;
        }
    }

    public static bool IsMusic(string path) =>
        AudioFormats.IsSupported(path) || path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase);

    public long? Listing(string path)
    {
        try
        {
            long sum = 0;
            // Размер и дата приходят вместе со списком: сами файлы не открываются.
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
                     }))
                if (IsMusic(f.Name) && !LibraryImporter.IsOwnTemporary(f.Name))
                    sum = unchecked(sum + HashCode.Combine(f.FullName, f.Length, f.LastWriteTimeUtc) * 2654435761L);
            return sum;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    public string Describe(string path)
    {
        // Сервер не спрашиваем: отключённый отвечает минутами.
        if (IsRemote(path)) return "диск сетевой";
        var about = new List<string>();
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(path) is { Length: > 0 } root ? root : path);
            about.Add($"диск {drive.DriveType}");
            about.Add(drive.IsReady ? drive.DriveFormat : "не готов");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { about.Add("диск не определился"); }
        if (OperatingSystem.IsWindows())
        {
            // FileSystemWatcher на отказ открыть папку отвечает общей ошибкой без кода — спрашиваем Windows сами.
            about.Add($"открытие списка: Win32 {WinFile.ProbeList(path)}");
            if (WinFile.FinalPath(path) is { } real && !string.Equals(Path.GetPathRoot(real), Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase))
                about.Add($"на самом деле диск {Path.GetPathRoot(real)![..1]} (SUBST или ссылка)");
        }
        return string.Join(", ", about);
    }
}

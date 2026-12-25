using Donskikh.Core;
using Donskikh.Core.Database;
using Donskikh.Core.Library;

namespace Donskikh.App;

/// <summary>
/// Медиатека для окна: одно соединение с базой, все обращения — по очереди в фоновом потоке
/// (окно не замирает, проверка папок не мешает чтению). Слежение за папками запускает проверку
/// изменившихся папок само.
/// </summary>
public sealed class LibraryService : IDisposable, ILibraryRunner
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly LibraryDatabase _db;
    private readonly LibraryRepository _repo;
    private readonly FolderWatcher _watcher = new();

    public LibraryService(string path)
    {
        Path = path;
        MetadataReader.SoundProbe = Donskikh.Audio.AudioDecoding.Probe;
        _db = new LibraryDatabase(path);
        _repo = new LibraryRepository(_db);
        _watcher.FoldersChanged += ids => FoldersChanged?.Invoke(ids);
    }

    public string Path { get; }

    /// <summary>В папках медиатеки что-то поменялось на диске (приходит из фонового потока).</summary>
    public event Action<IReadOnlyCollection<long>>? FoldersChanged;

    /// <summary>Выполнить работу с базой (по очереди с остальными, в фоне).</summary>
    public async Task<T> Run<T>(Func<LibraryRepository, T> work)
    {
        Interlocked.Increment(ref _pending);
        try
        {
            await EnterAsync().ConfigureAwait(false);
            try { return await Task.Run(() => work(_repo)).ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
        finally { Interlocked.Decrement(ref _pending); }
    }

    private readonly CancellationTokenSource _closed = new();

    /// <summary>Очередь базы. Медиатека закрыта — работа отменяется: раньше она ждала вечно (W10 №13).</summary>
    private Task EnterAsync() => _closed.IsCancellationRequested ? Task.FromCanceled(_closed.Token) : _gate.WaitAsync(_closed.Token);

    /// <summary>Работ с базой поставлено и ещё не закончено (в том числе ждущих очереди).</summary>
    private int _pending;

    public Task Run(Action<LibraryRepository> work) => Run(r => { work(r); return 0; });

    /// <summary>Импорт или проверка: <paramref name="work"/> получает импортёр на том же соединении.</summary>
    public async Task<T> Scan<T>(Func<LibraryImporter, T> work)
    {
        Interlocked.Increment(ref _pending);
        try
        {
            await EnterAsync().ConfigureAwait(false);
            try { return await Task.Run(() => work(new LibraryImporter(_db))).ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
        finally { Interlocked.Decrement(ref _pending); }
    }

    private List<(long Id, string Path)> _watched = [];
    private bool _watchEnabled = true;

    /// <summary>Следить за этими папками (если слежение включено — «Следить за папками» в настройках).</summary>
    public void Watch(IEnumerable<(long Id, string Path)> folders)
    {
        _watched = folders.ToList();
        _watcher.Watch(_watchEnabled ? _watched : []);
    }

    /// <summary>«Следить за папками (новые файлы появляются сразу)»: выключено — слежение снимается со всех папок.</summary>
    public bool WatchEnabled
    {
        get => _watchEnabled;
        set
        {
            _watchEnabled = value;
            _watcher.Watch(value ? _watched : []);
        }
    }

    /// <summary>
    /// Закрыть медиатеку: сначала дописываются все поставленные записи (очередь, столбцы при закрытии) — аудит 08.12:
    /// синхронное ожидание семафора обгоняло ждущие записи, и очередь при выключении Windows терялась. Если база
    /// занята дольше <paramref name="timeoutMs"/> (долгая проверка папок), соединение не закрывается из-под работающего
    /// потока — его закроет выход программы.
    /// </summary>
    public void Dispose() => Close(5000);

    internal bool Close(int timeoutMs)
    {
        _watcher.Dispose();
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Volatile.Read(ref _pending) > 0 && Environment.TickCount64 < deadline) Thread.Sleep(5);
        if (!_gate.Wait((int)Math.Max(0, deadline - Environment.TickCount64)))
        {
            AppLog.Warn($"Медиатека занята ещё {Volatile.Read(ref _pending)} работами — соединение закроется вместе с программой");
            return false;
        }
        _closed.Cancel();
        _db.Dispose();
        AppLog.Info("Медиатека закрыта");
        return true;
    }
}

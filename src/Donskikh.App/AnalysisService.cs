using System.Collections.Concurrent;
using Donskikh.Audio.Analysis;
using Donskikh.Core;
using Donskikh.Core.Database;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Фоновый анализ медиатеки (BPM, сетка долей, тональность, громкость, тишина по краям) — перенос
/// <c>AnalysisService.swift</c>: два трека одновременно с пониженным приоритетом; сначала треки без темпа
/// или тональности в тегах, затем остальные; пачками до конца медиатеки. Файлы читаются вне очереди базы.
/// </summary>
public sealed class AnalysisService
{
    /// <param name="Left">Сколько ещё ждать; null — пока не понять.</param>
    public sealed record Progress(int Processed, int Total, string Title, TimeSpan? Left = null);

    /// <summary>Чем закончилась попытка анализа одного трека.</summary>
    public abstract record Outcome
    {
        /// <summary>Звук прочитан полностью — результат сохраняется.</summary>
        public sealed record Analyzed(TrackAnalysis Result) : Outcome
        {
            /// <summary>Каким был файл, по которому получен результат.</summary>
            internal SoundFileState? Read { get; init; }
        }
        /// <summary>Файл сейчас недоступен (диск отключён, файл убран) — ничего не пишется, трек ждёт.</summary>
        public sealed record Unavailable(string Message) : Outcome;
        /// <summary>Файл на месте, но звук не читается — ошибка запоминается.</summary>
        public sealed record Failed(string Message) : Outcome;
        public sealed record Cancelled : Outcome;
    }

    /// <summary>
    /// Сколько треков анализируется разом. На слабом компьютере — один: две задачи по два потока нейросети занимали больше
    /// половины ноутбука на 8 ГБ (фото диспетчера задач, 0.19.6: 57 % процессора), а звук и окно важнее анализа.
    /// </summary>
    public static readonly int Concurrency = Environment.ProcessorCount >= 8 ? 2 : 1;
    private const int NotifyEvery = 4;
    /// <summary>Со скольких треков пачки виден темп анализа.</summary>
    private const int EstimateAfter = 10;
    private static readonly TimeSpan SlowTrack = TimeSpan.FromMinutes(1);
    public static int BatchSize { get; set; } = 2000;

    private readonly LibraryService _library;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _runner;
    private bool _restart;
    /// <summary>Ждут, пока закроются файлы: сам анализ до конца ожидания не возобновляется.</summary>
    private bool _pausing;
    /// <summary>За этот проход: взятые треки и те из них, что взяты раньше своей очереди (<see cref="Upcoming"/>).</summary>
    private readonly HashSet<long> _picked = [], _ahead = [];

    public AnalysisService(LibraryService library) => _library = library;

    /// <summary>Прогресс (null — анализ закончен). Приходит из фонового потока.</summary>
    public event Action<Progress?>? ProgressChanged;
    /// <summary>Сохранены результаты этих треков (обновить списки). Из фонового потока.</summary>
    public event Action<IReadOnlyList<long>>? TracksAnalyzed;

    /// <summary>Сам анализ трека; в тестах подменяется.</summary>
    public Func<Track, CancellationToken, TrackAnalysis> Analyzer { get; set; } =
        (t, ct) => AudioAnalyzer.Analyze(t.AudioPath, t.CueStart, t.CueEnd, ct);

    /// <summary>Музыка сейчас играет: при нехватке памяти анализ ждёт паузы.</summary>
    public Func<bool> IsMusicPlaying { get; set; } = () => false;

    /// <summary>
    /// Что скоро заиграет: эти треки — раньше остальных. Без сетки долей переход — простой кроссфейд, а в большой медиатеке
    /// до них доходило через часы (отчёт e8d84a: 7 824 трека, все переходы «нет сетки битов»). Зовётся из потока анализа.
    /// </summary>
    public Func<IReadOnlyList<Track>> Upcoming { get; set; } = () => [];

    /// <summary>Меньше свободной памяти — анализ при музыке ждёт. Модели нужно около 0,8 ГБ; уже загруженная место заняла.</summary>
    internal const long MemoryToStart = 1200L << 20, MemoryToContinue = 400L << 20;
    internal static TimeSpan MemoryPoll = TimeSpan.FromSeconds(5);

    /// <summary>Анализ ждёт: памяти мало, а музыка играет.</summary>
    public bool IsWaitingForMemory => Volatile.Read(ref _waiting) > 0;
    private int _waiting;

    internal bool ShouldWaitForMemory(bool modelLoaded) =>
        IsMusicPlaying() && MemoryState.Read() is { } m && m.Available < (modelLoaded ? MemoryToContinue : MemoryToStart);

    /// <summary>В потоке анализа, перед треком. Память модели на время ожидания отдаётся.</summary>
    private void WaitForMemory(CancellationToken ct)
    {
        if (!ShouldWaitForMemory(BeatThisTracker.IsLoaded)) return;
        AppLog.Warn($"Анализ ждёт: мало памяти, а музыка играет ({MemoryState.Read()?.Describe()})");
        BeatThisTracker.Release();
        Interlocked.Increment(ref _waiting);
        if (Current is { } now) ProgressChanged?.Invoke(now);
        while (!ct.WaitHandle.WaitOne(MemoryPoll) && ShouldWaitForMemory(modelLoaded: false)) { }
        Interlocked.Decrement(ref _waiting);
        if (ct.IsCancellationRequested) return;
        AppLog.Info("Анализ продолжен");
        if (Current is { } after) ProgressChanged?.Invoke(after);
    }

    public bool IsRunning { get { lock (_lock) return _runner != null; } }
    public Progress? Current { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Задача текущего прохода (для тестов и закрытия окна).</summary>
    public Task Completion { get { lock (_lock) return _runner ?? Task.CompletedTask; } }

    /// <summary>Проанализировать все треки без анализа; если анализ уже идёт — после него проверить снова.</summary>
    public void AnalyzePending()
    {
        lock (_lock)
        {
            if (_runner != null) { _restart = true; return; }
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _runner = Task.Run(() => RunAsync(token));
        }
    }

    public async Task ReanalyzeAsync(IReadOnlyCollection<long> trackIds)
    {
        if (trackIds.Count == 0) return;
        try { await _library.Run(r => r.ResetAnalysis(trackIds)); }
        catch (Exception ex)
        {
            LastError = ex.Message;
            AppLog.Error("Повторный анализ не запущен", ex);
            return;
        }
        AnalyzePending();
    }

    public void Cancel()
    {
        lock (_lock)
        {
            _restart = false;
            _cts?.Cancel();
        }
    }

    /// <summary>Остановить и дождаться, пока файлы закроются (перед Корзиной). true — шёл, после нужно продолжить.</summary>
    public async Task<bool> PauseAsync()
    {
        if (!IsRunning) return false;
        lock (_lock) _pausing = true;
        try
        {
            Cancel();
            await Task.WhenAny(Completion, Task.Delay(TimeSpan.FromSeconds(10)));
        }
        finally { lock (_lock) _pausing = false; }
        return true;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            bool again;
            do
            {
                lock (_lock) _restart = false;
                lock (_picked) { _picked.Clear(); _ahead.Clear(); }
                var total = await _library.Run(r => r.CountNeedingAnalysis());
                var processed = 0;
                // Сначала треки без темпа или тональности в тегах (для них анализ — единственный источник),
                // затем остальные: у них цифры есть, анализ добавит сетку долей и громкость.
                foreach (var untaggedOnly in new[] { true, false })
                {
                    long? cursor = null;
                    while (!ct.IsCancellationRequested)
                    {
                        IReadOnlyList<Track> pending;
                        try { pending = await _library.Run(r => r.TracksNeedingAnalysis(BatchSize, cursor, untaggedOnly)); }
                        catch (Exception ex)
                        {
                            LastError = ex.Message;
                            AppLog.Error("Очередь анализа не прочитана", ex);
                            break;
                        }
                        if (pending.Count == 0) break;
                        cursor = pending[^1].Id;
                        var (done, databaseUnavailable) = await AnalyzeBatchAsync(pending, processed, Math.Max(total, processed + pending.Count), ct);
                        processed += done;
                        if (databaseUnavailable) break;
                    }
                }
                lock (_lock) again = _restart && !ct.IsCancellationRequested;
            } while (again);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            AppLog.Error("Анализ остановлен", ex);
        }
        finally
        {
            BeatThisTracker.Release(); // модель занимает сотни мегабайт — между анализами она не нужна
            bool resume;
            lock (_lock) { resume = _restart && !_pausing && ct.IsCancellationRequested; _runner = null; _cts?.Dispose(); _cts = null; }
            Current = null;
            ProgressChanged?.Invoke(null);
            if (resume) AnalyzePending(); // остановили и сразу включили снова, пока прежний проход закрывался
        }
    }

    /// <summary>Классифицирует попытку: ошибка и отмена никогда не превращаются в «успешный» пустой результат.</summary>
    public static Outcome Evaluate(Track track, Func<Track, CancellationToken, TrackAnalysis> analyzer, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new Outcome.Cancelled();
        var path = track.AudioPath;
        if (!File.Exists(path)) return new Outcome.Unavailable(L.T("Файл недоступен: возможно, отключён диск или файл перемещён."));
        try
        {
            var before = SoundFileState.Of(track);
            var result = analyzer(track, ct);
            if (ct.IsCancellationRequested) return new Outcome.Cancelled();
            // Файл заменили или перезаписали, пока шёл анализ (теги, другая версия трека) — результат про старый звук
            // не записывается, трек проанализируется ещё раз (Mac 1.1.14: анализ пишется только при том же источнике).
            if (SoundFileState.Of(track) != before)
                return new Outcome.Unavailable(L.T("Файл изменился во время анализа — он будет проанализирован ещё раз."));
            return new Outcome.Analyzed(result) { Read = before };
        }
        catch (OperationCanceledException) { return new Outcome.Cancelled(); }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return new Outcome.Cancelled();
            // Файл пропал во время чтения или нет доступа — это временно.
            if (!File.Exists(path) || ex is UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException
                || (ex is IOException && ex.GetType() == typeof(IOException)))
                return new Outcome.Unavailable(ex.Message);
            return new Outcome.Failed(ex.Message);
        }
    }

    private async Task<(int Done, bool DatabaseUnavailable)> AnalyzeBatchAsync(IReadOnlyList<Track> pending, int offset, int total, CancellationToken ct)
    {
        var results = new BlockingCollection<(Track Track, Outcome Outcome)>();
        var next = 0;
        var analyzer = Analyzer;
        Track? Next()
        {
            var soon = Upcoming();
            lock (_picked)
            {
                foreach (var t in soon)
                    if (t is { AnalyzedAt: null, AnalysisFailedAt: null, IsMissing: false } && _picked.Add(t.Id)) { _ahead.Add(t.Id); return t; }
                while (next < pending.Count)
                {
                    var t = pending[next++];
                    if (_ahead.Contains(t.Id)) continue; // уже взят вне очереди
                    _picked.Add(t.Id);
                    return t;
                }
                return null;
            }
        }
        var workers = Enumerable.Range(0, Math.Min(Concurrency, pending.Count)).Select(_ =>
        {
            var thread = new Thread(() =>
            {
                while (!ct.IsCancellationRequested && Next() is { } track)
                {
                    WaitForMemory(ct);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    results.Add((track, Evaluate(track, analyzer, ct)));
                    if (watch.Elapsed > SlowTrack)
                        AppLog.Warn($"Анализ трека шёл {watch.Elapsed.TotalSeconds:0} с: «{Path.GetFileName(track.FilePath)}», длина {track.Duration / 60:0} мин");
                }
            })
            { IsBackground = true, Name = L.T("Анализ BPM") }; // приоритет обычный — см. BackgroundThreads
            thread.Start();
            return thread;
        }).ToList();
        _ = Task.Run(() => { foreach (var w in workers) w.Join(); results.CompleteAdding(); });

        int saved = 0, saveErrors = 0, done = 0, notified = 0;
        var analyzedIds = new List<long>();
        var started = System.Diagnostics.Stopwatch.StartNew();
        Report(new Progress(offset, total, pending[0].Title, Current?.Left));
        foreach (var (track, outcome) in results.GetConsumingEnumerable())
        {
            var final = ct.IsCancellationRequested ? new Outcome.Cancelled() : outcome;
            try
            {
                switch (final)
                {
                    case Outcome.Analyzed a:
                        var r = a.Result;
                        var values = new AnalysisValues(r.Bpm, r.Key, r.BeatOffset, r.CueIn, r.CueOut, r.Loudness, r.GridConfidence, r.DisplayBpm, r.Structure);
                        // Сверка прямо перед записью: пока результат ждал очереди базы, файл могли заменить.
                        if (!await _library.Run(repo =>
                            {
                                if (SoundFileState.Of(track) != a.Read) return false;
                                repo.SaveAnalysis(track.Id, values);
                                return true;
                            }))
                        {
                            AppLog.Info($"Файл сменился до записи анализа: {Path.GetFileName(track.FilePath)} — будет проанализирован ещё раз");
                            break;
                        }
                        analyzedIds.Add(track.Id);
                        saved++;
                        break;
                    case Outcome.Failed f:
                        AppLog.Info($"Анализ не выполнен: {Path.GetFileName(track.FilePath)}: {f.Message}");
                        await _library.Run(repo => repo.MarkAnalysisFailed(track.Id, f.Message));
                        saved++;
                        break;
                    case Outcome.Unavailable u:
                        AppLog.Info($"Файл для анализа недоступен: {Path.GetFileName(track.FilePath)}: {u.Message}");
                        break;
                }
            }
            catch (Exception ex)
            {
                saveErrors++;
                LastError = ex.Message;
                AppLog.Error("Анализ не сохранён", ex);
            }
            done++;
            var left = Math.Max(0, total - offset - done);
            Report(new Progress(offset + done, Math.Max(total, offset + done), track.Title,
                done >= EstimateAfter ? started.Elapsed / done * left : Current?.Left));
            if (analyzedIds.Count - notified >= NotifyEvery) Notify();
        }
        Notify();

        // Только новые: раньше уходила вся пачка с начала, и к её концу окно каждый раз перечитывало до 2000 треков.
        void Notify()
        {
            if (analyzedIds.Count == notified) return;
            long[] fresh = [.. analyzedIds.Skip(notified)];
            notified = analyzedIds.Count;
            TracksAnalyzed?.Invoke(fresh);
        }
        AppLog.Info($"Анализ пачки: сохранено {analyzedIds.Count} из {pending.Count}{(MemoryState.Read() is { } m ? $"; память: {m.Describe()}" : "")}");
        return (done, saved == 0 && saveErrors > 0);
    }

    private void Report(Progress progress)
    {
        Current = progress;
        ProgressChanged?.Invoke(progress);
    }
}
